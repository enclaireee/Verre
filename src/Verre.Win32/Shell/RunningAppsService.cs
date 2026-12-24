using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Verre.Core.Config;
using Verre.Core.Contracts;
using Verre.Win32.Native;

namespace Verre.Win32.Shell;

/// <summary>
/// Tracks open desktop applications for the minimal floating Bottom Dock (strictly filtered
/// to the active workspace when Linux-style workspaces are enabled) and evaluates Smart Dodge.
/// </summary>
public sealed class RunningAppsService : IRunningAppsService
{
    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow", "ApplicationFrameInputSinkWindow", "ForegroundStaging"
    };

    private readonly int _ownProcessId = Environment.ProcessId;
    private readonly IWorkspaceService _workspaces;
    private readonly ISettingsStore _settingsStore;
    private readonly IShellLogger _logger;
    private readonly ConcurrentDictionary<string, string> _friendlyNameCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _pollTimer;
    private int _isPolling;
    private volatile bool _disposed;
    private string _lastSignature = string.Empty;

    public event EventHandler? AppsChanged;

    public RunningAppsService(
        IWorkspaceService workspaces,
        ISettingsStore settingsStore,
        IShellLogger logger)
    {
        _workspaces = workspaces;
        _settingsStore = settingsStore;
        _logger = logger;

        _workspaces.WorkspaceChanged += OnWorkspaceChanged;
        _pollTimer = new Timer(_ => PollWindows(), null, TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(750));
    }

    private void OnWorkspaceChanged(object? sender, WorkspaceSnapshot snap)
    {
        if (!_disposed)
            AppsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void PollWindows()
    {
        if (_disposed || Interlocked.Exchange(ref _isPolling, 1) != 0)
            return;

        try
        {
            var running = EnumerateTopLevelApps(includeOtherWorkspaces: false, resolveFriendlyNames: false);
            nint fg = Win32Interop.GetForegroundWindow();
            string sig = $"{_workspaces.ActiveWorkspace}|{fg}|" + string.Join(";", running.Select(r => $"{r.Key}:{r.Handles.Count}"));
            if (!string.Equals(sig, _lastSignature, StringComparison.Ordinal))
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
            Interlocked.Exchange(ref _isPolling, 0);
        }
    }

    public IReadOnlyList<DockAppInfo> GetDockItems(IReadOnlyList<PinnedAppEntry> pinnedApps)
    {
        bool filterWorkspace = _settingsStore.Current.Workspaces.Enabled &&
                               _settingsStore.Current.Workspaces.DockFilterCurrentWorkspace;

        var activeRunning = EnumerateTopLevelApps(includeOtherWorkspaces: !filterWorkspace, resolveFriendlyNames: true);
        var allWorkspaceWindows = filterWorkspace
            ? _workspaces.GetSnapshot().AllWindows
            : Array.Empty<WorkspaceWindowInfo>();

        nint fg = Win32Interop.GetForegroundWindow();
        var consumedRunning = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<DockAppInfo>();

        foreach (var pin in pinnedApps)
        {
            string pinExeName = NormalizeExeKey(pin.ExecutablePath);
            var match = activeRunning.FirstOrDefault(r =>
                string.Equals(r.ExeNameKey, pinExeName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(r.Key, pin.ExecutablePath, StringComparison.OrdinalIgnoreCase));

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
                    WindowHandles: match.Handles));
            }
            else
            {
                // Check if this pinned app is running on another workspace so the Dock can indicate & jump to it
                var otherWsWins = filterWorkspace
                    ? allWorkspaceWindows
                        .Where(w => !string.IsNullOrWhiteSpace(w.ExecutablePath) &&
                                    (string.Equals(NormalizeExeKey(w.ExecutablePath), pinExeName, StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(w.ExecutablePath, pin.ExecutablePath, StringComparison.OrdinalIgnoreCase)))
                        .ToList()
                    : new List<WorkspaceWindowInfo>();

                if (otherWsWins.Count > 0)
                {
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
                        OtherWorkspaceIndex: otherWsWins[0].WorkspaceIndex));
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
                        WindowHandles: Array.Empty<nint>()));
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
                WindowHandles: run.Handles));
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
                    return;
                }
            }
        }

        if (app.IsRunning && app.WindowHandles.Count > 0)
        {
            nint fg = Win32Interop.GetForegroundWindow();
            nint firstValid = 0;
            foreach (nint h in app.WindowHandles)
            {
                if (!Win32Interop.IsWindow(h))
                    continue;
                if (firstValid == 0)
                    firstValid = h;
                if (h == fg && !Win32Interop.IsIconic(h))
                {
                    Win32Interop.ShowWindow(h, Win32Interop.SW_MINIMIZE);
                    return;
                }
            }

            if (firstValid != 0)
            {
                _workspaces.ActivateWindow(firstValid);
                return;
            }
        }

        LaunchNewInstance(app);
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

    public void CloseAllWindows(DockAppInfo app)
    {
        foreach (nint hwnd in app.WindowHandles)
            _workspaces.CloseWindow(hwnd);
    }

    public bool IsActiveWindowOverlappingBottomZone(int dockZoneHeightPx)
    {
        nint fg = Win32Interop.GetForegroundWindow();
        if (fg == 0 || !Win32Interop.IsWindowVisible(fg) || Win32Interop.IsIconic(fg))
            return false;

        Win32Interop.GetWindowThreadProcessId(fg, out uint pid);
        if (pid == (uint)_ownProcessId)
            return false;

        string cls = Win32Interop.GetWindowClassName(fg);
        if (IgnoredClasses.Contains(cls))
            return false;

        if (!Win32Interop.TryGetExtendedFrameBounds(fg, out var rect) &&
            !Win32Interop.GetWindowRect(fg, out rect))
            return false;

        nint monitor = Win32Interop.MonitorFromWindow(fg, Win32Interop.MONITOR_DEFAULTTONEAREST);
        var info = new Win32Interop.MONITORINFO { cbSize = Marshal.SizeOf<Win32Interop.MONITORINFO>() };
        if (!Win32Interop.GetMonitorInfo(monitor, ref info))
            return false;

        if ((info.dwFlags & Win32Interop.MONITOR_DEFAULTTOPRIMARY) == 0)
            return false;

        int dockTopThreshold = info.rcMonitor.Bottom - dockZoneHeightPx;
        return rect.Bottom > dockTopThreshold && rect.Height > 120;
    }

    public bool IsCursorAtBottomEdge(int thresholdPx)
    {
        if (!Win32Interop.GetCursorPos(out var pt))
            return false;

        nint monitor = Win32Interop.MonitorFromWindow(0, Win32Interop.MONITOR_DEFAULTTOPRIMARY);
        var info = new Win32Interop.MONITORINFO { cbSize = Marshal.SizeOf<Win32Interop.MONITORINFO>() };
        if (!Win32Interop.GetMonitorInfo(monitor, ref info))
            return false;

        return pt.X >= info.rcMonitor.Left &&
               pt.X <= info.rcMonitor.Right &&
               pt.Y >= info.rcMonitor.Bottom - thresholdPx &&
               pt.Y <= info.rcMonitor.Bottom;
    }

    private List<RunningGroup> EnumerateTopLevelApps(bool includeOtherWorkspaces, bool resolveFriendlyNames)
    {
        var groups = new Dictionary<string, RunningGroup>(StringComparer.OrdinalIgnoreCase);

        Win32Interop.EnumWindows((hwnd, _) =>
        {
            if (!IsTaskbarEligibleWindow(hwnd))
                return true;

            if (!includeOtherWorkspaces &&
                _settingsStore.Current.Workspaces.Enabled &&
                _workspaces.GetWorkspaceForWindow(hwnd) is not null &&
                !_workspaces.IsWindowOnActiveWorkspace(hwnd))
                return true;

            Win32Interop.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || pid == (uint)_ownProcessId)
                return true;

            string? exePath = TryGetProcessPath((int)pid);
            if (string.IsNullOrWhiteSpace(exePath))
                return true;

            string key = exePath;
            string exeNameKey = NormalizeExeKey(exePath);

            if (exeNameKey is "textinputhost" or "searchhost" or "startmenuexperiencehost" or "shellexperiencehost" or "lockapp")
                return true;

            if (!groups.TryGetValue(key, out var group))
            {
                string displayName = resolveFriendlyNames ? GetFriendlyName(exePath, hwnd) : exeNameKey;
                group = new RunningGroup(key, exeNameKey, displayName, exePath, new List<nint>());
                groups[key] = group;
            }
            group.Handles.Add(hwnd);
            return true;
        }, 0);

        return groups.Values.ToList();
    }

    private static bool IsTaskbarEligibleWindow(nint hwnd)
    {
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

        string title = Win32Interop.GetWindowTitle(hwnd);
        return !string.IsNullOrWhiteSpace(title);
    }

    private static string? TryGetProcessPath(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return proc.MainModule?.FileName;
        }
        catch
        {
            return null;
        }
    }

    private static string NormalizeExeKey(string path) =>
        Path.GetFileNameWithoutExtension(path).Trim().ToLowerInvariant();

    private string GetFriendlyName(string exePath, nint hwnd)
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
                ? Win32Interop.GetWindowTitle(hwnd)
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
        _pollTimer.Dispose();
    }

    private sealed record RunningGroup(
        string Key,
        string ExeNameKey,
        string DisplayName,
        string ExecutablePath,
        List<nint> Handles);
}
