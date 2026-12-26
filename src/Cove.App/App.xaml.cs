using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.DesignSystem.Controls;
using Cove.Modules.AltTab;
using Cove.Modules.Capture;
using Cove.Modules.Clipboard;
using Cove.Modules.Dock;
using Cove.Modules.Scratchpad;
using Cove.Modules.Settings;
using Cove.Modules.Spotlight;

namespace Cove.App;

public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\Cove.Shell.SingleInstance";
    private const string SingleInstancePipeName = "Cove.Shell.IpcPipe.v2";

    private Mutex? _singleInstanceMutex;
    private bool _ownsSingleInstanceMutex;
    private bool _isRestarting;
    private bool _isTryMode;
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

    // Cached wallpaper sample & last-applied signatures so unrelated slider drags never broadcast theme or monitor storms
    private ThemeSample? _cachedWallpaperSample;
    private (ThemeModePreference Mode, AccentPreset Accent, double GlassOpacity, double SpecularRimIntensity)? _lastAppliedTheme;
    private (bool MultiMonitor, TopBarVisualStyle Style, int HeightPx, int TopMarginPx, int HorizontalPaddingPx, int IslandCornerRadiusPx, string ClockFormat)? _lastSecondaryBarSig;

    // Named handlers so static SystemEvents & service events are cleanly unsubscribed in OnExit
    private UserPreferenceChangedEventHandler? _userPrefChangedHandler;
    private EventHandler? _displaySettingsChangedHandler;
    private SessionSwitchEventHandler? _sessionSwitchHandler;
    private PowerModeChangedEventHandler? _powerModeChangedHandler;
    private EventHandler<ShellSettings>? _settingsChangedHandler;
    private EventHandler<bool>? _fullscreenChangedHandler;
    private EventHandler<bool>? _capsLockChangedHandler;
    private EventHandler? _audioStateChangedHandler;
    private EventHandler<string>? _hotkeyTriggeredHandler;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // If spawned by "Restart Cove", wait for the previous instance to exit and release the mutex.
        for (int i = 0; i < e.Args.Length - 1; i++)
        {
            if (string.Equals(e.Args[i], "--wait-pid", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(e.Args[i + 1], out int priorPid) &&
                priorPid > 0 && priorPid != Environment.ProcessId)
            {
                try
                {
                    using var prior = Process.GetProcessById(priorPid);
                    prior.WaitForExit(10_000);
                }
                catch
                {
                    // Previous process already exited or is inaccessible.
                }
                break;
            }
        }

        // Enforce strict single-instance execution so multiple Cove bars/AppBars never stack.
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

            string cmd = e.Args.FirstOrDefault(a =>
                a.StartsWith("--", StringComparison.Ordinal) &&
                !string.Equals(a, "--wait-pid", StringComparison.OrdinalIgnoreCase))?.ToLowerInvariant() ?? "--settings";
            SendIpcCommandToRunningInstance(cmd);

            Shutdown();
            return;
        }

        _ownsSingleInstanceMutex = true;
        _cts = new CancellationTokenSource();
        _ = RunIpcServerLoopAsync(_cts.Token);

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

        try
        {
            await InitializeShellAsync(e);
        }
        catch (Exception ex)
        {
            _services?.GetService<IWorkspaceService>()?.RestoreAllWindows();
            _services?.GetService<ITaskbarGuard>()?.RestoreNativeTaskbar();
            _services?.GetService<ICaffeineService>()?.Disable();
            _services?.GetService<IShellLogger>()?.Error(nameof(App), "Fatal error during Cove startup", ex);
            Shutdown(1);
        }
    }

    private async Task InitializeShellAsync(StartupEventArgs e)
    {
        _isTryMode = e.Args.Any(a => string.Equals(a, "--try", StringComparison.OrdinalIgnoreCase));
        var shellActions = new AppShellActions(this);
        _services = ServiceRegistration.Build(shellActions, isTryMode: _isTryMode);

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

        // 1. Hydrate instant default theme tokens immediately so Top Bar renders with zero wallpaper disk I/O
        ApplyAdaptiveThemeWithSample(DefaultStartupSample, settingsStore.Current);

        _settingsChangedHandler = (_, updated) =>
            Dispatcher.BeginInvoke(() =>
            {
                ApplyAdaptiveTheme(wallpaperSampler, updated, resampleWallpaper: false);
                if (!_isTryMode)
                    SyncTaskbarReplacement(taskbarGuard, updated);
                ReconcileSecondaryTopBars(windowEffects, settingsStore, workspaceService, force: false);
            });
        settingsStore.SettingsChanged += _settingsChangedHandler;

        _userPrefChangedHandler = (_, args) =>
        {
            if (args.Category is UserPreferenceCategory.Desktop or UserPreferenceCategory.Color or UserPreferenceCategory.General)
                RefreshWallpaperThemeAsync(wallpaperSampler, settingsStore);
        };
        SystemEvents.UserPreferenceChanged += _userPrefChangedHandler;

        _displaySettingsChangedHandler = (_, _) =>
        {
            _topBar?.NotifySystemWakeOrDisplayChange("DisplaySettingsChanged");
            _dock?.Dispatcher.BeginInvoke(() => _dock.RepositionCentered());
            Dispatcher.BeginInvoke(() => ReconcileSecondaryTopBars(windowEffects, settingsStore, workspaceService, force: true));
        };
        SystemEvents.DisplaySettingsChanged += _displaySettingsChangedHandler;

        _sessionSwitchHandler = (_, args) =>
        {
            if (args.Reason == SessionSwitchReason.SessionUnlock)
            {
                Dispatcher.BeginInvoke(() =>
                {
                    _topBar?.NotifySystemWakeOrDisplayChange("SessionUnlock");
                    _dock?.RepositionCentered();
                });
            }
        };
        SystemEvents.SessionSwitch += _sessionSwitchHandler;

        _powerModeChangedHandler = (_, args) =>
        {
            if (args.Mode == PowerModes.Resume)
            {
                Dispatcher.BeginInvoke(() =>
                {
                    _topBar?.NotifySystemWakeOrDisplayChange("PowerModeResume");
                    _dock?.RepositionCentered();
                    ReconcileSecondaryTopBars(windowEffects, settingsStore, workspaceService, force: true);
                });
            }
        };
        SystemEvents.PowerModeChanged += _powerModeChangedHandler;

        // 2. Start Cloak Workspaces (with crash recovery), Clipboard Monitor & WinForms-free Win32 Tray
        workspaceService.Start();
        clipboardService.Start();
        SetupNativeTrayIcon(settingsStore, taskbarGuard, workspaceService, clipboardService);

        // 3. Launch primary + secondary Top Bars and Floating Dock immediately
        _topBar = _services.GetRequiredService<TopBarWindow>();
        _topBar.IsTryMode = _isTryMode;
        _topBar.Show();

        // Kick off wallpaper sampling asynchronously after Top Bar is visible
        RefreshWallpaperThemeAsync(wallpaperSampler, settingsStore);

        await _topBar.MountAndStartWidgetsAsync(_cts!.Token);
        ReconcileSecondaryTopBars(windowEffects, settingsStore, workspaceService, force: true);

        _dock = _services.GetRequiredService<DockWindow>();
        _dock.SetLauncherAction(() =>
        {
            _clipboardWindow?.HideIfOpen();
            _scratchpad?.HideIfOpen();
            clipboardService.RememberForegroundBeforePopup();
            _spotlight?.Toggle();
        });
        await _dock.StartAsync(_cts.Token);

        _altTab = _services.GetRequiredService<AltTabSwitcherWindow>();
        _spotlight = _services.GetRequiredService<SpotlightWindow>();
        _clipboardWindow = _services.GetRequiredService<ClipboardHistoryWindow>();
        _scratchpad = _services.GetRequiredService<ScratchpadWindow>();
        _captureSuite = _services.GetRequiredService<CaptureSuiteCoordinator>();

        // 4. Safely replace Windows taskbar if enabled in settings (never in --try mode!)
        if (!_isTryMode)
            SyncTaskbarReplacement(taskbarGuard, settingsStore.Current);

        // 5. Fullscreen game/video detector, OSD wiring & Global Input Hotkey Engine
        _fullscreenChangedHandler = (_, isFullscreen) =>
        {
            _topBar?.SetFullscreenHidden(isFullscreen);
            _dock?.SetFullscreenHidden(isFullscreen);
        };
        fullscreenDetector.FullscreenStateChanged += _fullscreenChangedHandler;
        fullscreenDetector.Start();

        var osdBus = _services.GetRequiredService<IOsdBus>();
        _capsLockChangedHandler = (_, isOn) =>
        {
            if (settingsStore.Current.Osd.Enabled && settingsStore.Current.Osd.ShowCapsLock)
                osdBus.Publish(new OsdNotification(OsdKind.CapsLock, "\uE752", isOn ? "Caps Lock On" : "Caps Lock Off", DurationMs: 900));
        };
        globalInput.CapsLockChanged += _capsLockChangedHandler;

        var audioService = _services.GetRequiredService<IAudioMixerService>();
        int lastVolPct = (int)Math.Round(audioService.MasterVolume * 100);
        bool lastMuted = audioService.IsMasterMuted;
        _audioStateChangedHandler = (_, _) =>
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
        audioService.AudioStateChanged += _audioStateChangedHandler;

        WireGlobalHotkeys(globalInput, workspaceService, taskbarGuard, clipboardService);
        globalInput.EscapeInterceptor = () =>
        {
            bool handled = false;
            if (_spotlight is { IsSpotlightOpen: true })
            {
                _spotlight.HandleEscapeAsync();
                handled = true;
            }
            if (_clipboardWindow is { IsPopupOpen: true })
            {
                _clipboardWindow.HandleEscapeAsync();
                handled = true;
            }
            if (_scratchpad is { ShouldInterceptGlobalEscape: true })
            {
                _scratchpad.HandleEscapeAsync();
                handled = true;
            }
            return handled;
        };

        // In --try mode, leave all global hotkeys and the native Windows taskbar untouched!
        if (!_isTryMode)
            globalInput.Start();

        _services.GetRequiredService<IAppUpdateService>().StartBackgroundChecks();

        // Defer non-critical overlay HWND prewarming until the UI thread goes idle after hotkeys are active
        _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, () =>
        {
            if (_cts?.IsCancellationRequested == true) return;
            _altTab?.Prewarm();
            _spotlight?.Prewarm();
            _clipboardWindow?.Prewarm();
            _scratchpad?.Prewarm();
        });

        if (e.Args.Any(a => string.Equals(a, "--settings", StringComparison.OrdinalIgnoreCase)))
            OpenSettingsWindow();

        logger.Info(nameof(App), "Cove Super Utility v2.0 started cleanly (zero WinForms).");
    }

    private void ReconcileSecondaryTopBars(
        IWindowEffectsService effects,
        ISettingsStore settingsStore,
        IWorkspaceService workspaces,
        bool force = true)
    {
        var cur = settingsStore.Current;
        var sig = (
            cur.Startup.MultiMonitorTopBar,
            cur.TopBar.Style,
            cur.TopBar.HeightPx,
            cur.TopBar.TopMarginPx,
            cur.TopBar.HorizontalPaddingPx,
            cur.TopBar.IslandCornerRadiusPx,
            cur.TopBar.ClockFormat ?? string.Empty);

        if (!force && _lastSecondaryBarSig == sig)
            return;
        _lastSecondaryBarSig = sig;

        if (!cur.Startup.MultiMonitorTopBar)
        {
            foreach (var bar in _secondaryBars)
                bar.Close();
            _secondaryBars.Clear();
            return;
        }

        // Defensive dictionary build: transient duplicate device keys during hot-plug/KVM never throw ArgumentException
        var desired = new Dictionary<string, DisplayMonitorInfo>(StringComparer.Ordinal);
        foreach (var mon in effects.GetAllMonitors())
        {
            if (mon.IsPrimary) continue;
            string key = SecondaryTopBarWindow.BuildMonitorKey(mon);
            desired.TryAdd(key, mon);
        }

        // Close bars for monitors that were disconnected or changed geometry/DPI
        for (int i = _secondaryBars.Count - 1; i >= 0; i--)
        {
            if (!desired.ContainsKey(_secondaryBars[i].MonitorKey))
            {
                _secondaryBars[i].Close();
                _secondaryBars.RemoveAt(i);
            }
        }

        // Update existing bars in place (zero flicker on slider drag!)
        var existingKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var bar in _secondaryBars)
        {
            existingKeys.Add(bar.MonitorKey);
            bar.ApplySettings();
        }

        // Spawn bars only for newly discovered secondary monitors
        foreach (var kv in desired)
        {
            if (existingKeys.Contains(kv.Key)) continue;
            var sec = new SecondaryTopBarWindow(kv.Value, settingsStore, workspaces);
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
        _hotkeyTriggeredHandler = (_, actionId) =>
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
        input.HotkeyTriggered += _hotkeyTriggeredHandler;
    }

    private static readonly ThemeSample DefaultStartupSample = new(
        TopAverage: new RgbColor(18, 20, 26),
        BottomAverage: new RgbColor(18, 20, 26),
        AccentColor: new RgbColor(91, 164, 255),
        IsTopLight: false,
        IsBottomLight: false);

    private void RefreshWallpaperThemeAsync(IWallpaperSampler sampler, ISettingsStore settingsStore)
    {
        var ct = _cts?.Token ?? CancellationToken.None;
        _ = Task.Run(() =>
        {
            if (ct.IsCancellationRequested) return;
            ThemeSample sample;
            try { sample = sampler.SamplePrimaryMonitor(); }
            catch { return; }

            if (ct.IsCancellationRequested || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
                return;

            _ = Dispatcher.BeginInvoke(() =>
            {
                if (ct.IsCancellationRequested) return;
                bool sampleChanged = _cachedWallpaperSample != sample;
                _cachedWallpaperSample = sample;
                var cur = settingsStore.Current;
                var themeKey = (cur.Theme.Mode, cur.Theme.Accent, cur.Theme.GlassOpacity, cur.Theme.SpecularRimIntensity);
                if (!sampleChanged && _lastAppliedTheme == themeKey)
                    return;

                _lastAppliedTheme = themeKey;
                AdaptiveThemeManager.Apply(Resources, sample, cur.Theme);
            });
        }, ct);
    }

    private void ApplyAdaptiveThemeWithSample(ThemeSample sample, ShellSettings settings)
    {
        _cachedWallpaperSample = sample;
        _lastAppliedTheme = (settings.Theme.Mode, settings.Theme.Accent, settings.Theme.GlassOpacity, settings.Theme.SpecularRimIntensity);
        AdaptiveThemeManager.Apply(Resources, sample, settings.Theme);
    }

    private void ApplyAdaptiveTheme(IWallpaperSampler sampler, ShellSettings settings, bool resampleWallpaper)
    {
        var themeKey = (settings.Theme.Mode, settings.Theme.Accent, settings.Theme.GlassOpacity, settings.Theme.SpecularRimIntensity);
        if (!resampleWallpaper && _cachedWallpaperSample is not null && _lastAppliedTheme == themeKey)
            return;

        if (resampleWallpaper || _cachedWallpaperSample is null)
            _cachedWallpaperSample = sampler.SamplePrimaryMonitor();

        _lastAppliedTheme = themeKey;
        AdaptiveThemeManager.Apply(Resources, _cachedWallpaperSample, settings.Theme);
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
        string trayTip = _isTryMode
            ? "Cove (Try Mode — beside native taskbar, no keys taken)"
            : "Cove v2.3 — Double-click for Settings, right-click for menu";
        _trayIcon.Initialize(
            trayTip,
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
                    try { using var _ = Process.Start(new ProcessStartInfo(settingsStore.SettingsFilePath) { UseShellExecute = true }); } catch { }
                }),
                new TrayMenuEntry("Reload settings.json", () => settingsStore.Reload()),
                new TrayMenuEntry(string.Empty, null, IsSeparator: true),
                new TrayMenuEntry("Restore All Workspace Windows  (Ctrl+Alt+Shift+W)", () => workspaceService.RestoreAllWindows()),
                new TrayMenuEntry("Toggle Native Taskbar  (Ctrl+Alt+Shift+T)", () => taskbarGuard.ToggleNativeTaskbar()),
                new TrayMenuEntry("Restore Native Taskbar Now", () => taskbarGuard.RestoreNativeTaskbar()),
                new TrayMenuEntry(string.Empty, null, IsSeparator: true),
                new TrayMenuEntry("Restart Cove", RequestRestart),
                new TrayMenuEntry("Quit Cove (Restores Taskbar & Windows)", RequestQuit)
            ]);
    }

    private static void SendIpcCommandToRunningInstance(string cmd)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", SingleInstancePipeName, PipeDirection.Out);
            client.Connect(timeout: 1000);
            byte[] payload = Encoding.UTF8.GetBytes(cmd);
            client.Write(payload, 0, payload.Length);
            client.Flush();
        }
        catch
        {
            // Running instance may be exiting or busy; ignore cleanly.
        }
    }

    private async Task RunIpcServerLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    SingleInstancePipeName,
                    PipeDirection.In,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
                string cmd = (await reader.ReadToEndAsync(ct).ConfigureAwait(false)).Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(cmd))
                    cmd = "--settings";

                HandleActivateCommand(cmd);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Transient pipe error — briefly yield and re-listen
                try { await Task.Delay(150, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private void HandleActivateCommand(string cmd)
    {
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

    private void RequestRestart() => Dispatcher.BeginInvoke(() =>
    {
        if (_isRestarting) return;
        _isRestarting = true;

        try
        {
            string? exePath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
            {
                var psi = new ProcessStartInfo(exePath, $"--wait-pid {Environment.ProcessId}")
                {
                    UseShellExecute = true,
                    WorkingDirectory = AppContext.BaseDirectory
                };
                using var _ = Process.Start(psi);
            }
        }
        catch (Exception ex)
        {
            _services?.GetService<IShellLogger>()?.Error(nameof(App), "Failed to launch restarted Cove instance", ex);
            _isRestarting = false;
            return;
        }

        Shutdown();
    });

    private void RequestQuit() => Dispatcher.BeginInvoke(() => Shutdown());

    private sealed class AppShellActions(App app) : IShellActions
    {
        public void OpenSpotlight() => app.Dispatcher.BeginInvoke(() =>
        {
            app._clipboardWindow?.HideIfOpen();
            app._scratchpad?.HideIfOpen();
            app._services?.GetService<IClipboardHistoryService>()?.RememberForegroundBeforePopup();
            app._spotlight?.Toggle();
        });

        public void OpenClipboard() => app.Dispatcher.BeginInvoke(() =>
        {
            app._spotlight?.HideIfOpen();
            app._scratchpad?.HideIfOpen();
            app._services?.GetService<IClipboardHistoryService>()?.RememberForegroundBeforePopup();
            app._clipboardWindow?.Toggle();
        });

        public void OpenScratchpad() => app.Dispatcher.BeginInvoke(() =>
        {
            app._spotlight?.HideIfOpen();
            app._clipboardWindow?.HideIfOpen();
            app._scratchpad?.Toggle();
        });

        public void StartOcrCapture() => app.Dispatcher.BeginInvoke(() => app._captureSuite?.StartOcrCapture());
        public void StartColorPicker() => app.Dispatcher.BeginInvoke(() => app._captureSuite?.StartColorPicker());
        public void StartRegionCapture() => app.Dispatcher.BeginInvoke(() => app._captureSuite?.StartRegionCapture());
        public void OpenSettings() => app.OpenSettingsWindow();
        public void RequestRestart() => app.RequestRestart();
        public void RequestQuit() => app.RequestQuit();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            if (!_ownsSingleInstanceMutex)
                return;

            _cts?.Cancel();

            // Unsubscribe static SystemEvents & service handlers cleanly
            if (_userPrefChangedHandler is not null) SystemEvents.UserPreferenceChanged -= _userPrefChangedHandler;
            if (_displaySettingsChangedHandler is not null) SystemEvents.DisplaySettingsChanged -= _displaySettingsChangedHandler;
            if (_sessionSwitchHandler is not null) SystemEvents.SessionSwitch -= _sessionSwitchHandler;
            if (_powerModeChangedHandler is not null) SystemEvents.PowerModeChanged -= _powerModeChangedHandler;
            if (_settingsChangedHandler is not null && _services?.GetService<ISettingsStore>() is { } ss)
                ss.SettingsChanged -= _settingsChangedHandler;
            if (_fullscreenChangedHandler is not null && _services?.GetService<IFullscreenDetector>() is { } fd)
                fd.FullscreenStateChanged -= _fullscreenChangedHandler;
            if (_capsLockChangedHandler is not null && _services?.GetService<IGlobalInputService>() is { } gi1)
                gi1.CapsLockChanged -= _capsLockChangedHandler;
            if (_hotkeyTriggeredHandler is not null && _services?.GetService<IGlobalInputService>() is { } gi2)
            {
                gi2.HotkeyTriggered -= _hotkeyTriggeredHandler;
                gi2.EscapeInterceptor = null;
            }
            if (_audioStateChangedHandler is not null && _services?.GetService<IAudioMixerService>() is { } aud)
                aud.AudioStateChanged -= _audioStateChangedHandler;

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
            _cts?.Dispose();
            _cts = null;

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
