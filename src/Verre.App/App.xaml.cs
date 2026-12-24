using System.Diagnostics;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using Verre.Core.Config;
using Verre.Core.Contracts;
using Verre.DesignSystem.Controls;
using Verre.Modules.AltTab;
using Verre.Modules.Capture;
using Verre.Modules.Clipboard;
using Verre.Modules.Dock;
using Verre.Modules.Scratchpad;
using Verre.Modules.Settings;
using Verre.Modules.Spotlight;

namespace Verre.App;

public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\Verre.Shell.SingleInstance";
    private const string ActivateSignalName = @"Local\Verre.Shell.OpenSettings";

    private Mutex? _singleInstanceMutex;
    private bool _ownsSingleInstanceMutex;
    private EventWaitHandle? _activateSignal;
    private RegisteredWaitHandle? _activateWaitHandle;
    private ServiceProvider? _services;
    private ITrayIconService? _trayIcon;
    private CancellationTokenSource? _cts;
    private TopBarWindow? _topBar;
    private readonly List<SecondaryTopBarWindow> _secondaryBars = new();
    private DockWindow? _dock;
    private AltTabSwitcherWindow? _altTab;
    private SpotlightWindow? _spotlight;
    private ClipboardHistoryWindow? _clipboardWindow;
    private ScratchpadWindow? _scratchpad;
    private CaptureSuiteCoordinator? _captureSuite;
    private SettingsWindow? _settingsWindow;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Enforce strict single-instance execution so multiple Verre bars/AppBars never stack.
        bool createdNew;
        try
        {
            _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out createdNew);
        }
        catch (AbandonedMutexException ex)
        {
            _singleInstanceMutex = ex.Mutex;
            createdNew = true;
        }

        if (!createdNew)
        {
            _singleInstanceMutex?.Dispose();
            _singleInstanceMutex = null;

            try
            {
                string cmd = e.Args.FirstOrDefault(a => a.StartsWith("--", StringComparison.Ordinal))?.ToLowerInvariant() ?? "--settings";
                System.IO.File.WriteAllText(GetSignalCommandPath(), cmd);
                using var signal = EventWaitHandle.OpenExisting(ActivateSignalName);
                signal.Set();
            }
            catch { }

            Shutdown();
            return;
        }

        _ownsSingleInstanceMutex = true;
        _activateSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateSignalName);
        _activateWaitHandle = ThreadPool.RegisterWaitForSingleObject(
            _activateSignal,
            (_, _) => HandleActivateSignal(),
            state: null,
            millisecondsTimeOutInterval: -1,
            executeOnlyOnce: false);

        _cts = new CancellationTokenSource();

        // Guarantee native taskbar & workspace window restoration on any unhandled UI exception or OS logoff/shutdown
        DispatcherUnhandledException += (_, args) =>
        {
            _services?.GetService<IWorkspaceService>()?.RestoreAllWindows();
            _services?.GetService<ITaskbarGuard>()?.RestoreNativeTaskbar();
            _services?.GetService<ICaffeineService>()?.Disable();
            _services?.GetService<IShellLogger>()?.Error(nameof(App), "Unhandled UI exception", args.Exception);
        };

        SessionEnding += (_, _) =>
        {
            _services?.GetService<IWorkspaceService>()?.RestoreAllWindows();
            if (_services?.GetService<ISettingsStore>()?.Current.Dock.RestoreTaskbarOnExitOrKill != false)
                _services?.GetService<ITaskbarGuard>()?.RestoreNativeTaskbar();
            _services?.GetService<ICaffeineService>()?.Disable();
        };

        _services = ServiceRegistration.Build(OpenSettingsWindow, RequestQuit);

        var windowEffects = _services.GetRequiredService<IWindowEffectsService>();
        WindowEffectsBridge.Register(windowEffects);

        var settingsStore = _services.GetRequiredService<ISettingsStore>();
        var wallpaperSampler = _services.GetRequiredService<IWallpaperSampler>();
        var taskbarGuard = _services.GetRequiredService<ITaskbarGuard>();
        var workspaceService = _services.GetRequiredService<IWorkspaceService>();
        var globalInput = _services.GetRequiredService<IGlobalInputService>();
        var clipboardService = _services.GetRequiredService<IClipboardHistoryService>();
        var fullscreenDetector = _services.GetRequiredService<IFullscreenDetector>();
        var logger = _services.GetRequiredService<IShellLogger>();

        // 1. Sample wallpaper and hydrate adaptive Tahoe Liquid Rim tokens
        ApplyAdaptiveTheme(wallpaperSampler, settingsStore.Current);
        settingsStore.SettingsChanged += (_, updated) =>
            Dispatcher.BeginInvoke(() =>
            {
                ApplyAdaptiveTheme(wallpaperSampler, updated);
                SyncTaskbarReplacement(taskbarGuard, updated);
                ReconcileSecondaryTopBars(windowEffects, settingsStore, workspaceService);
            });

        SystemEvents.UserPreferenceChanged += (_, args) =>
        {
            if (args.Category is UserPreferenceCategory.Desktop or UserPreferenceCategory.Color or UserPreferenceCategory.General)
                Dispatcher.BeginInvoke(() => ApplyAdaptiveTheme(wallpaperSampler, settingsStore.Current));
        };

        SystemEvents.DisplaySettingsChanged += (_, _) =>
        {
            _topBar?.ReapplyLayout();
            _dock?.Dispatcher.BeginInvoke(() => _dock.RepositionCentered());
            Dispatcher.BeginInvoke(() => ReconcileSecondaryTopBars(windowEffects, settingsStore, workspaceService));
        };

        SystemEvents.SessionSwitch += (_, args) =>
        {
            if (args.Reason == SessionSwitchReason.SessionUnlock)
                _topBar?.ReapplyLayout();
        };

        // 2. Start Cloak Workspaces (with crash recovery), Clipboard Monitor & WinForms-free Win32 Tray
        workspaceService.Start();
        clipboardService.Start();
        SetupNativeTrayIcon(settingsStore, taskbarGuard, workspaceService, clipboardService);

        // 3. Launch primary + secondary Top Bars, Floating Dock, and pre-warmed overlays
        _topBar = _services.GetRequiredService<TopBarWindow>();
        _topBar.Show();
        await _topBar.MountAndStartWidgetsAsync(_cts.Token);
        ReconcileSecondaryTopBars(windowEffects, settingsStore, workspaceService);

        _dock = _services.GetRequiredService<DockWindow>();
        await _dock.StartAsync(_cts.Token);

        _altTab = _services.GetRequiredService<AltTabSwitcherWindow>();
        _altTab.Prewarm();

        _spotlight = _services.GetRequiredService<SpotlightWindow>();
        _spotlight.Prewarm();

        _clipboardWindow = _services.GetRequiredService<ClipboardHistoryWindow>();
        _clipboardWindow.Prewarm();

        _scratchpad = _services.GetRequiredService<ScratchpadWindow>();
        _scratchpad.Prewarm();

        _captureSuite = _services.GetRequiredService<CaptureSuiteCoordinator>();

        // 4. Safely replace Windows taskbar if enabled in settings
        SyncTaskbarReplacement(taskbarGuard, settingsStore.Current);

        // 5. Fullscreen game/video detector, OSD wiring & Global Input Hotkey Engine
        fullscreenDetector.FullscreenStateChanged += (_, isFullscreen) =>
        {
            _topBar?.SetFullscreenHidden(isFullscreen);
            _dock?.SetFullscreenHidden(isFullscreen);
        };
        fullscreenDetector.Start();

        var osdBus = _services.GetRequiredService<IOsdBus>();
        globalInput.CapsLockChanged += (_, isOn) =>
        {
            if (settingsStore.Current.Osd.Enabled && settingsStore.Current.Osd.ShowCapsLock)
                osdBus.Publish(new OsdNotification(OsdKind.CapsLock, "\uE752", isOn ? "Caps Lock On" : "Caps Lock Off", DurationMs: 900));
        };

        var audioService = _services.GetRequiredService<IAudioMixerService>();
        int lastVolPct = (int)Math.Round(audioService.MasterVolume * 100);
        bool lastMuted = audioService.IsMasterMuted;
        audioService.AudioStateChanged += (_, _) =>
        {
            int pct = (int)Math.Round(audioService.MasterVolume * 100);
            bool muted = audioService.IsMasterMuted;
            if (pct == lastVolPct && muted == lastMuted) return;
            lastVolPct = pct;
            lastMuted = muted;
            if (!settingsStore.Current.Osd.Enabled || !settingsStore.Current.Osd.ShowVolume) return;
            string glyph = muted || pct == 0 ? "\uE74F" : pct < 34 ? "\uE993" : pct < 67 ? "\uE994" : "\uE767";
            osdBus.Publish(new OsdNotification(
                OsdKind.Volume,
                glyph,
                muted ? "Muted" : $"{pct}%",
                Progress01: muted ? 0.0 : pct / 100.0,
                DurationMs: settingsStore.Current.Osd.DurationMs));
        };

        WireGlobalHotkeys(globalInput, workspaceService, taskbarGuard, clipboardService);
        globalInput.Start();

        if (e.Args.Any(a => string.Equals(a, "--settings", StringComparison.OrdinalIgnoreCase)))
            OpenSettingsWindow();

        logger.Info(nameof(App), "Verre Super Utility v2.0 started cleanly (zero WinForms).");
    }

    private void ReconcileSecondaryTopBars(
        IWindowEffectsService effects,
        ISettingsStore settingsStore,
        IWorkspaceService workspaces)
    {
        foreach (var bar in _secondaryBars)
            bar.Close();
        _secondaryBars.Clear();

        if (!settingsStore.Current.Startup.MultiMonitorTopBar)
            return;

        foreach (var mon in effects.GetAllMonitors())
        {
            if (mon.IsPrimary) continue;
            var sec = new SecondaryTopBarWindow(mon, settingsStore, workspaces);
            sec.Show();
            _secondaryBars.Add(sec);
        }
    }

    private void WireGlobalHotkeys(
        IGlobalInputService input,
        IWorkspaceService workspaces,
        ITaskbarGuard taskbarGuard,
        IClipboardHistoryService clipboardService)
    {
        input.HotkeyTriggered += (_, actionId) =>
        {
            if (actionId.StartsWith("workspace.switch.", StringComparison.Ordinal) &&
                int.TryParse(actionId.AsSpan("workspace.switch.".Length), out int swIdx))
            {
                workspaces.SwitchToWorkspace(swIdx);
                return;
            }

            if (actionId.StartsWith("workspace.move.", StringComparison.Ordinal) &&
                int.TryParse(actionId.AsSpan("workspace.move.".Length), out int mvIdx))
            {
                workspaces.MoveForegroundToWorkspace(mvIdx);
                return;
            }

            switch (actionId)
            {
                case "spotlight":
                    _clipboardWindow?.HideIfOpen();
                    _scratchpad?.HideIfOpen();
                    clipboardService.RememberForegroundBeforePopup();
                    _spotlight?.Toggle();
                    break;
                case "clipboard":
                    _spotlight?.HideIfOpen();
                    _scratchpad?.HideIfOpen();
                    clipboardService.RememberForegroundBeforePopup();
                    _clipboardWindow?.Toggle();
                    break;
                case "scratchpad":
                    _spotlight?.HideIfOpen();
                    _clipboardWindow?.HideIfOpen();
                    _scratchpad?.Toggle();
                    break;
                case "ocr":
                    _captureSuite?.StartOcrCapture();
                    break;
                case "colorPicker":
                    _captureSuite?.StartColorPicker();
                    break;
                case "regionCapture":
                    _captureSuite?.StartRegionCapture();
                    break;
                case "workspace.prev":
                    workspaces.SwitchRelative(-1);
                    break;
                case "workspace.next":
                    workspaces.SwitchRelative(1);
                    break;
                case "snap.left":
                    workspaces.SnapForegroundWindow(WindowSnapDirection.Left);
                    break;
                case "snap.right":
                    workspaces.SnapForegroundWindow(WindowSnapDirection.Right);
                    break;
                case "snap.up":
                    workspaces.SnapForegroundWindow(WindowSnapDirection.Up);
                    break;
                case "snap.down":
                    workspaces.SnapForegroundWindow(WindowSnapDirection.Down);
                    break;
                case "toggleAutoTile":
                    workspaces.ToggleAutoTiling();
                    break;
                case "toggleFloat":
                    workspaces.ToggleFloatingForeground();
                    break;
                case "toggleSticky":
                    workspaces.ToggleStickyForeground();
                    break;
                case "emergency.taskbar":
                    taskbarGuard.ToggleNativeTaskbar();
                    break;
                case "emergency.workspaces":
                    workspaces.RestoreAllWindows();
                    break;
            }
        };
    }

    private void ApplyAdaptiveTheme(IWallpaperSampler sampler, ShellSettings settings)
    {
        var sample = sampler.SamplePrimaryMonitor();
        AdaptiveThemeManager.Apply(Resources, sample, settings.Theme);
    }

    private static void SyncTaskbarReplacement(ITaskbarGuard guard, ShellSettings settings)
    {
        if (settings.Dock.Enabled && settings.Dock.ReplaceWindowsTaskbar)
        {
            if (!guard.IsNativeTaskbarHidden)
                guard.HideNativeTaskbar();
        }
        else if (guard.IsNativeTaskbarHidden)
        {
            guard.RestoreNativeTaskbar();
        }
    }

    private void SetupNativeTrayIcon(
        ISettingsStore settingsStore,
        ITaskbarGuard taskbarGuard,
        IWorkspaceService workspaceService,
        IClipboardHistoryService clipboardService)
    {
        _trayIcon = _services!.GetRequiredService<ITrayIconService>();
        _trayIcon.Initialize(
            "Verre v2.0 — Double-click for Settings, right-click for menu",
            OpenSettingsWindow,
            () =>
            [
                new TrayMenuEntry("Open Spotlight  (Alt+Space)", () => { clipboardService.RememberForegroundBeforePopup(); _spotlight?.Toggle(); }),
                new TrayMenuEntry("Clipboard History  (Alt+V)", () => { clipboardService.RememberForegroundBeforePopup(); _clipboardWindow?.Toggle(); }),
                new TrayMenuEntry("Scratchpad  (Alt+N)", () => _scratchpad?.Toggle()),
                new TrayMenuEntry(string.Empty, null, IsSeparator: true),
                new TrayMenuEntry("Open Settings…", OpenSettingsWindow),
                new TrayMenuEntry("Edit settings.json", () =>
                {
                    try { Process.Start(new ProcessStartInfo(settingsStore.SettingsFilePath) { UseShellExecute = true }); } catch { }
                }),
                new TrayMenuEntry("Reload settings.json", () => settingsStore.Reload()),
                new TrayMenuEntry(string.Empty, null, IsSeparator: true),
                new TrayMenuEntry("Restore All Workspace Windows  (Ctrl+Alt+Shift+W)", () => workspaceService.RestoreAllWindows()),
                new TrayMenuEntry("Toggle Native Taskbar  (Ctrl+Alt+Shift+T)", () => taskbarGuard.ToggleNativeTaskbar()),
                new TrayMenuEntry("Restore Native Taskbar Now", () => taskbarGuard.RestoreNativeTaskbar()),
                new TrayMenuEntry(string.Empty, null, IsSeparator: true),
                new TrayMenuEntry("Quit Verre (Restores Taskbar & Windows)", RequestQuit)
            ]);
    }

    private static string GetSignalCommandPath() =>
        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "verre-ipc-cmd.txt");

    private void HandleActivateSignal()
    {
        string cmd = "--settings";
        try
        {
            string p = GetSignalCommandPath();
            if (System.IO.File.Exists(p))
            {
                cmd = System.IO.File.ReadAllText(p).Trim().ToLowerInvariant();
                System.IO.File.Delete(p);
            }
        }
        catch { }

        switch (cmd)
        {
            case "--spotlight":
                _clipboardWindow?.HideIfOpen();
                _scratchpad?.HideIfOpen();
                _services?.GetService<IClipboardHistoryService>()?.RememberForegroundBeforePopup();
                _spotlight?.Toggle();
                break;
            case "--clipboard":
                _spotlight?.HideIfOpen();
                _scratchpad?.HideIfOpen();
                _services?.GetService<IClipboardHistoryService>()?.RememberForegroundBeforePopup();
                _clipboardWindow?.Toggle();
                break;
            case "--scratchpad":
                _spotlight?.HideIfOpen();
                _clipboardWindow?.HideIfOpen();
                _scratchpad?.Toggle();
                break;
            case "--close-settings":
                Dispatcher.BeginInvoke(() => _settingsWindow?.Close());
                break;
            default:
                OpenSettingsWindow();
                break;
        }
    }

    private void OpenSettingsWindow()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_services is null) return;
            if (_settingsWindow is { IsLoaded: true })
            {
                if (_settingsWindow.WindowState == WindowState.Minimized)
                    _settingsWindow.WindowState = WindowState.Normal;
                _settingsWindow.Activate();
                return;
            }

            _settingsWindow = _services.GetRequiredService<SettingsWindow>();
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
            _settingsWindow.Show();
            _settingsWindow.Topmost = true;
            _settingsWindow.Activate();
            _settingsWindow.Topmost = false;
        });
    }

    private void RequestQuit() => Dispatcher.BeginInvoke(() => Shutdown());

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            if (!_ownsSingleInstanceMutex)
                return;

            _cts?.Cancel();
            _services?.GetService<IWorkspaceService>()?.RestoreAllWindows();
            _services?.GetService<ICaffeineService>()?.Disable();
            _captureSuite?.Dispose();
            _scratchpad?.Dispose();
            _clipboardWindow?.Dispose();
            _spotlight?.Dispose();
            _altTab?.Dispose();
            foreach (var bar in _secondaryBars) bar.Close();
            _secondaryBars.Clear();
            // Unregister top AppBar BEFORE restoring the native taskbar & work area so WorkArea.Top resets cleanly to 0
            _topBar?.Close();
            _dock?.Dispose();
            if (_services?.GetService<ISettingsStore>()?.Current.Dock.RestoreTaskbarOnExitOrKill != false)
                _services?.GetService<ITaskbarGuard>()?.RestoreNativeTaskbar();
            _trayIcon?.Dispose();
            _services?.Dispose();
        }
        finally
        {
            _activateWaitHandle?.Unregister(null);
            _activateWaitHandle = null;
            _activateSignal?.Dispose();
            _activateSignal = null;

            if (_ownsSingleInstanceMutex)
            {
                try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
                _ownsSingleInstanceMutex = false;
            }
            _singleInstanceMutex?.Dispose();
            _singleInstanceMutex = null;

            base.OnExit(e);
        }
    }
}
