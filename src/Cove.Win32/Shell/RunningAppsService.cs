using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.Win32.Native;

namespace Cove.Win32.Shell;

/// <summary>
/// Event-driven, zero-UI-stall tracker of open desktop applications for the Fluid Bottom Dock.
/// Uses fast QueryFullProcessImageNameW with PID caching + background snapshot generation so
/// GetDockItems() never blocks the WPF UI thread, reacts instantaneously to foreground/workspace
/// changes, and supports geometry-aware Smart Dodge and multi-window switching.
/// </summary>
public sealed class RunningAppsService : IRunningAppsService
{
    private static readonly int MonitorInfoSize = Marshal.SizeOf<Win32Interop.MONITORINFO>();

    private static readonly string[] IgnoredClasses =
    [
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow", "ApplicationFrameInputSinkWindow", "ForegroundStaging"
    ];

    private readonly int _ownProcessId = Environment.ProcessId;
    private readonly IWorkspaceService _workspaces;
    private readonly IForegroundWindowService _foreground;
    private readonly ISettingsStore _settingsStore;
    private readonly IShellLogger _logger;

    private readonly Timer _pollTimer;
    private readonly Timer _debounceTimer;
    private readonly ConcurrentDictionary<nint, byte> _flashingHandles = new();
    private Thread? _shellHookThread;
    private uint _shellHookThreadId;
    private nint _shellHookHwnd;
    private uint _shellHookMsg;
    private ShellHookWndProc? _shellHookProc;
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
        // WorkspaceChanged and ForegroundChanged drive instant 20ms refreshes; 4s timer is strictly a low-overhead fallback.
        _pollTimer = new Timer(_ => RefreshSnapshot(forceNotify: false), null, TimeSpan.FromMilliseconds(120), TimeSpan.FromSeconds(4));

        StartShellFlashHook();
    }

    private void OnWorkspaceChanged(object? sender, WorkspaceSnapshot snap)
    {
        if (!_disposed)
            ScheduleImmediateRefresh();
    }

    private void OnForegroundChanged(object? sender, ActiveAppSnapshot snap)
    {
        if (snap.WindowHandle != 0)
            _flashingHandles.TryRemove(snap.WindowHandle, out _);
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
                    if (_flashingHandles.ContainsKey(win.Handle))
                        sb.Append('!');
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

        // Pre-index active running groups & other-workspace windows once for O(P + W) lookup
        Dictionary<string, RunningGroup>? runningByExe = null;
        Dictionary<string, RunningGroup>? runningByPath = null;
        if (activeRunning.Count > 0)
        {
            runningByExe = new Dictionary<string, RunningGroup>(activeRunning.Count, StringComparer.OrdinalIgnoreCase);
            runningByPath = new Dictionary<string, RunningGroup>(activeRunning.Count, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < activeRunning.Count; i++)
            {
                var r = activeRunning[i];
                runningByExe.TryAdd(r.ExeNameKey, r);
                runningByPath.TryAdd(r.Key, r);
            }
        }

        Dictionary<string, List<WorkspaceWindowInfo>>? otherByExe = null;
        Dictionary<string, List<WorkspaceWindowInfo>>? otherByPath = null;
        if (filterWorkspace)
        {
            var allWs = _workspaces.GetSnapshot().AllWindows;
            if (allWs.Count > 0)
            {
                otherByExe = new Dictionary<string, List<WorkspaceWindowInfo>>(StringComparer.OrdinalIgnoreCase);
                otherByPath = new Dictionary<string, List<WorkspaceWindowInfo>>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < allWs.Count; i++)
                {
                    var w = allWs[i];
                    if (string.IsNullOrWhiteSpace(w.ExecutablePath))
                        continue;

                    string exeKey = NormalizeExeKey(w.ExecutablePath);
                    if (!otherByExe.TryGetValue(exeKey, out var byExeList))
                    {
                        byExeList = new List<WorkspaceWindowInfo>(2);
                        otherByExe[exeKey] = byExeList;
                    }
                    byExeList.Add(w);

                    if (!otherByPath.TryGetValue(w.ExecutablePath, out var byPathList))
                    {
                        byPathList = new List<WorkspaceWindowInfo>(2);
                        otherByPath[w.ExecutablePath] = byPathList;
                    }
                    byPathList.Add(w);
                }
            }
        }

        var consumedRunning = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<DockAppInfo>(pinnedApps.Count + activeRunning.Count);

        for (int p = 0; p < pinnedApps.Count; p++)
        {
            var pin = pinnedApps[p];
            string pinExeName = NormalizeExeKey(pin.ExecutablePath);
            RunningGroup? match = null;
            if (runningByExe is not null)
            {
                if (!runningByExe.TryGetValue(pinExeName, out match))
                    runningByPath!.TryGetValue(pin.ExecutablePath, out match);
            }

            if (match is not null)
            {
                bool flashing = HasAnyFlashingHandle(match.Handles);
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
                    Windows: match.Windows,
                    IsDemandingAttention: flashing));
            }
            else
            {
                List<WorkspaceWindowInfo>? otherWsWins = null;
                if (otherByExe is not null)
                {
                    if (!otherByExe.TryGetValue(pinExeName, out otherWsWins))
                        otherByPath!.TryGetValue(pin.ExecutablePath, out otherWsWins);
                }

                if (otherWsWins is { Count: > 0 })
                {
                    var winItems = new List<DockWindowItem>(otherWsWins.Count);
                    var handles = new List<nint>(otherWsWins.Count);
                    for (int i = 0; i < otherWsWins.Count; i++)
                    {
                        var w = otherWsWins[i];
                        handles.Add(w.Handle);
                        winItems.Add(new DockWindowItem(w.Handle, w.WindowTitle, false, w.IsMinimized));
                    }

                    result.Add(new DockAppInfo(
                        pin.Id,
                        pin.Name,
                        otherWsWins[0].ExecutablePath ?? pin.ExecutablePath,
                        pin.Arguments,
                        IsPinned: true,
                        IsRunning: false,
                        IsFocused: false,
                        WindowHandles: handles,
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

        for (int i = 0; i < activeRunning.Count; i++)
        {
            var run = activeRunning[i];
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
                Windows: run.Windows,
                IsDemandingAttention: HasAnyFlashingHandle(run.Handles)));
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
            using var _ = Process.Start(psi);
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

    public void MoveWindowToScreenPoint(nint hwnd, int screenX, int screenY)
    {
        if (hwnd == 0 || !Win32Interop.IsWindow(hwnd))
            return;

        try
        {
            // Restore first if minimized or maximized so Windows allows cross-monitor repositioning
            if (Win32Interop.IsIconic(hwnd) || Win32Interop.IsZoomed(hwnd))
                Win32Interop.ShowWindow(hwnd, Win32Interop.SW_RESTORE);

            if (!Win32Interop.GetWindowRect(hwnd, out var rect))
                return;

            int width = Math.Max(320, rect.Width);
            int height = Math.Max(200, rect.Height);

            var pt = new Win32Interop.POINT { X = screenX, Y = screenY };
            nint targetMon = Win32Interop.MonitorFromPoint(pt, Win32Interop.MONITOR_DEFAULTTONEAREST);
            var monInfo = new Win32Interop.MONITORINFO { cbSize = MonitorInfoSize };
            int x = screenX - (width / 2);
            int y = screenY - Math.Min(48, height / 4);

            if (targetMon != 0 && Win32Interop.GetMonitorInfo(targetMon, ref monInfo))
            {
                var work = monInfo.rcWork;
                width = Math.Min(width, Math.Max(320, work.Width));
                height = Math.Min(height, Math.Max(200, work.Height));
                x = Math.Clamp(x, work.Left, Math.Max(work.Left, work.Right - width));
                y = Math.Clamp(y, work.Top, Math.Max(work.Top, work.Bottom - height));
            }

            // Use SWP_ASYNCWINDOWPOS so a hung app can never block the Dock UI thread
            Win32Interop.SetWindowPos(
                hwnd,
                0,
                x,
                y,
                width,
                height,
                Win32Interop.SWP_NOZORDER | Win32Interop.SWP_ASYNCWINDOWPOS);

            _workspaces.ActivateWindow(hwnd);
            ScheduleImmediateRefresh();
        }
        catch (Exception ex)
        {
            _logger.Warn(nameof(RunningAppsService), $"MoveWindowToScreenPoint failed: {ex.Message}");
        }
    }

    public bool IsActiveWindowOverlappingBottomZone(
        int dockZoneHeightPx,
        double dockLeftPx = double.NaN,
        double dockRightPx = double.NaN)
    {
        nint monitor = Win32Interop.MonitorFromWindow(0, Win32Interop.MONITOR_DEFAULTTOPRIMARY);
        var info = new Win32Interop.MONITORINFO { cbSize = MonitorInfoSize };
        if (!Win32Interop.GetMonitorInfo(monitor, ref info))
            return false;

        int dockTopThreshold = info.rcMonitor.Bottom - dockZoneHeightPx;
        bool hasHorizontalBounds = double.IsFinite(dockLeftPx) && double.IsFinite(dockRightPx) && dockRightPx > dockLeftPx;

        // First check foreground window (fast path)
        nint fg = Win32Interop.GetForegroundWindow();
        if (IsWindowOverlappingRect(fg, monitor, dockTopThreshold, hasHorizontalBounds, dockLeftPx, dockRightPx, checkShellClass: true))
            return true;

        // Also check any visible window on the primary monitor & active workspace
        // so the dock stays dodged even if desktop focus momentarily shifts.
        // Windows in _snapshot.Running already passed IsTaskbarEligibleWindow (non-shell, non-own-process).
        var snap = _snapshot;
        for (int i = 0; i < snap.Running.Count; i++)
        {
            var handles = snap.Running[i].Handles;
            for (int j = 0; j < handles.Count; j++)
            {
                nint h = handles[j];
                if (h == fg) continue;
                if (IsWindowOverlappingRect(h, monitor, dockTopThreshold, hasHorizontalBounds, dockLeftPx, dockRightPx, checkShellClass: false))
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
        double dockRightPx,
        bool checkShellClass)
    {
        if (hwnd == 0 || !Win32Interop.IsWindowVisible(hwnd) || Win32Interop.IsIconic(hwnd))
            return false;

        if (checkShellClass)
        {
            Win32Interop.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == (uint)_ownProcessId)
                return false;
        }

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

        if (checkShellClass && Win32Interop.WindowClassMatchesAny(hwnd, IgnoredClasses))
            return false;

        if (Win32Interop.IsWindowCloaked(hwnd))
            return false;

        return true;
    }

    public bool IsCursorAtBottomEdge(int thresholdPx, double minX = double.NaN, double maxX = double.NaN)
    {
        if (!Win32Interop.GetCursorPos(out var pt))
            return false;

        nint monitor = Win32Interop.MonitorFromWindow(0, Win32Interop.MONITOR_DEFAULTTOPRIMARY);
        var info = new Win32Interop.MONITORINFO { cbSize = MonitorInfoSize };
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

            string? exePath = ProcessMetadataCache.TryGetExecutablePath(pid);
            if (string.IsNullOrWhiteSpace(exePath))
                return true;

            string key = exePath;
            string exeNameKey = NormalizeExeKey(exePath);

            if (exeNameKey is "textinputhost" or "searchhost" or "startmenuexperiencehost" or "shellexperiencehost" or "lockapp")
                return true;

            if (!groups.TryGetValue(key, out var group))
            {
                string displayName = ProcessMetadataCache.GetFriendlyName(exePath, title);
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

        if (Win32Interop.WindowClassMatchesAny(hwnd, IgnoredClasses))
            return false;

        title = Win32Interop.GetWindowTitle(hwnd);
        return !string.IsNullOrWhiteSpace(title);
    }

    private static string NormalizeExeKey(string path) =>
        Path.GetFileNameWithoutExtension(path).Trim().ToLowerInvariant();

    private bool HasAnyFlashingHandle(IReadOnlyList<nint> handles)
    {
        if (_flashingHandles.IsEmpty) return false;
        for (int i = 0; i < handles.Count; i++)
        {
            if (_flashingHandles.ContainsKey(handles[i]))
                return true;
        }
        return false;
    }

    private void StartShellFlashHook()
    {
        _shellHookMsg = Win32Interop.RegisterWindowMessage("SHELLHOOK");
        if (_shellHookMsg == 0) return;

        _shellHookThread = new Thread(ShellHookLoop)
        {
            Name = "Cove.ShellFlashHook",
            IsBackground = true
        };
        _shellHookThread.Start();
    }

    private void ShellHookLoop()
    {
        const int HSHELL_FLASH = 0x8006; // HSHELL_REDRAW | HSHELL_HIGHBIT
        const int HSHELL_WINDOWDESTROYED = 2;
        const int HSHELL_WINDOWACTIVATED = 4;
        const int HSHELL_RUDEAPPACTIVATED = 0x8004;

        _shellHookThreadId = Win32Interop.GetCurrentThreadId();
        _shellHookProc = (hwnd, msg, wParam, lParam) =>
        {
            if (msg == _shellHookMsg && lParam != 0)
            {
                int code = wParam.ToInt32();
                if (code == HSHELL_FLASH)
                {
                    if (lParam != Win32Interop.GetForegroundWindow())
                    {
                        _flashingHandles[lParam] = 1;
                        ScheduleImmediateRefresh();
                    }
                }
                else if (code is HSHELL_WINDOWDESTROYED or HSHELL_WINDOWACTIVATED or HSHELL_RUDEAPPACTIVATED)
                {
                    if (_flashingHandles.TryRemove(lParam, out _))
                        ScheduleImmediateRefresh();
                }
                return 0;
            }

            if (msg == Win32Interop.WM_CLOSE)
            {
                PostQuitMessage(0);
                return 0;
            }

            return DefWindowProc(hwnd, msg, wParam, lParam);
        };

        nint hInst = Win32Interop.GetModuleHandle(null);
        string clsName = $"CoveShellHook_{Environment.ProcessId}_{Guid.NewGuid():N}";
        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_shellHookProc),
            hInstance = hInst,
            lpszClassName = clsName
        };
        if (RegisterClassEx(ref wc) == 0) return;

        try
        {
            _shellHookHwnd = CreateWindowEx(
                Win32Interop.WS_EX_TOOLWINDOW | Win32Interop.WS_EX_NOACTIVATE,
                clsName, string.Empty, Win32Interop.WS_POPUP,
                0, 0, 0, 0, 0, 0, hInst, 0);
            if (_shellHookHwnd == 0) return;

            RegisterShellHookWindow(_shellHookHwnd);
            while (!_disposed && Win32Interop.GetMessage(out var m, 0, 0, 0) > 0)
            {
                Win32Interop.TranslateMessage(ref m);
                Win32Interop.DispatchMessage(ref m);
            }
        }
        finally
        {
            if (_shellHookHwnd != 0)
            {
                DeregisterShellHookWindow(_shellHookHwnd);
                DestroyWindow(_shellHookHwnd);
                _shellHookHwnd = 0;
            }
            UnregisterClass(clsName, hInst);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _workspaces.WorkspaceChanged -= OnWorkspaceChanged;
        _foreground.ForegroundChanged -= OnForegroundChanged;
        _debounceTimer.Dispose();
        _pollTimer.Dispose();

        nint shHwnd = _shellHookHwnd;
        if (shHwnd != 0)
            PostMessage(shHwnd, Win32Interop.WM_CLOSE, 0, 0);
        else if (_shellHookThreadId != 0)
            Win32Interop.PostThreadMessage(_shellHookThreadId, Win32Interop.WM_QUIT, 0, 0);
        _shellHookThread?.Join(300);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint ShellHookWndProc(nint hwnd, uint msg, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool UnregisterClass(string lpClassName, nint hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(
        int dwExStyle, string lpClassName, string lpWindowName, int dwStyle,
        int x, int y, int nWidth, int nHeight,
        nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint DefWindowProc(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool RegisterShellHookWindow(nint hwnd);

    [DllImport("user32.dll")]
    private static extern bool DeregisterShellHookWindow(nint hwnd);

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
