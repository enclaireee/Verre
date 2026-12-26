using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using Cove.Compose.Host;
using Cove.Compose.Surfaces;
using Cove.Core.Compose;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.Core.Focus;
using Cove.Core.Ipc;
using Cove.Core.Lyrics;
using Cove.Core.Shell;
using Cove.Core.Spotlight;
using Cove.Core.Theme;
using Cove.Win32.Shell;
using Microsoft.Extensions.DependencyInjection;

namespace Cove.App;

/// <summary>
/// Zero-WPF, Zero-D3D9 always-on Cove Composition Shell host.
/// Runs on a single STA Win32 + DispatcherQueue + Windows.UI.Composition message loop
/// sleeping at 0.00% CPU in GetMessageW at rest, with Direct2D WARP painting and on-demand
/// Cove.UI.exe launching for Settings, Scratchpad, Screenshot Markup, and Quick Capture.
/// </summary>
public sealed class ComposeShellApp : IDisposable
{
    private readonly string[] _args;
    private readonly bool _isTryMode;
    private readonly WorkAreaRecoveryGuard _workAreaRecoveryGuard = new();

    private Mutex? _singleInstanceMutex;
    private bool _ownsMutex;
    private bool _isRestarting;
    private bool _isShuttingDown;
    private bool _isFullscreenHidden;
    private CancellationTokenSource? _cts;
    private ServiceProvider? _services;

    // Composition host + always-on surfaces
    private ComposeAppLoop? _loop;
    private MonitorHost? _primaryHost;
    private DwmThumbnailHost? _thumbHost;
    private ComposeTopBarSurface? _topBar;
    private ComposeCenterCoveSurface? _centerCove;
    private ComposeDockSurface? _dock;
    private ComposeFlyoutHost? _flyoutHost;
    private ComposeAltTabOverlay? _altTab;
    private ComposeSpotlightOverlay? _spotlight;
    private ComposeClipboardOverlay? _clipboardOverlay;
    private readonly Dictionary<string, (MonitorHost Host, ComposeSecondaryTopBarSurface Bar)> _secondaryMonitors = new(StringComparer.Ordinal);

    // Core services
    private ISettingsStore? _settingsStore;
    private IWindowEffectsService? _effects;
    private ITaskbarGuard? _taskbarGuard;
    private AppBarManager? _appBar;
    private IWorkspaceService? _workspaces;
    private IClipboardHistoryService? _clipboard;
    private IGlobalInputService? _globalInput;
    private IFullscreenDetector? _fullscreenDetector;
    private IWallpaperSampler? _wallpaperSampler;
    private IAudioMixerService? _audio;
    private IOsdBus? _osdBus;
    private IUiHelperService? _uiHelper;
    private ITrayIconService? _trayIcon;
    private IShellLogger? _logger;

    // Theme, AppBar, and wake/recovery state
    private ThemeSample _cachedWallpaperSample = CoveThemePalette.DefaultStartupSample;
    private CoveThemePalette _palette;
    private (ThemeModePreference Mode, AccentPreset Accent, double GlassOpacity, double SpecularRimIntensity)? _lastThemeSig;
    private (bool MultiMonitor, TopBarVisualStyle Style, int HeightPx, int TopMarginPx, int HorizontalPaddingPx, int IslandCornerRadiusPx, string ClockFormat)? _lastSecondarySig;
    private bool _lastAppBarActive;
    private int _lastAppBarHeightPx = -1;
    private int _lastAppBarWidthPx = -1;
    private int _lastVolPct = -1;
    private bool _lastMuted;
    private nuint _workAreaDebounceTimer;
    private CancellationTokenSource? _wakeSettleCts;

    public ComposeShellApp(string[] args)
    {
        _args = args;
        _isTryMode = args.Any(a => string.Equals(a, "--try", StringComparison.OrdinalIgnoreCase));
        _palette = CoveThemePalette.Build(_cachedWallpaperSample, new ThemeSettings());
    }

    public int Run()
    {
        WaitForPriorPidIfRequested();

        if (!AcquireSingleInstanceOrForwardIpc())
            return 0;

        _cts = new CancellationTokenSource();
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;

        try
        {
            InitializeAndRunLoop();
            return 0;
        }
        catch (Exception ex)
        {
            EmergencyRestoreOsState();
            _logger?.Error(nameof(ComposeShellApp), "Fatal error in Cove Composition Shell", ex);
            return 1;
        }
        finally
        {
            Dispose();
        }
    }

    private void WaitForPriorPidIfRequested()
    {
        for (int i = 0; i < _args.Length - 1; i++)
        {
            if (string.Equals(_args[i], "--wait-pid", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(_args[i + 1], out int priorPid) &&
                priorPid > 0 && priorPid != Environment.ProcessId)
            {
                try
                {
                    using var prior = Process.GetProcessById(priorPid);
                    prior.WaitForExit(10_000);
                }
                catch { }
                break;
            }
        }
    }

    private bool AcquireSingleInstanceOrForwardIpc()
    {
        bool createdNew;
        try
        {
            _singleInstanceMutex = new Mutex(initiallyOwned: true, CoveIpcProtocol.ShellMutexName, out createdNew);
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

            string cmd = _args.FirstOrDefault(a =>
                a.StartsWith("--", StringComparison.Ordinal) &&
                !string.Equals(a, "--wait-pid", StringComparison.OrdinalIgnoreCase)) ?? "--settings";
            SendIpcCommandToRunningInstance(cmd);
            return false;
        }

        _ownsMutex = true;
        return true;
    }

    private void InitializeAndRunLoop()
    {
        var actions = new ShellActionsBridge(this);
        _services = ServiceRegistration.Build(actions, isTryMode: _isTryMode);

        _logger = _services.GetRequiredService<IShellLogger>();
        _settingsStore = _services.GetRequiredService<ISettingsStore>();
        _effects = _services.GetRequiredService<IWindowEffectsService>();
        _taskbarGuard = _services.GetRequiredService<ITaskbarGuard>();
        _appBar = _services.GetRequiredService<AppBarManager>();
        _workspaces = _services.GetRequiredService<IWorkspaceService>();
        _clipboard = _services.GetRequiredService<IClipboardHistoryService>();
        _globalInput = _services.GetRequiredService<IGlobalInputService>();
        _fullscreenDetector = _services.GetRequiredService<IFullscreenDetector>();
        _wallpaperSampler = _services.GetRequiredService<IWallpaperSampler>();
        _audio = _services.GetRequiredService<IAudioMixerService>();
        _osdBus = _services.GetRequiredService<IOsdBus>();
        _uiHelper = _services.GetRequiredService<IUiHelperService>();
        _trayIcon = _services.GetRequiredService<ITrayIconService>();

        var foreground = _services.GetRequiredService<IForegroundWindowService>();
        var privacy = _services.GetRequiredService<IPrivacyMonitorService>();
        var trayHost = _services.GetRequiredService<ISystemTrayHostService>();
        var media = _services.GetRequiredService<IMediaService>();
        var otpService = _services.GetRequiredService<IOtpNotificationService>();
        var systemStatus = _services.GetRequiredService<ISystemStatusService>();
        var installedApps = _services.GetRequiredService<IInstalledAppsService>();
        var calendar = _services.GetRequiredService<ICalendarAndTodoService>();
        var aiUsage = _services.GetRequiredService<IAiUsageService>();
        var iconProvider = _services.GetRequiredService<IIconProvider>();

        // 1. Instant default palette (zero disk I/O before first paint)
        _palette = CoveThemePalette.Build(_cachedWallpaperSample, _settingsStore.Current.Theme);
        _lastThemeSig = MakeThemeSig(_settingsStore.Current.Theme);

        // 2. Start IPC server & core OS services (defer trayHost.Start until AFTER AppBar registers!)
        _ = RunIpcServerLoopAsync(_cts!.Token);
        _workspaces.Start();
        _clipboard.Start();
        foreground.Start();
        privacy.Start();
        installedApps.RefreshAsync();
        SetupNativeTrayIcon();

        // 3. Boot Composition STA loop + primary MonitorHost (WS_EX_NOREDIRECTIONBITMAP + region-clipped InputHost)
        _loop = new ComposeAppLoop(iconProvider);
        var primaryMon = _effects.GetPrimaryMonitor();
        _primaryHost = new MonitorHost(_loop, primaryMon, enablePrimaryOsHooks: true);
        _thumbHost = new DwmThumbnailHost(_primaryHost.VisualHwnd, _effects);

        // 4. Mount all always-on surfaces & overlays on primary MonitorHost
        _topBar = new ComposeTopBarSurface(
            _loop, _primaryHost, _settingsStore, foreground, _workspaces, _audio,
            _services.GetRequiredService<IAudioOutputDeviceService>(),
            privacy, systemStatus,
            _services.GetRequiredService<ICaffeineService>(),
            trayHost,
            _services.GetRequiredService<ISystemTelemetryService>(),
            aiUsage, _osdBus, _palette);

        _centerCove = new ComposeCenterCoveSurface(
            _loop, _primaryHost, _settingsStore, media, _audio, privacy, otpService,
            _services.GetRequiredService<IScreenshotLandingBus>(),
            calendar, _clipboard,
            _services.GetRequiredService<ILyricsProvider>(),
            _osdBus,
            _services.GetRequiredService<FocusTimerEngine>(),
            actions, _palette);

        _dock = new ComposeDockSurface(
            _loop, _primaryHost, _settingsStore,
            _services.GetRequiredService<IRunningAppsService>(),
            _effects, media, actions, _thumbHost, _palette);

        _flyoutHost = new ComposeFlyoutHost(
            _loop, _primaryHost, _settingsStore, _taskbarGuard, _workspaces, foreground, _audio,
            _services.GetRequiredService<IAudioOutputDeviceService>(),
            _services.GetRequiredService<IBrightnessService>(),
            systemStatus, privacy,
            _services.GetRequiredService<ICaffeineService>(),
            _services.GetRequiredService<ISystemTelemetryService>(),
            trayHost, aiUsage, calendar,
            _services.GetRequiredService<IAppUpdateService>(),
            _clipboard,
            _services.GetRequiredService<FocusTimerEngine>(),
            _osdBus, actions, _palette);

        _altTab = new ComposeAltTabOverlay(
            _loop, _primaryHost, _workspaces, _settingsStore, _globalInput, _thumbHost, _palette);

        _spotlight = new ComposeSpotlightOverlay(
            _loop, _primaryHost,
            _services.GetRequiredService<SpotlightSearchCoordinator>(),
            _settingsStore, _clipboard, _effects, _osdBus, _palette);

        _clipboardOverlay = new ComposeClipboardOverlay(
            _loop, _primaryHost, _clipboard,
            _services.GetRequiredService<ISnippetStore>(),
            _settingsStore, _effects, _osdBus, _palette);

        WireMonitorAndSurfaceRouting();
        WireShellServiceEvents();

        // 5. Reserve top AppBar space + hide native taskbar if configured (never in --try mode!)
        SyncAppBarRegistration(force: true);
        if (!_isTryMode)
            SyncTaskbarReplacement(_settingsStore.Current);

        // Start Shell_TrayWnd notification proxy AFTER AppBar registration so FindWindow hits Explorer first
        trayHost.Start();

        ReconcileSecondaryMonitors(force: true);

        // 6. Start fullscreen detector, global hotkeys, async wallpaper sampling & background services
        _fullscreenDetector.Start();
        if (!_isTryMode)
            _globalInput.Start();

        RefreshWallpaperThemeAsync();
        _ = media.StartAsync(_cts.Token);
        if (_settingsStore.Current.Notch.EnableOtpDetection)
            _ = otpService.StartAsync(_cts.Token);
        _ = systemStatus.RefreshAsync();
        _ = calendar.RefreshIcsSourcesAsync(_cts.Token);
        if (_settingsStore.Current.AiUsage.Enabled)
            _ = aiUsage.RefreshAsync(_cts.Token);
        _services.GetRequiredService<IAppUpdateService>().StartBackgroundChecks();

        if (_args.Any(a => string.Equals(a, "--settings", StringComparison.OrdinalIgnoreCase)))
            OpenSettingsWindow();

        _logger.Info(nameof(ComposeShellApp), "Cove Composition Shell v3.0 started cleanly (Zero WPF, Zero D3D9, WARP + Windows.UI.Composition).");

        // Enter 0%-CPU-at-rest GetMessageW loop until Shutdown()
        _loop.Run();
    }

    private void WireMonitorAndSurfaceRouting()
    {
        var loop = _loop!;
        var host = _primaryHost!;

        loop.DirtyFlush += dirty =>
        {
            _topBar?.HandleDirty(dirty);
            _dock?.HandleDirty(dirty);
            _flyoutHost?.RefreshIfOpen(dirty);
        };

        _topBar!.WidgetActivated += (kind, anchor) =>
        {
            _spotlight?.Close();
            _clipboardOverlay?.Close();
            _centerCove?.Collapse();
            _dock?.DismissPopups();
            _flyoutHost?.Toggle(kind, anchor, _effects);
        };

        _topBar.WidgetContextMenuRequested += (kind, anchor) =>
        {
            _spotlight?.Close();
            _clipboardOverlay?.Close();
            _centerCove?.Collapse();
            _dock?.DismissPopups();
            _flyoutHost?.Toggle(kind, anchor, _effects);
        };

        // Ordered input routing (highest Z-layer to lowest Z-layer)
        host.HoverChanged += t =>
        {
            if (_spotlight is { IsOpen: true } && _spotlight.HandleHover(t)) return;
            if (_clipboardOverlay is { IsOpen: true } && _clipboardOverlay.HandleHover(t)) return;
            if (_altTab is { IsOpen: true } && _altTab.HandleHover(t)) return;
            if (_flyoutHost is { IsOpen: true } && _flyoutHost.HandleHover(t)) return;
            _centerCove?.HandleHover(t);
            _topBar?.HandleHover(t);
            _dock?.HandleHover(t);
        };

        host.PointerMoved += (x, y, _) =>
        {
            if (_flyoutHost is { IsOpen: true } && _flyoutHost.HandlePointerMove(x, y)) return;
            if (_centerCove?.HandlePointerMove(x, y) == true) return;
            _dock?.HandlePointerMove(x, y);
        };

        host.PointerDown += e =>
        {
            if (_spotlight is { IsOpen: true }) { _spotlight.HandlePointerDown(e); return; }
            if (_clipboardOverlay is { IsOpen: true }) { _clipboardOverlay.HandlePointerDown(e); return; }
            if (_altTab is { IsOpen: true }) { _altTab.HandlePointerDown(e); return; }
            if (_flyoutHost is { IsOpen: true })
            {
                // Allow direct click-switching to another top-bar widget without double-click
                if (e.Target?.Id.StartsWith(ComposeTopBarSurface.HitPrefix, StringComparison.Ordinal) == true)
                {
                    _topBar?.HandlePointerDown(e);
                    return;
                }
                _flyoutHost.HandlePointerDown(e);
                return;
            }
            if (_dock is { IsContextMenuOpen: true } && _dock.HandlePointerDown(e)) return;
            if (_centerCove?.HandlePointerDown(e) == true) return;
            if (_topBar?.HandlePointerDown(e) == true) return;
            _dock?.HandlePointerDown(e);
        };

        host.PointerUp += e =>
        {
            if (_flyoutHost?.HandlePointerUp(e) == true) return;
            if (_centerCove?.HandlePointerUp(e) == true) return;
            _dock?.HandlePointerUp(e);
        };

        host.PointerWheel += e =>
        {
            if (_spotlight is { IsOpen: true } && _spotlight.HandleWheel(e)) return;
            if (_clipboardOverlay is { IsOpen: true } && _clipboardOverlay.HandleWheel(e)) return;
            if (_altTab is { IsOpen: true } && _altTab.HandleWheel(e)) return;
            if (_topBar?.HandleWheel(e) == true) return;
            _dock?.HandleWheel(e);
        };

        host.KeyDown += e =>
        {
            if (_spotlight is { IsOpen: true } && _spotlight.HandleKeyDown(e)) return;
            if (_clipboardOverlay is { IsOpen: true } && _clipboardOverlay.HandleKeyDown(e)) return;
            if (_flyoutHost is { IsOpen: true } && _flyoutHost.HandleKeyDown(e)) return;
            _dock?.HandleKeyDown(e);
        };

        host.CharReceived += ch =>
        {
            if (_spotlight is { IsOpen: true } && _spotlight.HandleChar(ch)) return;
            if (_clipboardOverlay is { IsOpen: true } && _clipboardOverlay.HandleChar(ch)) return;
            _flyoutHost?.HandleChar(ch);
        };

        host.WindowDeactivated += () =>
        {
            _spotlight?.HandleWindowDeactivated();
            _clipboardOverlay?.HandleWindowDeactivated();
            if (_flyoutHost is { IsOpen: true })
                _flyoutHost.Close();
        };

        host.DpiChanged += dpi =>
        {
            _topBar?.SetDpiScale(dpi);
            _centerCove?.SetDpiScale(dpi);
            _dock?.SetDpiScale(dpi);
            _flyoutHost?.SetDpiScale(dpi);
            _altTab?.SetDpiScale(dpi);
            _spotlight?.SetDpiScale(dpi);
            _clipboardOverlay?.SetDpiScale(dpi);
            SyncAppBarRegistration(force: true);
        };

        // Primary OS shell & resilience hooks
        host.EmergencyTaskbarHotkey += () => _taskbarGuard?.ToggleNativeTaskbar();
        host.SessionEnding += EmergencyRestoreOsState;

        host.TaskbarCreated += () =>
        {
            if (_appBar?.IsRegistered != true) return;
            _appBar.ResetAfterExplorerRestart();
            _lastAppBarActive = false;
            _lastAppBarHeightPx = -1;
            _logger?.Info(nameof(ComposeShellApp), "Explorer restarted (TaskbarCreated) — re-syncing AppBar and taskbar.");
            if (!_isTryMode)
                _taskbarGuard?.ResyncAfterExplorerRestart();
            SyncAppBarRegistration(force: true);
            StartPostWakeSettleSweep();
        };

        host.AppBarPosChanged += ScheduleDebouncedWorkAreaReapply;
        host.WorkAreaSettingChanged += ScheduleDebouncedWorkAreaReapply;
        host.ThemeOrWallpaperSettingChanged += RefreshWallpaperThemeAsync;

        host.WakeOrDisplayChanged += reason =>
        {
            _logger?.Info(nameof(ComposeShellApp), $"System wake/display sync triggered ({reason}).");
            _workAreaRecoveryGuard.Reset();
            var freshPrimary = _effects!.GetPrimaryMonitor();
            _primaryHost?.UpdateMonitor(freshPrimary);
            _topBar?.ApplySettingsAndLayout();
            _centerCove?.ApplySettings();
            _dock?.ApplySettings();
            SyncAppBarRegistration(force: true);
            ReconcileSecondaryMonitors(force: true);
            StartPostWakeSettleSweep();
        };
    }

    private void WireShellServiceEvents()
    {
        _settingsStore!.SettingsChanged += OnSettingsChanged;
        _fullscreenDetector!.FullscreenStateChanged += OnFullscreenChanged;
        _globalInput!.CapsLockChanged += OnCapsLockChanged;
        _globalInput.HotkeyTriggered += OnHotkeyTriggered;

        _lastVolPct = (int)Math.Round(_audio!.MasterVolume * 100);
        _lastMuted = _audio.IsMasterMuted;
        _audio.AudioStateChanged += OnAudioStateChanged;

        _globalInput.EscapeInterceptor = () =>
        {
            bool handled = false;
            if (_spotlight is { IsOpen: true }) { _spotlight.HandleEscapeAsync(); handled = true; }
            if (_clipboardOverlay is { IsOpen: true }) { _clipboardOverlay.HandleEscapeAsync(); handled = true; }
            if (_flyoutHost is { IsOpen: true }) { _loop?.Post(() => _flyoutHost.Close()); handled = true; }
            if (_dock is { IsContextMenuOpen: true }) { _loop?.Post(() => _dock.DismissPopups()); handled = true; }
            return handled;
        };
    }

    private void OnSettingsChanged(object? sender, ShellSettings updated)
    {
        _loop?.Post(() =>
        {
            if (_isShuttingDown) return;

            var sig = MakeThemeSig(updated.Theme);
            if (_lastThemeSig != sig)
            {
                _lastThemeSig = sig;
                ApplyPaletteToAllSurfaces(CoveThemePalette.Build(_cachedWallpaperSample, updated.Theme));
            }

            _topBar?.ApplySettingsAndLayout();
            _centerCove?.ApplySettings();
            _dock?.ApplySettings();
            SyncAppBarRegistration(force: false);
            if (!_isTryMode)
                SyncTaskbarReplacement(updated);
            ReconcileSecondaryMonitors(force: false);
        });
    }

    private void OnFullscreenChanged(object? sender, bool isFullscreen)
    {
        _loop?.Post(() =>
        {
            if (_isShuttingDown) return;
            _isFullscreenHidden = isFullscreen;
            _topBar?.SetFullscreenHidden(isFullscreen);
            _centerCove?.SetFullscreenHidden(isFullscreen);
            _dock?.SetFullscreenHidden(isFullscreen);
            if (isFullscreen)
            {
                _flyoutHost?.Close();
                _dock?.DismissPopups();
            }
        });
    }

    private void OnCapsLockChanged(object? sender, bool isOn)
    {
        var osdCfg = _settingsStore!.Current.Osd;
        if (osdCfg.Enabled && osdCfg.ShowCapsLock)
            _osdBus!.Publish(new OsdNotification(OsdKind.CapsLock, "\uE752", isOn ? "Caps Lock On" : "Caps Lock Off", DurationMs: 900));
    }

    private void OnAudioStateChanged(object? sender, EventArgs e)
    {
        int pct = (int)Math.Round(_audio!.MasterVolume * 100);
        bool muted = _audio.IsMasterMuted;
        if (pct == _lastVolPct && muted == _lastMuted) return;
        _lastVolPct = pct;
        _lastMuted = muted;

        var osdCfg = _settingsStore!.Current.Osd;
        if (!osdCfg.Enabled || !osdCfg.ShowVolume) return;
        string glyph = muted || pct == 0 ? "\uE74F" : pct < 34 ? "\uE993" : pct < 67 ? "\uE994" : "\uE767";
        _osdBus!.Publish(new OsdNotification(
            OsdKind.Volume,
            glyph,
            muted ? "Muted" : $"{pct}%",
            Progress01: muted ? 0.0 : pct / 100.0,
            DurationMs: osdCfg.DurationMs));
    }

    private void OnHotkeyTriggered(object? sender, string actionId)
    {
        if (actionId.StartsWith("workspace.switch.", StringComparison.Ordinal) &&
            int.TryParse(actionId.AsSpan("workspace.switch.".Length), out int swIdx))
        {
            _workspaces?.SwitchToWorkspace(swIdx);
            return;
        }
        if (actionId.StartsWith("workspace.move.", StringComparison.Ordinal) &&
            int.TryParse(actionId.AsSpan("workspace.move.".Length), out int mvIdx))
        {
            _workspaces?.MoveForegroundToWorkspace(mvIdx);
            return;
        }

        switch (actionId)
        {
            case "spotlight": ToggleSpotlight(); break;
            case "clipboard": ToggleClipboard(); break;
            case "scratchpad":
                _loop?.Post(() => { _spotlight?.Close(); _clipboardOverlay?.Close(); });
                _uiHelper?.OpenScratchpad();
                break;
            case "ocr": _uiHelper?.StartOcrCapture(); break;
            case "colorPicker": _uiHelper?.StartColorPicker(); break;
            case "regionCapture": _uiHelper?.StartRegionCapture(); break;
            case "workspace.prev": _workspaces?.SwitchRelative(-1); break;
            case "workspace.next": _workspaces?.SwitchRelative(1); break;
            case "snap.left": _workspaces?.SnapForegroundWindow(WindowSnapDirection.Left); break;
            case "snap.right": _workspaces?.SnapForegroundWindow(WindowSnapDirection.Right); break;
            case "snap.up": _workspaces?.SnapForegroundWindow(WindowSnapDirection.Up); break;
            case "snap.down": _workspaces?.SnapForegroundWindow(WindowSnapDirection.Down); break;
            case "toggleAutoTile": _workspaces?.ToggleAutoTiling(); break;
            case "toggleFloat": _workspaces?.ToggleFloatingForeground(); break;
            case "toggleSticky": _workspaces?.ToggleStickyForeground(); break;
            case "emergency.taskbar": _taskbarGuard?.ToggleNativeTaskbar(); break;
            case "emergency.workspaces": _workspaces?.RestoreAllWindows(); break;
        }
    }

    private void ToggleSpotlight() => _loop?.Post(() =>
    {
        _flyoutHost?.Close();
        _clipboardOverlay?.Close();
        _altTab?.Close();
        _dock?.DismissPopups();
        _clipboard?.RememberForegroundBeforePopup();
        _spotlight?.Toggle();
    });

    private void ToggleClipboard() => _loop?.Post(() =>
    {
        _flyoutHost?.Close();
        _spotlight?.Close();
        _altTab?.Close();
        _dock?.DismissPopups();
        _clipboard?.RememberForegroundBeforePopup();
        _clipboardOverlay?.Toggle();
    });

    private void OpenSettingsWindow() => _uiHelper?.OpenSettings();

    private void SyncAppBarRegistration(bool force)
    {
        if (_appBar is null || _primaryHost is null || _topBar is null || _settingsStore is null)
            return;

        bool shouldReserve = !_isTryMode && _settingsStore.Current.TopBar.ReserveAppBarSpace;
        var bounds = _primaryHost.Monitor.BoundsPx;
        int heightPx = (int)Math.Ceiling(_topBar.ReservedHeightDip * _primaryHost.DpiScale);

        if (!force &&
            shouldReserve == _lastAppBarActive &&
            (!shouldReserve || (heightPx == _lastAppBarHeightPx && bounds.Width == _lastAppBarWidthPx)))
        {
            return;
        }

        _lastAppBarActive = shouldReserve;
        _lastAppBarHeightPx = heightPx;
        _lastAppBarWidthPx = bounds.Width;

        void ApplyAppBar()
        {
            if (shouldReserve)
            {
                _appBar.RegisterTopBar(_primaryHost.InputHwnd, bounds.Left, bounds.Top, bounds.Width, heightPx);
                _primaryHost.SetAppBarCallbackMessage(_appBar.CallbackMessageId);
            }
            else
            {
                _appBar.Unregister();
            }
        }

        if (_services?.GetService<ISystemTrayHostService>() is SystemTrayHostService traySvc)
            traySvc.RunWithExplorerTrayOnTop(ApplyAppBar);
        else
            ApplyAppBar();
    }

    private void SyncTaskbarReplacement(ShellSettings settings)
    {
        if (_taskbarGuard is null) return;
        if (settings.Dock.Enabled && settings.Dock.ReplaceWindowsTaskbar)
        {
            if (!_taskbarGuard.IsNativeTaskbarHidden)
                _taskbarGuard.HideNativeTaskbar();
        }
        else if (_taskbarGuard.IsNativeTaskbarHidden)
        {
            _taskbarGuard.RestoreNativeTaskbar();
        }
    }

    private void ScheduleDebouncedWorkAreaReapply()
    {
        if (_isShuttingDown || _isFullscreenHidden || _taskbarGuard?.IsNativeTaskbarHidden != true || _loop is null)
            return;

        _loop.StopTimer(ref _workAreaDebounceTimer);
        _workAreaDebounceTimer = _loop.StartTimer(WorkAreaRecoveryGuard.DefaultDebounceMs, () =>
        {
            _loop.StopTimer(ref _workAreaDebounceTimer);
            if (_isShuttingDown || _isFullscreenHidden || _taskbarGuard?.IsNativeTaskbarHidden != true)
                return;
            if (!_workAreaRecoveryGuard.TryConsume(Environment.TickCount64))
            {
                _logger?.Warn(nameof(ComposeShellApp), "Work-area reapply burst guard active; skipping rapid repeat.");
                return;
            }
            _taskbarGuard.ReapplyWorkAreaIfHidden(refreshClippedMaximized: true);
        });
    }

    private void StartPostWakeSettleSweep()
    {
        _wakeSettleCts?.Cancel();
        _wakeSettleCts?.Dispose();
        var cts = new CancellationTokenSource();
        _wakeSettleCts = cts;

        _ = Task.Run(async () =>
        {
            int[] delays = [150, 450, 1200, 2800];
            foreach (int ms in delays)
            {
                try { await Task.Delay(ms, cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }

                _loop?.Post(() =>
                {
                    if (_isShuttingDown || cts.IsCancellationRequested || _isFullscreenHidden) return;
                    if (_taskbarGuard?.IsNativeTaskbarHidden == true)
                        _taskbarGuard.ReapplyWorkAreaIfHidden(refreshClippedMaximized: true);
                });
            }
        }, cts.Token);
    }

    private void ReconcileSecondaryMonitors(bool force)
    {
        if (_loop is null || _effects is null || _settingsStore is null || _workspaces is null)
            return;

        var cur = _settingsStore.Current;
        var sig = (
            cur.Startup.MultiMonitorTopBar,
            cur.TopBar.Style,
            cur.TopBar.HeightPx,
            cur.TopBar.TopMarginPx,
            cur.TopBar.HorizontalPaddingPx,
            cur.TopBar.IslandCornerRadiusPx,
            cur.TopBar.ClockFormat ?? string.Empty);

        if (!force && _lastSecondarySig == sig)
            return;
        _lastSecondarySig = sig;

        if (!cur.Startup.MultiMonitorTopBar)
        {
            foreach (var entry in _secondaryMonitors.Values)
            {
                entry.Bar.Dispose();
                entry.Host.Dispose();
            }
            _secondaryMonitors.Clear();
            return;
        }

        var desired = new Dictionary<string, DisplayMonitorInfo>(StringComparer.Ordinal);
        foreach (var mon in _effects.GetAllMonitors())
        {
            if (mon.IsPrimary) continue;
            string key = $"{mon.DeviceName}|{mon.BoundsPx.Left},{mon.BoundsPx.Top},{mon.BoundsPx.Width}x{mon.BoundsPx.Height}|{mon.DpiScale:0.00}";
            desired.TryAdd(key, mon);
        }

        var toRemove = _secondaryMonitors.Keys.Where(k => !desired.ContainsKey(k)).ToList();
        foreach (string key in toRemove)
        {
            var (h, b) = _secondaryMonitors[key];
            b.Dispose();
            h.Dispose();
            _secondaryMonitors.Remove(key);
        }

        foreach (var (_, b) in _secondaryMonitors.Values)
            b.ApplySettingsAndLayout();

        foreach (var kv in desired)
        {
            if (_secondaryMonitors.ContainsKey(kv.Key)) continue;
            var host = new MonitorHost(_loop, kv.Value, enablePrimaryOsHooks: false);
            var bar = new ComposeSecondaryTopBarSurface(_loop, host, _settingsStore, _workspaces, _palette);
            _secondaryMonitors[kv.Key] = (host, bar);
        }
    }

    private void RefreshWallpaperThemeAsync()
    {
        var ct = _cts?.Token ?? CancellationToken.None;
        _ = Task.Run(() =>
        {
            if (ct.IsCancellationRequested || _wallpaperSampler is null || _settingsStore is null)
                return;

            ThemeSample sample;
            try { sample = _wallpaperSampler.SamplePrimaryMonitor(); }
            catch { return; }

            if (ct.IsCancellationRequested) return;
            _loop?.Post(() =>
            {
                if (_isShuttingDown) return;
                bool changed = _cachedWallpaperSample != sample;
                _cachedWallpaperSample = sample;
                var sig = MakeThemeSig(_settingsStore.Current.Theme);
                if (!changed && _lastThemeSig == sig) return;
                _lastThemeSig = sig;
                ApplyPaletteToAllSurfaces(CoveThemePalette.Build(sample, _settingsStore.Current.Theme));
            });
        }, ct);
    }

    private void ApplyPaletteToAllSurfaces(CoveThemePalette palette)
    {
        _palette = palette;
        _topBar?.ApplyTheme(palette);
        _centerCove?.ApplyTheme(palette);
        _dock?.ApplyTheme(palette);
        _flyoutHost?.ApplyTheme(palette);
        _altTab?.ApplyTheme(palette);
        _spotlight?.ApplyTheme(palette);
        _clipboardOverlay?.ApplyTheme(palette);
        foreach (var (_, bar) in _secondaryMonitors.Values)
            bar.ApplyTheme(palette);
    }

    private static (ThemeModePreference, AccentPreset, double, double) MakeThemeSig(ThemeSettings t) =>
        (t.Mode, t.Accent, t.GlassOpacity, t.SpecularRimIntensity);

    private void SetupNativeTrayIcon()
    {
        string tip = _isTryMode
            ? "Cove (Try Mode — beside native taskbar, no keys taken)"
            : "Cove v3.0 — Double-click for Settings, right-click for menu";
        _trayIcon!.Initialize(
            tip,
            OpenSettingsWindow,
            () =>
            [
                new TrayMenuEntry("Open Spotlight  (Alt+Space)", ToggleSpotlight),
                new TrayMenuEntry("Clipboard History  (Alt+V)", ToggleClipboard),
                new TrayMenuEntry("Scratchpad  (Alt+N)", () => _uiHelper?.OpenScratchpad()),
                new TrayMenuEntry(string.Empty, null, IsSeparator: true),
                new TrayMenuEntry("Open Settings…", OpenSettingsWindow),
                new TrayMenuEntry("Edit settings.json", () =>
                {
                    try { using var _ = Process.Start(new ProcessStartInfo(_settingsStore!.SettingsFilePath) { UseShellExecute = true }); } catch { }
                }),
                new TrayMenuEntry("Reload settings.json", () => _settingsStore!.Reload()),
                new TrayMenuEntry(string.Empty, null, IsSeparator: true),
                new TrayMenuEntry("Restore All Workspace Windows  (Ctrl+Alt+Shift+W)", () => _workspaces!.RestoreAllWindows()),
                new TrayMenuEntry("Toggle Native Taskbar  (Ctrl+Alt+Shift+T)", () => _taskbarGuard!.ToggleNativeTaskbar()),
                new TrayMenuEntry("Restore Native Taskbar Now", () => _taskbarGuard!.RestoreNativeTaskbar()),
                new TrayMenuEntry(string.Empty, null, IsSeparator: true),
                new TrayMenuEntry("Restart Cove", RequestRestart),
                new TrayMenuEntry("Quit Cove (Restores Taskbar & Windows)", RequestQuit)
            ]);
    }

    private static void SendIpcCommandToRunningInstance(string cmd)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", CoveIpcProtocol.ShellPipeName, PipeDirection.Out);
            client.Connect(timeout: 1000);
            byte[] payload = Encoding.UTF8.GetBytes(cmd);
            client.Write(payload, 0, payload.Length);
            client.Flush();
        }
        catch { }
    }

    private async Task RunIpcServerLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    CoveIpcProtocol.ShellPipeName,
                    PipeDirection.In,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
                string raw = (await reader.ReadToEndAsync(ct).ConfigureAwait(false)).Trim();
                if (string.IsNullOrEmpty(raw))
                    raw = "--settings";

                HandleIpcMessage(raw);
            }
            catch (OperationCanceledException) { break; }
            catch
            {
                try { await Task.Delay(150, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private void HandleIpcMessage(string raw)
    {
        if (CoveIpcProtocol.TryDecodeSettingsPreview(raw, out var previewSettings) && previewSettings is not null)
        {
            _settingsStore?.NotifyPreview(previewSettings);
            return;
        }
        if (CoveIpcProtocol.TryDecodeOsd(raw, out var osd) && osd is not null)
        {
            _osdBus?.Publish(osd);
            return;
        }
        if (CoveIpcProtocol.TryDecodeScreenshotLanded(raw, out var landed) && landed is not null)
        {
            _services?.GetService<IScreenshotLandingBus>()?.Publish(landed);
            return;
        }

        if (raw.StartsWith(CoveIpcProtocol.PrefixShellAction, StringComparison.Ordinal))
        {
            string act = raw[CoveIpcProtocol.PrefixShellAction.Length..].Trim();
            HandleShellAction(act);
            return;
        }

        switch (raw.ToLowerInvariant())
        {
            case "--spotlight": ToggleSpotlight(); break;
            case "--clipboard": ToggleClipboard(); break;
            case "--scratchpad":
                _loop?.Post(() => { _spotlight?.Close(); _clipboardOverlay?.Close(); });
                _uiHelper?.OpenScratchpad();
                break;
            case "--close-settings": _uiHelper?.CloseSettings(); break;
            case "--quit": RequestQuit(); break;
            case "--restart": RequestRestart(); break;
            default: OpenSettingsWindow(); break;
        }
    }

    private void HandleShellAction(string action)
    {
        if (action.StartsWith("open-flyout:", StringComparison.OrdinalIgnoreCase))
        {
            string kind = action["open-flyout:".Length..].Trim();
            _loop?.Post(() =>
            {
                _spotlight?.Close();
                _clipboardOverlay?.Close();
                _altTab?.Close();
                _centerCove?.Collapse();
                var anchor = new RectF((_primaryHost?.WidthDip ?? 1536f) - 240f, 0f, 220f, _topBar?.BottomEdgeDip ?? 30f);
                _flyoutHost?.Open(kind, anchor, _effects);
            });
            return;
        }

        switch (action.ToLowerInvariant())
        {
            case "restart": RequestRestart(); break;
            case "quit": RequestQuit(); break;
            case "toggle-taskbar": _taskbarGuard?.ToggleNativeTaskbar(); break;
            case "restore-taskbar": _taskbarGuard?.RestoreNativeTaskbar(); break;
            case "hide-taskbar": _taskbarGuard?.HideNativeTaskbar(); break;
            case "restore-workspaces": _workspaces?.RestoreAllWindows(); break;
            case "toggle-autotile": _workspaces?.ToggleAutoTiling(); break;
            case "open-spotlight": ToggleSpotlight(); break;
            case "open-clipboard": ToggleClipboard(); break;
            case "close-overlays":
                _loop?.Post(() =>
                {
                    _spotlight?.Close();
                    _clipboardOverlay?.Close();
                    _altTab?.Close();
                    _flyoutHost?.Close();
                    _centerCove?.Collapse();
                    _dock?.DismissPopups();
                });
                break;
            case "expand-notch":
                _loop?.Post(() => _centerCove?.Expand(ComposeCenterCoveSurface.CoveTab.Media));
                break;
            case "open-alttab":
                _loop?.Post(() =>
                {
                    _spotlight?.Close();
                    _clipboardOverlay?.Close();
                    _flyoutHost?.Close();
                    _altTab?.OpenSession(allWorkspaces: true, sameAppExe: null, step: 0);
                });
                break;
        }
    }

    private void RequestRestart() => _loop?.Post(() =>
    {
        if (_isRestarting) return;
        _isRestarting = true;

        try
        {
            string? exePath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
            {
                using var _ = Process.Start(new ProcessStartInfo(exePath, $"--wait-pid {Environment.ProcessId}")
                {
                    UseShellExecute = true,
                    WorkingDirectory = AppContext.BaseDirectory
                });
            }
        }
        catch (Exception ex)
        {
            _logger?.Error(nameof(ComposeShellApp), "Failed to launch restarted Cove instance", ex);
            _isRestarting = false;
            return;
        }

        RequestQuit();
    });

    private void RequestQuit() => _loop?.Post(() =>
    {
        if (_isShuttingDown) return;
        _isShuttingDown = true;
        _loop?.Shutdown();
    });

    private void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        EmergencyRestoreOsState();
        if (e.ExceptionObject is Exception ex)
            _logger?.Error(nameof(ComposeShellApp), "Unhandled AppDomain exception", ex);
    }

    private void OnProcessExit(object? sender, EventArgs e) => EmergencyRestoreOsState();

    private void EmergencyRestoreOsState()
    {
        try { _workspaces?.RestoreAllWindows(); } catch { }
        try
        {
            if (!_isTryMode && _settingsStore?.Current.Dock.RestoreTaskbarOnExitOrKill != false)
                _taskbarGuard?.RestoreNativeTaskbar();
        }
        catch { }
        try { _services?.GetService<ICaffeineService>()?.Disable(); } catch { }
    }

    private sealed class ShellActionsBridge(ComposeShellApp app) : IShellActions
    {
        public void OpenSpotlight() => app.ToggleSpotlight();
        public void OpenClipboard() => app.ToggleClipboard();
        public void OpenScratchpad() => app._uiHelper?.OpenScratchpad();
        public void StartOcrCapture() => app._uiHelper?.StartOcrCapture();
        public void StartColorPicker() => app._uiHelper?.StartColorPicker();
        public void StartRegionCapture() => app._uiHelper?.StartRegionCapture();
        public void OpenScreenshotMarkup(string imagePath) => app._uiHelper?.OpenScreenshotMarkup(imagePath);
        public void OpenSettings() => app.OpenSettingsWindow();
        public void RequestRestart() => app.RequestRestart();
        public void RequestQuit() => app.RequestQuit();
    }

    public void Dispose()
    {
        AppDomain.CurrentDomain.UnhandledException -= OnUnhandledException;
        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;

        if (!_ownsMutex) return;
        _isShuttingDown = true;

        try { _cts?.Cancel(); } catch { }
        try { _wakeSettleCts?.Cancel(); _wakeSettleCts?.Dispose(); } catch { }

        if (_settingsStore is not null) _settingsStore.SettingsChanged -= OnSettingsChanged;
        if (_fullscreenDetector is not null) _fullscreenDetector.FullscreenStateChanged -= OnFullscreenChanged;
        if (_globalInput is not null)
        {
            _globalInput.CapsLockChanged -= OnCapsLockChanged;
            _globalInput.HotkeyTriggered -= OnHotkeyTriggered;
            _globalInput.EscapeInterceptor = null;
        }
        if (_audio is not null) _audio.AudioStateChanged -= OnAudioStateChanged;

        EmergencyRestoreOsState();

        try { _uiHelper?.CloseAll(); } catch { }
        try
        {
            if (_services?.GetService<ISystemTrayHostService>() is SystemTrayHostService traySvc)
                traySvc.RunWithExplorerTrayOnTop(() => _appBar?.Unregister());
            else
                _appBar?.Unregister();
        }
        catch { }

        foreach (var entry in _secondaryMonitors.Values)
        {
            try { entry.Bar.Dispose(); } catch { }
            try { entry.Host.Dispose(); } catch { }
        }
        _secondaryMonitors.Clear();

        try { _clipboardOverlay?.Dispose(); } catch { }
        try { _spotlight?.Dispose(); } catch { }
        try { _altTab?.Dispose(); } catch { }
        try { _flyoutHost?.Dispose(); } catch { }
        try { _dock?.Dispose(); } catch { }
        try { _centerCove?.Dispose(); } catch { }
        try { _topBar?.Dispose(); } catch { }
        try { _thumbHost?.Dispose(); } catch { }
        try { _primaryHost?.Dispose(); } catch { }
        try { _loop?.Dispose(); } catch { }
        try { _trayIcon?.Dispose(); } catch { }
        try { _services?.Dispose(); } catch { }
        try { _cts?.Dispose(); } catch { }

        try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;
        _ownsMutex = false;
    }
}
