using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Verre.Core.Config;
using Verre.Core.Contracts;
using Verre.Core.Workspaces;
using Verre.Win32.Native;

namespace Verre.Win32.Workspaces;

/// <summary>
/// Linux/Hyprland-style instant workspace manager backed by DWM Cloaking (WCA_CLOAK = 17),
/// triple-safe WorkspaceGuard crash recovery, invisible-border-aware snapping, and opt-in BSP auto-tiling.
/// </summary>
public sealed class CloakWorkspaceService : IWorkspaceService
{
    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow", "ApplicationFrameInputSinkWindow",
        "ForegroundStaging", "TaskListThumbnailWnd", "MultitaskingViewFrame"
    };

    private static readonly HashSet<string> IgnoredProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "textinputhost", "searchhost", "startmenuexperiencehost",
        "shellexperiencehost", "lockapp"
    };

    private readonly int _ownProcessId = Environment.ProcessId;
    private readonly ISettingsStore _settingsStore;
    private readonly IWindowEffectsService _effects;
    private readonly IOsdBus _osd;
    private readonly IShellLogger _logger;
    private readonly WorkspaceGuard _guard;
    private readonly WorkspaceStateMachine _state;
    private readonly SnapGeometryCalculator _snapper = new();
    private readonly object _sync = new();

    private readonly ConcurrentDictionary<nint, WindowMeta> _metaCache = new();
    private readonly ConcurrentDictionary<nint, byte[]> _thumbnailCache = new();

    private Win32Interop.WinEventDelegate? _winEventDelegate;
    private nint _foregroundHook;
    private nint _lifecycleHook;
    private Timer? _reconcileTimer;
    private bool _started;
    private bool _disposed;

    public int ActiveWorkspace
    {
        get { lock (_sync) return _state.ActiveWorkspace; }
    }

    public event EventHandler<WorkspaceSnapshot>? WorkspaceChanged;

    public CloakWorkspaceService(
        ISettingsStore settingsStore,
        IWindowEffectsService effects,
        IOsdBus osd,
        IShellLogger logger)
    {
        _settingsStore = settingsStore;
        _effects = effects;
        _osd = osd;
        _logger = logger;
        _guard = new WorkspaceGuard(logger);

        var ws = settingsStore.Current.Workspaces;
        _state = new WorkspaceStateMachine(ws.MaxWorkspaces, ws.DefaultAutoTile);
        _settingsStore.SettingsChanged += (_, updated) =>
        {
            lock (_sync)
                _state.Configure(updated.Workspaces.MaxWorkspaces, updated.Workspaces.DefaultAutoTile);
            PublishChanged();
        };
    }

    public void Start()
    {
        if (_started) return;
        _started = true;

        // 1. Recover any windows that stayed cloaked if a prior Verre session crashed hard
        _guard.RecoverFromPreviousCrash();

        // 2. Discover all currently open user windows
        ReconcileWindows(initial: true);

        // 3. Install zero-poll WinEvent hooks for foreground focus & window create/destroy
        _winEventDelegate = OnWinEvent;
        _foregroundHook = Win32Interop.SetWinEventHook(
            Win32Interop.EVENT_SYSTEM_FOREGROUND,
            Win32Interop.EVENT_SYSTEM_FOREGROUND,
            0, _winEventDelegate, 0, 0,
            Win32Interop.WINEVENT_OUTOFCONTEXT | Win32Interop.WINEVENT_SKIPOWNPROCESS);

        _lifecycleHook = Win32Interop.SetWinEventHook(
            Win32Interop.EVENT_OBJECT_CREATE,
            Win32Interop.EVENT_OBJECT_SHOW,
            0, _winEventDelegate, 0, 0,
            Win32Interop.WINEVENT_OUTOFCONTEXT | Win32Interop.WINEVENT_SKIPOWNPROCESS);

        // 4. Lightweight reconciliation heartbeat for UWP/Electron windows that bypass standard create hooks
        _reconcileTimer = new Timer(_ => ReconcileWindows(initial: false), null, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(1100));
        PublishChanged();
    }

    private void OnWinEvent(nint hook, uint eventType, nint hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (hwnd == 0 || idObject != 0)
            return;

        if (eventType == Win32Interop.EVENT_SYSTEM_FOREGROUND)
        {
            ThreadPool.QueueUserWorkItem(_ => HandleForegroundEvent(hwnd));
        }
        else if (eventType is Win32Interop.EVENT_OBJECT_DESTROY)
        {
            bool changed;
            lock (_sync)
                changed = _state.UnregisterWindow(hwnd);
            _metaCache.TryRemove(hwnd, out _);
            _thumbnailCache.TryRemove(hwnd, out _);
            if (changed)
            {
                if (IsCurrentWorkspaceAutoTiling()) RetileCurrentWorkspace();
                PublishChanged();
            }
        }
        else if (eventType is Win32Interop.EVENT_OBJECT_SHOW or Win32Interop.EVENT_OBJECT_CREATE)
        {
            ThreadPool.QueueUserWorkItem(_ => TryTrackWindow(hwnd, initial: false));
        }
    }

    private void HandleForegroundEvent(nint hwnd)
    {
        if (!IsEligibleManagedWindow(hwnd, allowManagedCloaked: true))
            return;

        bool changed = false;
        int? targetSwitchWs = null;

        lock (_sync)
        {
            var existingWs = _state.GetWorkspace(hwnd);
            if (existingWs is null)
            {
                var meta = RefreshMeta(hwnd);
                if (meta is null) return;
                int assigned = _state.RegisterWindow(hwnd, meta.ProcessName, _settingsStore.Current.Workspaces.AppRules);
                if (assigned != _state.ActiveWorkspace)
                    _guard.CloakWindow(hwnd);
                changed = true;
            }
            else
            {
                // If an external launcher/toast focused a window on another workspace, follow it cleanly!
                if (!_state.IsVisibleOnActiveWorkspace(hwnd))
                    targetSwitchWs = existingWs.Value;
                _state.RecordFocus(hwnd);
                RefreshMeta(hwnd);
            }
        }

        if (targetSwitchWs is int ws)
        {
            SwitchToWorkspace(ws);
            return;
        }

        if (changed)
            PublishChanged();
    }

    private void TryTrackWindow(nint hwnd, bool initial)
    {
        if (!IsEligibleManagedWindow(hwnd, allowManagedCloaked: false))
            return;

        bool newlyAdded = false;
        bool shouldCloak = false;

        lock (_sync)
        {
            if (_state.GetWorkspace(hwnd) is not null)
                return;

            var meta = RefreshMeta(hwnd);
            if (meta is null) return;

            int assigned = _state.RegisterWindow(
                hwnd,
                meta.ProcessName,
                initial ? null : _settingsStore.Current.Workspaces.AppRules,
                explicitWorkspace: initial ? 1 : null);

            newlyAdded = true;
            shouldCloak = assigned != _state.ActiveWorkspace;
        }

        if (shouldCloak)
            _guard.CloakWindow(hwnd);
        else if (newlyAdded && IsCurrentWorkspaceAutoTiling())
            RetileCurrentWorkspace();

        if (newlyAdded)
            PublishChanged();
    }

    private void ReconcileWindows(bool initial)
    {
        if (_disposed) return;

        var discovered = new HashSet<nint>();
        var newlyAdded = new List<(nint Handle, bool ShouldCloak)>();

        Win32Interop.EnumWindows((hwnd, _) =>
        {
            if (!IsEligibleManagedWindow(hwnd, allowManagedCloaked: true))
                return true;

            discovered.Add(hwnd);
            return true;
        }, 0);

        bool changed = false;
        lock (_sync)
        {
            int beforeCount = _metaCache.Count;
            _state.PruneMissingWindows(discovered);
            foreach (nint cached in _metaCache.Keys)
            {
                if (!discovered.Contains(cached))
                {
                    _metaCache.TryRemove(cached, out _);
                    _thumbnailCache.TryRemove(cached, out _);
                    changed = true;
                }
            }

            foreach (nint hwnd in discovered)
            {
                var meta = RefreshMeta(hwnd);
                if (meta is null) continue;

                if (_state.GetWorkspace(hwnd) is null)
                {
                    int assigned = _state.RegisterWindow(
                        hwnd,
                        meta.ProcessName,
                        initial ? null : _settingsStore.Current.Workspaces.AppRules,
                        explicitWorkspace: initial ? 1 : null);
                    newlyAdded.Add((hwnd, assigned != _state.ActiveWorkspace));
                    changed = true;
                }
            }

            nint fg = Win32Interop.GetForegroundWindow();
            if (fg != 0 && discovered.Contains(fg))
                _state.RecordFocus(fg);

            if (beforeCount != _metaCache.Count)
                changed = true;
        }

        foreach (var (hwnd, shouldCloak) in newlyAdded)
        {
            if (shouldCloak)
                _guard.CloakWindow(hwnd);
        }

        if (newlyAdded.Count > 0 && IsCurrentWorkspaceAutoTiling())
            RetileCurrentWorkspace();

        if (changed)
            PublishChanged();
    }

    public void SwitchToWorkspace(int workspaceOneBased)
    {
        if (!_settingsStore.Current.Workspaces.Enabled)
            return;

        WorkspaceSwitchPlan plan;
        List<nint> outgoingVisible;

        lock (_sync)
        {
            int max = _state.MaxWorkspaces;
            int target = Math.Clamp(workspaceOneBased, 1, max);
            if (target == _state.ActiveWorkspace)
            {
                PublishWorkspaceOsd(target);
                return;
            }

            outgoingVisible = _state.GetWindowsInWorkspace(_state.ActiveWorkspace, includeSticky: false).ToList();
            plan = _state.SwitchTo(target);
        }

        // Capture lightweight snapshots of outgoing windows in background BEFORE cloaking finishes?
        // Wait: capture fast while visible ONLY for active foreground window so switch stays <5ms,
        // or capture synchronously only if tiny; better: snapshot outgoing visible windows asynchronously
        // on previous focus or quickly here with a strict time budget.
        foreach (nint outHwnd in outgoingVisible.Take(4))
        {
            if (!_thumbnailCache.ContainsKey(outHwnd))
            {
                byte[]? png = _effects.CaptureWindowThumbnailPng(outHwnd, maxWidth: 320);
                if (png is not null)
                    _thumbnailCache[outHwnd] = png;
            }
        }

        // 1. UNCLOAK target workspace windows FIRST to guarantee zero desktop flash
        foreach (nint hwnd in plan.WindowsToShow)
            _guard.UncloakWindow(hwnd);

        // 2. Focus target workspace's MRU window
        if (plan.FocusCandidate != 0 && Win32Interop.IsWindow(plan.FocusCandidate))
            Win32Interop.ForceSetForegroundWindow(plan.FocusCandidate);

        // 3. CLOAK outgoing workspace windows AFTER target windows are mapped
        foreach (nint hwnd in plan.WindowsToCloak)
            _guard.CloakWindow(hwnd);

        if (IsCurrentWorkspaceAutoTiling())
            RetileCurrentWorkspace();

        PublishWorkspaceOsd(plan.TargetWorkspace);
        PublishChanged();
    }

    public void SwitchRelative(int delta)
    {
        int target;
        lock (_sync)
            target = _state.GetRelativeWorkspace(delta);
        SwitchToWorkspace(target);
    }

    public void MoveWindowToWorkspace(nint hwnd, int workspaceOneBased, bool follow)
    {
        if (hwnd == 0 || !Win32Interop.IsWindow(hwnd)) return;

        int target;
        int currentWs;
        lock (_sync)
        {
            currentWs = _state.ActiveWorkspace;
            if (_state.GetWorkspace(hwnd) is null)
                _state.RegisterWindow(hwnd, RefreshMeta(hwnd)?.ProcessName);
            (_, target) = _state.MoveWindow(hwnd, workspaceOneBased);
        }

        if (target == currentWs)
        {
            _guard.UncloakWindow(hwnd);
            if (IsCurrentWorkspaceAutoTiling()) RetileCurrentWorkspace();
            PublishChanged();
            return;
        }

        if (follow)
        {
            SwitchToWorkspace(target);
            Win32Interop.ForceSetForegroundWindow(hwnd);
        }
        else
        {
            byte[]? png = _effects.CaptureWindowThumbnailPng(hwnd, maxWidth: 320);
            if (png is not null) _thumbnailCache[hwnd] = png;

            _guard.CloakWindow(hwnd);
            if (IsCurrentWorkspaceAutoTiling()) RetileCurrentWorkspace();

            // Focus next remaining window on current workspace
            nint nextFocus;
            lock (_sync) nextFocus = _state.GetFocusCandidate(currentWs);
            if (nextFocus != 0 && Win32Interop.IsWindow(nextFocus))
                Win32Interop.ForceSetForegroundWindow(nextFocus);

            _osd.Publish(new OsdNotification(
                OsdKind.Workspace,
                "\uE8A7",
                $"Moved to Workspace {target}",
                DurationMs: _settingsStore.Current.Osd.DurationMs));
            PublishChanged();
        }
    }

    public void MoveForegroundToWorkspace(int workspaceOneBased)
    {
        nint fg = Win32Interop.GetForegroundWindow();
        if (!IsEligibleManagedWindow(fg, allowManagedCloaked: false))
            return;

        MoveWindowToWorkspace(fg, workspaceOneBased, _settingsStore.Current.Workspaces.FollowMovedWindow);
    }

    public void ToggleSticky(nint hwnd)
    {
        if (hwnd == 0 || !IsEligibleManagedWindow(hwnd, allowManagedCloaked: true))
            return;

        bool sticky;
        lock (_sync)
            sticky = _state.ToggleSticky(hwnd);

        if (sticky)
            _guard.UncloakWindow(hwnd);

        _osd.Publish(new OsdNotification(
            OsdKind.Toast,
            "\uE718",
            sticky ? "Pinned across all workspaces" : "Unpinned from all workspaces",
            DurationMs: _settingsStore.Current.Osd.DurationMs));
        PublishChanged();
    }

    public void ToggleStickyForeground() => ToggleSticky(Win32Interop.GetForegroundWindow());

    public void ToggleAutoTiling(int? workspaceOneBased = null)
    {
        int ws;
        bool enabled;
        lock (_sync)
        {
            ws = Math.Clamp(workspaceOneBased ?? _state.ActiveWorkspace, 1, _state.MaxWorkspaces);
            enabled = _state.ToggleAutoTile(ws);
        }

        if (enabled && ws == ActiveWorkspace)
            RetileCurrentWorkspace();

        _osd.Publish(new OsdNotification(
            OsdKind.AutoTile,
            "\uE80A",
            enabled ? $"Workspace {ws} · Auto-Tile On" : $"Workspace {ws} · Floating",
            DurationMs: _settingsStore.Current.Osd.DurationMs));
        PublishChanged();
    }

    public void ToggleFloating(nint hwnd)
    {
        if (hwnd == 0 || !IsEligibleManagedWindow(hwnd, allowManagedCloaked: true))
            return;

        bool floating;
        lock (_sync)
            floating = _state.ToggleFloating(hwnd);

        if (IsCurrentWorkspaceAutoTiling())
            RetileCurrentWorkspace();

        _osd.Publish(new OsdNotification(
            OsdKind.AutoTile,
            "\uE737",
            floating ? "Window Floating" : "Window Tiled",
            DurationMs: _settingsStore.Current.Osd.DurationMs));
        PublishChanged();
    }

    public void ToggleFloatingForeground() => ToggleFloating(Win32Interop.GetForegroundWindow());

    public void SnapForegroundWindow(WindowSnapDirection direction)
    {
        nint fg = Win32Interop.GetForegroundWindow();
        if (!IsEligibleManagedWindow(fg, allowManagedCloaked: false))
            return;

        var mon = GetMonitorForWindow(fg);
        var wsCfg = _settingsStore.Current.Workspaces;
        var target = _snapper.ComputeSnapRect(fg, direction, mon.WorkAreaPx, wsCfg.GapOuterPx, wsCfg.GapInnerPx);
        ApplyVisibleWindowBounds(fg, target);
    }

    public void RetileCurrentWorkspace()
    {
        List<nint> tileables;
        lock (_sync)
        {
            if (!_state.IsAutoTiling(_state.ActiveWorkspace))
                return;

            tileables = _state.GetTileableWindows(
                _state.ActiveWorkspace,
                h => Win32Interop.IsWindow(h) && !Win32Interop.IsIconic(h) && !_guard.IsManagedHidden(h))
                .ToList();
        }

        if (tileables.Count == 0)
            return;

        var mon = _effects.GetPrimaryMonitor();
        var wsCfg = _settingsStore.Current.Workspaces;
        var layout = BspTilingEngine.ComputeLayout(tileables, mon.WorkAreaPx, wsCfg.GapOuterPx, wsCfg.GapInnerPx);

        foreach (var (hwnd, bounds) in layout)
            ApplyVisibleWindowBounds(hwnd, bounds);
    }

    /// <summary>
    /// Positions a window compensating for Windows 11's invisible DWM shadow border (~7px)
    /// so tiled and snapped windows align pixel-perfectly with exact gaps.
    /// </summary>
    private static void ApplyVisibleWindowBounds(nint hwnd, ScreenRect targetVisible)
    {
        if (Win32Interop.IsIconic(hwnd) || Win32Interop.IsZoomed(hwnd))
            Win32Interop.ShowWindow(hwnd, Win32Interop.SW_RESTORE);

        int insetLeft = 0, insetTop = 0, insetRight = 0, insetBottom = 0;
        if (Win32Interop.GetWindowRect(hwnd, out var winRect) &&
            Win32Interop.TryGetExtendedFrameBounds(hwnd, out var visRect))
        {
            insetLeft = Math.Max(0, visRect.Left - winRect.Left);
            insetTop = Math.Max(0, visRect.Top - winRect.Top);
            insetRight = Math.Max(0, winRect.Right - visRect.Right);
            insetBottom = Math.Max(0, winRect.Bottom - visRect.Bottom);
        }

        int x = targetVisible.Left - insetLeft;
        int y = targetVisible.Top - insetTop;
        int w = targetVisible.Width + insetLeft + insetRight;
        int h = targetVisible.Height + insetTop + insetBottom;

        Win32Interop.SetWindowPos(hwnd, 0, x, y, w, h, Win32Interop.SWP_NOZORDER | Win32Interop.SWP_NOACTIVATE);
    }

    public void ActivateWindow(nint hwnd)
    {
        if (hwnd == 0 || !Win32Interop.IsWindow(hwnd)) return;

        int? targetWs;
        bool visibleOnActive;
        lock (_sync)
        {
            targetWs = _state.GetWorkspace(hwnd);
            visibleOnActive = _state.IsVisibleOnActiveWorkspace(hwnd);
        }

        if (targetWs is int ws && !visibleOnActive)
            SwitchToWorkspace(ws);

        _guard.UncloakWindow(hwnd);
        Win32Interop.ForceSetForegroundWindow(hwnd);
        lock (_sync) _state.RecordFocus(hwnd);
        PublishChanged();
    }

    public void CloseWindow(nint hwnd)
    {
        if (hwnd == 0) return;
        Win32Interop.PostMessage(hwnd, Win32Interop.WM_CLOSE, 0, 0);
        lock (_sync) _state.UnregisterWindow(hwnd);
        _thumbnailCache.TryRemove(hwnd, out _);
        PublishChanged();
    }

    public void MinimizeWindow(nint hwnd)
    {
        if (hwnd == 0) return;
        Win32Interop.ShowWindow(hwnd, Win32Interop.SW_MINIMIZE);
        if (IsCurrentWorkspaceAutoTiling()) RetileCurrentWorkspace();
        PublishChanged();
    }

    public void RestoreAllWindows()
    {
        _guard.RestoreAll();
        _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE777", "All workspace windows restored", DurationMs: 1600));
        PublishChanged();
    }

    public void RenameWorkspace(int workspaceOneBased, string? name)
    {
        var settings = _settingsStore.Current;
        if (string.IsNullOrWhiteSpace(name))
            settings.Workspaces.CustomNames.Remove(workspaceOneBased);
        else
            settings.Workspaces.CustomNames[workspaceOneBased] = name.Trim();

        _settingsStore.Save(settings);
        PublishChanged();
    }

    public byte[]? GetCachedThumbnailPng(nint hwnd) =>
        _thumbnailCache.TryGetValue(hwnd, out var bytes) ? bytes : null;

    public int? GetWorkspaceForWindow(nint hwnd)
    {
        lock (_sync) return _state.GetWorkspace(hwnd);
    }

    public bool IsWindowOnActiveWorkspace(nint hwnd)
    {
        lock (_sync) return _state.IsVisibleOnActiveWorkspace(hwnd);
    }

    public IReadOnlyList<WorkspaceWindowInfo> GetSwitcherWindows(bool allWorkspaces, string? sameAppExecutable = null)
    {
        ReconcileWindows(initial: false);
        nint fg = Win32Interop.GetForegroundWindow();

        List<nint> ordered;
        lock (_sync)
            ordered = _state.GetMruHandles(allWorkspaces).ToList();

        var result = new List<WorkspaceWindowInfo>(ordered.Count);
        foreach (nint hwnd in ordered)
        {
            if (!Win32Interop.IsWindow(hwnd)) continue;
            var meta = _metaCache.TryGetValue(hwnd, out var cached) ? cached : RefreshMeta(hwnd);
            if (meta is null) continue;

            if (!string.IsNullOrWhiteSpace(sameAppExecutable) &&
                !string.Equals(meta.ExecutablePath, sameAppExecutable, StringComparison.OrdinalIgnoreCase))
                continue;

            int ws;
            bool sticky, floating;
            lock (_sync)
            {
                ws = _state.GetWorkspace(hwnd) ?? _state.ActiveWorkspace;
                sticky = _state.IsSticky(hwnd);
                floating = _state.IsFloating(hwnd);
            }

            result.Add(new WorkspaceWindowInfo(
                hwnd,
                meta.ProcessId,
                meta.AppName,
                Win32Interop.GetWindowTitle(hwnd),
                meta.ExecutablePath,
                ws,
                sticky,
                floating,
                Win32Interop.IsIconic(hwnd),
                _guard.IsManagedHidden(hwnd),
                hwnd == fg));
        }

        return result;
    }

    public WorkspaceSnapshot GetSnapshot()
    {
        nint fg = Win32Interop.GetForegroundWindow();
        var customNames = _settingsStore.Current.Workspaces.CustomNames;

        lock (_sync)
        {
            var workspaces = new List<WorkspaceInfo>(_state.MaxWorkspaces);
            for (int i = 1; i <= _state.MaxWorkspaces; i++)
            {
                int count = _state.GetWindowCount(i);
                string label = customNames.TryGetValue(i, out var custom) && !string.IsNullOrWhiteSpace(custom)
                    ? $"{i} {custom}"
                    : i.ToString();

                workspaces.Add(new WorkspaceInfo(
                    i,
                    label,
                    IsActive: i == _state.ActiveWorkspace,
                    IsOccupied: count > 0,
                    IsAutoTiling: _state.IsAutoTiling(i),
                    WindowCount: count));
            }

            var windows = new List<WorkspaceWindowInfo>();
            foreach (nint hwnd in _state.GetMruHandles(allWorkspaces: true))
            {
                if (!_metaCache.TryGetValue(hwnd, out var meta)) continue;
                int ws = _state.GetWorkspace(hwnd) ?? _state.ActiveWorkspace;
                windows.Add(new WorkspaceWindowInfo(
                    hwnd,
                    meta.ProcessId,
                    meta.AppName,
                    meta.Title,
                    meta.ExecutablePath,
                    ws,
                    _state.IsSticky(hwnd),
                    _state.IsFloating(hwnd),
                    Win32Interop.IsIconic(hwnd),
                    _guard.IsManagedHidden(hwnd),
                    hwnd == fg));
            }

            return new WorkspaceSnapshot(_state.ActiveWorkspace, workspaces, windows);
        }
    }

    private bool IsCurrentWorkspaceAutoTiling()
    {
        lock (_sync) return _state.IsAutoTiling(_state.ActiveWorkspace);
    }

    private void PublishWorkspaceOsd(int workspaceIndex)
    {
        if (!_settingsStore.Current.Osd.Enabled || !_settingsStore.Current.Osd.ShowWorkspaceSwitch)
            return;

        string label = _settingsStore.Current.Workspaces.CustomNames.TryGetValue(workspaceIndex, out var name) && !string.IsNullOrWhiteSpace(name)
            ? $"Workspace {workspaceIndex} · {name}"
            : $"Workspace {workspaceIndex}";

        _osd.Publish(new OsdNotification(
            OsdKind.Workspace,
            "\uE7F4",
            label,
            DurationMs: Math.Min(900, _settingsStore.Current.Osd.DurationMs)));
    }

    private void PublishChanged()
    {
        WorkspaceChanged?.Invoke(this, GetSnapshot());
    }

    private DisplayMonitorInfo GetMonitorForWindow(nint hwnd)
    {
        nint hMon = Win32Interop.MonitorFromWindow(hwnd, Win32Interop.MONITOR_DEFAULTTONEAREST);
        return _effects.GetAllMonitors().FirstOrDefault(m => m.Handle == hMon) ?? _effects.GetPrimaryMonitor();
    }

    private bool IsEligibleManagedWindow(nint hwnd, bool allowManagedCloaked)
    {
        if (hwnd == 0 || !Win32Interop.IsWindow(hwnd))
            return false;

        bool isManagedHidden = _guard.IsManagedHidden(hwnd);
        if (!isManagedHidden)
        {
            if (!Win32Interop.IsWindowVisible(hwnd))
                return false;
            if (Win32Interop.IsWindowCloaked(hwnd))
                return false;
        }
        else if (!allowManagedCloaked)
        {
            return false;
        }

        Win32Interop.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == (uint)_ownProcessId)
            return false;

        int exStyle = Win32Interop.GetWindowLong(hwnd, Win32Interop.GWL_EXSTYLE);
        if ((exStyle & Win32Interop.WS_EX_TOOLWINDOW) != 0)
            return false;

        nint owner = Win32Interop.GetWindow(hwnd, 4); // GW_OWNER
        if (owner != 0 && (exStyle & Win32Interop.WS_EX_APPWINDOW) == 0)
            return false;

        string cls = Win32Interop.GetWindowClassName(hwnd);
        if (IgnoredClasses.Contains(cls))
            return false;

        string title = Win32Interop.GetWindowTitle(hwnd);
        return !string.IsNullOrWhiteSpace(title);
    }

    private WindowMeta? RefreshMeta(nint hwnd)
    {
        Win32Interop.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == (uint)_ownProcessId)
            return null;

        string title = Win32Interop.GetWindowTitle(hwnd);
        if (string.IsNullOrWhiteSpace(title))
            return null;

        string? exePath = null;
        string procName = string.Empty;
        string appName = title;

        try
        {
            using var proc = Process.GetProcessById((int)pid);
            procName = proc.ProcessName;
            if (IgnoredProcesses.Contains(procName))
                return null;

            try { exePath = proc.MainModule?.FileName; } catch { }

            if (!string.IsNullOrWhiteSpace(exePath))
            {
                var ver = FileVersionInfo.GetVersionInfo(exePath);
                appName = !string.IsNullOrWhiteSpace(ver.FileDescription) && ver.FileDescription.Length <= 28
                    ? ver.FileDescription.Trim()
                    : !string.IsNullOrWhiteSpace(ver.ProductName) && ver.ProductName.Length <= 28
                        ? ver.ProductName.Trim()
                        : Capitalize(procName);
            }
            else if (!string.IsNullOrWhiteSpace(procName))
            {
                appName = Capitalize(procName);
            }
        }
        catch
        {
            if (_metaCache.TryGetValue(hwnd, out var prev))
                return prev with { Title = title };
        }

        var meta = new WindowMeta((int)pid, procName, appName, title, exePath);
        _metaCache[hwnd] = meta;
        return meta;
    }

    private static string Capitalize(string s) =>
        string.IsNullOrWhiteSpace(s) ? "App" : char.ToUpperInvariant(s[0]) + s[1..];

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _reconcileTimer?.Dispose();
        if (_foregroundHook != 0) Win32Interop.UnhookWinEvent(_foregroundHook);
        if (_lifecycleHook != 0) Win32Interop.UnhookWinEvent(_lifecycleHook);
        _guard.Dispose();
    }

    private sealed record WindowMeta(int ProcessId, string ProcessName, string AppName, string Title, string? ExecutablePath);
}
