using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Verre.Core.Config;
using Verre.Core.Contracts;
using Verre.Win32.Native;

namespace Verre.Win32.Shell;

/// <summary>
/// Event-driven, zero-UI-stall tracker of open desktop applications for the Fluid Bottom Dock.
/// Uses fast QueryFullProcessImageNameW with PID caching + background snapshot generation so
/// GetDockItems() never blocks the WPF UI thread, reacts instantaneously to foreground/workspace
/// changes, and supports geometry-aware Smart Dodge and multi-window switching.
/// </summary>
public sealed class RunningAppsService : IRunningAppsService
{
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow", "ApplicationFrameInputSinkWindow", "ForegroundStaging"
    };

    private readonly int _ownProcessId = Environment.ProcessId;
    private readonly IWorkspaceService _workspaces;
    private readonly IForegroundWindowService _foreground;
    private readonly ISettingsStore _settingsStore;
    private readonly IShellLogger _logger;

    private readonly ConcurrentDictionary<string, string> _friendlyNameCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<uint, string> _pidPathCache = new();
    private readonly Timer _pollTimer;
    private readonly Timer _debounceTimer;
    private int _isRefreshing;
    private volatile bool _disposed;
    private string _lastSignature = string.Empty;
    private volatile SnapshotState _snapshot = SnapshotState.Empty;

    public event EventHandler? AppsChanged;

    public RunningAppsService(
        IWorkspaceService workspaces,
        IForegroundWindowService foreground,
        ISettingsStore settingsStore,
        IShellLogger logger)
    {
        _workspaces = workspaces;
        _foreground = foreground;
        _settingsStore = settingsStore;
        _logger = logger;

        _workspaces.WorkspaceChanged += OnWorkspaceChanged;
        _foreground.ForegroundChanged += OnForegroundChanged;

        _debounceTimer = new Timer(_ => RefreshSnapshot(forceNotify: false), null, Timeout.Infinite, Timeout.Infinite);
        _pollTimer = new Timer(_ => RefreshSnapshot(forceNotify: false), null, TimeSpan.FromMilliseconds(120), TimeSpan.FromMilliseconds(450));
    }

    private void OnWorkspaceChanged(object? sender, WorkspaceSnapshot snap)
    {
        if (!_disposed)
            ScheduleImmediateRefresh();
    }

    private void OnForegroundChanged(object? sender, ActiveAppSnapshot snap)
    {
        if (!_disposed)
            ScheduleImmediateRefresh();
    }

    private void ScheduleImmediateRefresh()
    {
        try
        {
            _debounceTimer.Change(20, Timeout.Infinite);
        }
        catch (ObjectDisposedException) { }
    }

    private void RefreshSnapshot(bool forceNotify)
    {
        if (_disposed || Interlocked.Exchange(ref _isRefreshing, 1) != 0)
            return;

        try
        {
            bool filterWorkspace = _settingsStore.Current.Workspaces.Enabled &&
                                   _settingsStore.Current.Workspaces.DockFilterCurrentWorkspace;

            nint fg = Win32Interop.GetForegroundWindow();
            var running = EnumerateTopLevelApps(includeOtherWorkspaces: !filterWorkspace, fg);

            var sb = new StringBuilder(256);
            sb.Append(_workspaces.ActiveWorkspace).Append('|').Append(fg).Append('|');
            for (int i = 0; i < running.Count; i++)
            {
                var r = running[i];
                sb.Append(r.Key).Append(':').Append(r.Windows.Count);
                for (int w = 0; w < r.Windows.Count; w++)
                {
                    var win = r.Windows[w];
                    sb.Append(',').Append(win.Handle).Append(':').Append(win.IsMinimized ? 'm' : 'n');
                }
                sb.Append(';');
            }

            string sig = sb.ToString();
            _snapshot = new SnapshotState(running, fg, DateTime.UtcNow.Ticks);

            if (forceNotify || !string.Equals(sig, _lastSignature, StringComparison.Ordinal))
            {
                _lastSignature = sig;
                AppsChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        catch
        {
            // Ignore transient process exit races.
        }
        finally
        {
            Interlocked.Exchange(ref _isRefreshing, 0);
        }
    }

    public IReadOnlyList<DockAppInfo> GetDockItems(IReadOnlyList<PinnedAppEntry> pinnedApps)
    {
        bool filterWorkspace = _settingsStore.Current.Workspaces.Enabled &&
                               _settingsStore.Current.Workspaces.DockFilterCurrentWorkspace;

        var snap = _snapshot;
        if (snap.TimestampTicks == 0)
        {
            // First call on startup before initial background poll completes
            nint fgInit = Win32Interop.GetForegroundWindow();
            var initRunning = EnumerateTopLevelApps(includeOtherWorkspaces: !filterWorkspace, fgInit);
            snap = new SnapshotState(initRunning, fgInit, DateTime.UtcNow.Ticks);
            _snapshot = snap;
        }

        var activeRunning = snap.Running;
        nint fg = snap.ForegroundHandle;

        var allWorkspaceWindows = filterWorkspace
            ? _workspaces.GetSnapshot().AllWindows
            : Array.Empty<WorkspaceWindowInfo>();

        var consumedRunning = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<DockAppInfo>(pinnedApps.Count + activeRunning.Count);

        foreach (var pin in pinnedApps)
        {
            string pinExeName = NormalizeExeKey(pin.ExecutablePath);
            RunningGroup? match = null;
            for (int i = 0; i < activeRunning.Count; i++)
            {
                var r = activeRunning[i];
                if (string.Equals(r.ExeNameKey, pinExeName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(r.Key, pin.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                {
                    match = r;
                    break;
                }
            }

            if (match is not null)
            {
                consumedRunning.Add(match.Key);
                result.Add(new DockAppInfo(
                    pin.Id,
                    pin.Name,
                    match.ExecutablePath,
                    pin.Arguments,
                    IsPinned: true,
                    IsRunning: true,
                    IsFocused: match.Handles.Contains(fg),
                    WindowHandles: match.Handles,
                    Windows: match.Windows));
            }
            else
            {
                var otherWsWins = filterWorkspace
                    ? allWorkspaceWindows
                        .Where(w => !string.IsNullOrWhiteSpace(w.ExecutablePath) &&
                                    (string.Equals(NormalizeExeKey(w.ExecutablePath), pinExeName, StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(w.ExecutablePath, pin.ExecutablePath, StringComparison.OrdinalIgnoreCase)))
                        .ToList()
                    : new List<WorkspaceWindowInfo>();

                if (otherWsWins.Count > 0)
                {
                    var winItems = otherWsWins
                        .Select(w => new DockWindowItem(w.Handle, w.WindowTitle, false, w.IsMinimized))
                        .ToList();

                    result.Add(new DockAppInfo(
                        pin.Id,
                        pin.Name,
                        otherWsWins[0].ExecutablePath ?? pin.ExecutablePath,
                        pin.Arguments,
                        IsPinned: true,
                        IsRunning: false,
                        IsFocused: false,
                        WindowHandles: otherWsWins.Select(w => w.Handle).ToList(),
                        IsRunningOnOtherWorkspace: true,
                        OtherWorkspaceIndex: otherWsWins[0].WorkspaceIndex,
                        Windows: winItems));
                }
                else
                {
                    result.Add(new DockAppInfo(
                        pin.Id,
                        pin.Name,
                        pin.ExecutablePath,
                        pin.Arguments,
                        IsPinned: true,
                        IsRunning: false,
                        IsFocused: false,
                        WindowHandles: Array.Empty<nint>(),
                        Windows: Array.Empty<DockWindowItem>()));
                }
            }
        }

        foreach (var run in activeRunning)
        {
            if (consumedRunning.Contains(run.Key))
                continue;

            result.Add(new DockAppInfo(
                run.ExeNameKey,
                run.DisplayName,
                run.ExecutablePath,
                null,
                IsPinned: false,
                IsRunning: true,
                IsFocused: run.Handles.Contains(fg),
                WindowHandles: run.Handles,
                Windows: run.Windows));
        }

        return result;
    }

    public void ActivateOrLaunch(DockAppInfo app)
    {
        if (app.IsRunningOnOtherWorkspace && app.WindowHandles.Count > 0)
        {
            foreach (nint h in app.WindowHandles)
            {
                if (Win32Interop.IsWindow(h))
                {
                    _workspaces.ActivateWindow(h);
                    ScheduleImmediateRefresh();
                    return;
                }
            }
        }

        if (app.IsRunning && app.WindowHandles.Count > 0)
        {
            var valid = new List<nint>(app.WindowHandles.Count);
            foreach (nint h in app.WindowHandles)
            {
                if (Win32Interop.IsWindow(h))
                    valid.Add(h);
            }

            if (valid.Count > 0)
            {
                nint fg = Win32Interop.GetForegroundWindow();
                int fgIdx = valid.IndexOf(fg);

                if (fgIdx >= 0 && !Win32Interop.IsIconic(fg))
                {
                    // Multi-window app: clicking while focused smoothly cycles to the next window!
                    if (valid.Count > 1)
                    {
                        nint next = valid[(fgIdx + 1) % valid.Count];
                        _workspaces.ActivateWindow(next);
                        ScheduleImmediateRefresh();
                        return;
                    }

                    // Single-window app: toggle minimize cleanly
                    Win32Interop.ShowWindow(fg, Win32Interop.SW_MINIMIZE);
                    ScheduleImmediateRefresh();
                    return;
                }

                _workspaces.ActivateWindow(valid[0]);
                ScheduleImmediateRefresh();
                return;
            }
        }

        LaunchNewInstance(app);
    }

    public void ActivateWindow(nint hwnd)
    {
        if (hwnd == 0 || !Win32Interop.IsWindow(hwnd))
            return;

        _workspaces.ActivateWindow(hwnd);
        ScheduleImmediateRefresh();
    }

    public void CycleAppWindow(DockAppInfo app, int direction = 1)
    {
        if (app.WindowHandles.Count == 0)
            return;

        var valid = app.WindowHandles.Where(Win32Interop.IsWindow).ToList();
        if (valid.Count == 0)
            return;

        nint fg = Win32Interop.GetForegroundWindow();
        int idx = valid.IndexOf(fg);
        int targetIdx = idx < 0
            ? 0
            : (idx + (direction >= 0 ? 1 : valid.Count - 1)) % valid.Count;

        _workspaces.ActivateWindow(valid[targetIdx]);
        ScheduleImmediateRefresh();
    }

    public void LaunchNewInstance(DockAppInfo app)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = app.ExecutablePath,
                Arguments = app.Arguments ?? string.Empty,
                UseShellExecute = true
            };
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            _logger.Warn(nameof(RunningAppsService), $"Could not launch '{app.Name}': {ex.Message}");
        }
    }

    public void CloseWindow(nint hwnd)
    {
        if (hwnd == 0) return;
        _workspaces.CloseWindow(hwnd);
        ScheduleImmediateRefresh();
    }

    public void CloseAllWindows(DockAppInfo app)
    {
        foreach (nint hwnd in app.WindowHandles)
            _workspaces.CloseWindow(hwnd);
        ScheduleImmediateRefresh();
    }

    public bool IsActiveWindowOverlappingBottomZone(
        int dockZoneHeightPx,
        double dockLeftPx = double.NaN,
        double dockRightPx = double.NaN)
    {
        nint monitor = Win32Interop.MonitorFromWindow(0, Win32Interop.MONITOR_DEFAULTTOPRIMARY);
        var info = new Win32Interop.MONITORINFO { cbSize = Marshal.SizeOf<Win32Interop.MONITORINFO>() };
        if (!Win32Interop.GetMonitorInfo(monitor, ref info))
            return false;

        int dockTopThreshold = info.rcMonitor.Bottom - dockZoneHeightPx;
        bool hasHorizontalBounds = double.IsFinite(dockLeftPx) && double.IsFinite(dockRightPx) && dockRightPx > dockLeftPx;

        // First check foreground window (fast path)
        nint fg = Win32Interop.GetForegroundWindow();
        if (IsWindowOverlappingRect(fg, monitor, dockTopThreshold, hasHorizontalBounds, dockLeftPx, dockRightPx))
            return true;

        // Also check any maximized visible window on the primary monitor & active workspace
        // so the dock stays dodged even if desktop focus momentarily shifts
        var snap = _snapshot;
        for (int i = 0; i < snap.Running.Count; i++)
        {
            var handles = snap.Running[i].Handles;
            for (int j = 0; j < handles.Count; j++)
            {
                nint h = handles[j];
                if (h == fg) continue;
                if (IsWindowOverlappingRect(h, monitor, dockTopThreshold, hasHorizontalBounds, dockLeftPx, dockRightPx))
                    return true;
            }
        }

        return false;
    }

    private bool IsWindowOverlappingRect(
        nint hwnd,
        nint primaryMonitor,
        int dockTopThreshold,
        bool hasHorizontalBounds,
        double dockLeftPx,
        double dockRightPx)
    {
        if (hwnd == 0 || !Win32Interop.IsWindowVisible(hwnd) || Win32Interop.IsIconic(hwnd))
            return false;

        if (Win32Interop.IsWindowCloaked(hwnd))
            return false;

        Win32Interop.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == (uint)_ownProcessId)
            return false;

        string cls = Win32Interop.GetWindowClassName(hwnd);
        if (IgnoredClasses.Contains(cls))
            return false;

        if (Win32Interop.MonitorFromWindow(hwnd, Win32Interop.MONITOR_DEFAULTTONEAREST) != primaryMonitor)
            return false;

        if (!Win32Interop.TryGetExtendedFrameBounds(hwnd, out var rect) &&
            !Win32Interop.GetWindowRect(hwnd, out rect))
            return false;

        if (rect.Height <= 120 || rect.Bottom <= dockTopThreshold)
            return false;

        if (hasHorizontalBounds)
        {
            // Only dodge if the window actually overlaps the dock horizontally (or is maximized)
            if (rect.Right <= dockLeftPx || rect.Left >= dockRightPx)
                return false;
        }

        return true;
    }

    public bool IsCursorAtBottomEdge(int thresholdPx, double minX = double.NaN, double maxX = double.NaN)
    {
        if (!Win32Interop.GetCursorPos(out var pt))
            return false;

        nint monitor = Win32Interop.MonitorFromWindow(0, Win32Interop.MONITOR_DEFAULTTOPRIMARY);
        var info = new Win32Interop.MONITORINFO { cbSize = Marshal.SizeOf<Win32Interop.MONITORINFO>() };
        if (!Win32Interop.GetMonitorInfo(monitor, ref info))
            return false;

        if (pt.Y < info.rcMonitor.Bottom - thresholdPx || pt.Y > info.rcMonitor.Bottom)
            return false;

        if (double.IsFinite(minX) && double.IsFinite(maxX) && maxX > minX)
            return pt.X >= minX && pt.X <= maxX;

        return pt.X >= info.rcMonitor.Left && pt.X <= info.rcMonitor.Right;
    }

    public bool TryGetCursorPositionPx(out int x, out int y)
    {
        if (Win32Interop.GetCursorPos(out var pt))
        {
            x = pt.X;
            y = pt.Y;
            return true;
        }
        x = 0;
        y = 0;
        return false;
    }

    private List<RunningGroup> EnumerateTopLevelApps(bool includeOtherWorkspaces, nint fg)
    {
        var groups = new Dictionary<string, RunningGroup>(StringComparer.OrdinalIgnoreCase);

        Win32Interop.EnumWindows((hwnd, _) =>
        {
            if (!IsTaskbarEligibleWindow(hwnd, out string title))
                return true;

            if (!includeOtherWorkspaces &&
                _settingsStore.Current.Workspaces.Enabled &&
                _workspaces.GetWorkspaceForWindow(hwnd) is not null &&
                !_workspaces.IsWindowOnActiveWorkspace(hwnd))
                return true;

            Win32Interop.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || pid == (uint)_ownProcessId)
                return true;

            string? exePath = TryGetProcessPathFast(pid);
            if (string.IsNullOrWhiteSpace(exePath))
                return true;

            string key = exePath;
            string exeNameKey = NormalizeExeKey(exePath);

            if (exeNameKey is "textinputhost" or "searchhost" or "startmenuexperiencehost" or "shellexperiencehost" or "lockapp")
                return true;

            if (!groups.TryGetValue(key, out var group))
            {
                string displayName = GetFriendlyName(exePath, title);
                group = new RunningGroup(key, exeNameKey, displayName, exePath, new List<nint>(), new List<DockWindowItem>());
                groups[key] = group;
            }

            group.Handles.Add(hwnd);
            group.Windows.Add(new DockWindowItem(hwnd, title, hwnd == fg, Win32Interop.IsIconic(hwnd)));
            return true;
        }, 0);

        return groups.Values.ToList();
    }

    private static bool IsTaskbarEligibleWindow(nint hwnd, out string title)
    {
        title = string.Empty;
        if (!Win32Interop.IsWindowVisible(hwnd))
            return false;

        if (Win32Interop.IsWindowCloaked(hwnd))
            return false;

        int exStyle = Win32Interop.GetWindowLong(hwnd, Win32Interop.GWL_EXSTYLE);
        if ((exStyle & Win32Interop.WS_EX_TOOLWINDOW) != 0)
            return false;

        nint owner = Win32Interop.GetWindow(hwnd, 4);
        if (owner != 0 && (exStyle & Win32Interop.WS_EX_APPWINDOW) == 0)
            return false;

        string cls = Win32Interop.GetWindowClassName(hwnd);
        if (IgnoredClasses.Contains(cls))
            return false;

        title = Win32Interop.GetWindowTitle(hwnd);
        return !string.IsNullOrWhiteSpace(title);
    }

    private string? TryGetProcessPathFast(uint pid)
    {
        if (_pidPathCache.TryGetValue(pid, out string? cached))
            return cached;

        nint hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc != 0)
        {
            try
            {
                var sb = new StringBuilder(512);
                int size = sb.Capacity;
                if (QueryFullProcessImageName(hProc, 0, sb, ref size) && size > 0)
                {
                    string path = sb.ToString();
                    if (_pidPathCache.Count > 512)
                        _pidPathCache.Clear();
                    _pidPathCache[pid] = path;
                    return path;
                }
            }
            finally
            {
                CloseHandle(hProc);
            }
        }

        return null;
    }

    private static string NormalizeExeKey(string path) =>
        Path.GetFileNameWithoutExtension(path).Trim().ToLowerInvariant();

    private string GetFriendlyName(string exePath, string windowTitle)
    {
        if (_friendlyNameCache.TryGetValue(exePath, out string? cached))
            return cached;

        string resolved = string.Empty;
        try
        {
            var ver = FileVersionInfo.GetVersionInfo(exePath);
            if (!string.IsNullOrWhiteSpace(ver.FileDescription) && ver.FileDescription.Length <= 28)
                resolved = ver.FileDescription.Trim();
            else if (!string.IsNullOrWhiteSpace(ver.ProductName) && ver.ProductName.Length <= 28)
                resolved = ver.ProductName.Trim();
        }
        catch { }

        if (string.IsNullOrWhiteSpace(resolved))
        {
            string name = Path.GetFileNameWithoutExtension(exePath);
            resolved = string.IsNullOrWhiteSpace(name)
                ? windowTitle
                : char.ToUpperInvariant(name[0]) + name[1..];
        }

        if (_friendlyNameCache.Count > 256)
            _friendlyNameCache.Clear();
        _friendlyNameCache[exePath] = resolved;
        return resolved;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _workspaces.WorkspaceChanged -= OnWorkspaceChanged;
        _foreground.ForegroundChanged -= OnForegroundChanged;
        _debounceTimer.Dispose();
        _pollTimer.Dispose();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(nint hProcess, uint dwFlags, StringBuilder lpExeName, ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);

    private sealed record RunningGroup(
        string Key,
        string ExeNameKey,
        string DisplayName,
        string ExecutablePath,
        List<nint> Handles,
        List<DockWindowItem> Windows);

    private sealed record SnapshotState(
        IReadOnlyList<RunningGroup> Running,
        nint ForegroundHandle,
        long TimestampTicks)
    {
        public static SnapshotState Empty { get; } = new(Array.Empty<RunningGroup>(), 0, 0);
    }
}
