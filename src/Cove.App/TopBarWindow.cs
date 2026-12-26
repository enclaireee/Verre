using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.Core.Shell;
using Cove.DesignSystem.Controls;
using Cove.Win32.Native;
using Cove.Win32.Shell;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;
using WpfOrientation = System.Windows.Controls.Orientation;

namespace Cove.App;

/// <summary>
/// Minimal, customizable 3-zone Top Bar shell host supporting:
/// - FloatingIslands (SketchyBar / Waybar-inspired floating glass pills)
/// - FrostedRail (classic edge-to-edge macOS frosted DWM Acrylic rail)
/// - BareTransparent (floating text, icons, and center notch directly over wallpaper)
/// Caches AppBar &amp; DWM blur state to eliminate slider-drag lag and SPI_SETWORKAREA storms.
/// </summary>
public sealed class TopBarWindow : Window
{
    private const int HotkeyToggleTaskbarId = 0x5645; // 'VE'
    private const double IslandShadowAllowance = 8;

    private static readonly DropShadowEffect IslandShadowLight = CreateFrozenShadow(Colors.Black, 270, 2, 10, 0.14);
    private static readonly DropShadowEffect IslandShadowDark = CreateFrozenShadow(Colors.Black, 270, 2, 10, 0.28);
    private static readonly DropShadowEffect BareShadowLight = CreateFrozenShadow(Colors.White, 315, 1, 6, 0.35);
    private static readonly DropShadowEffect BareShadowDark = CreateFrozenShadow(Colors.Black, 315, 1, 6, 0.45);

    private static DropShadowEffect CreateFrozenShadow(Color color, double direction, double depth, double blurRadius, double opacity)
    {
        var fx = new DropShadowEffect
        {
            Color = color,
            Direction = direction,
            ShadowDepth = depth,
            BlurRadius = blurRadius,
            Opacity = opacity
        };
        fx.Freeze();
        return fx;
    }

    private readonly ISettingsStore _settingsStore;
    private readonly ITaskbarGuard _taskbarGuard;
    private readonly AppBarManager _appBar;
    private readonly IShellLogger _logger;
    private readonly IReadOnlyList<ITopBarWidget> _widgets;

    private readonly Grid _rootGrid;
    private readonly Border _railBackground;
    private readonly Border _railSheen;
    private readonly Border _bottomSpecularLine;
    private readonly Grid _layoutGrid;
    private readonly Grid _leftIsland;
    private readonly Grid _rightIsland;
    private readonly Border _leftShadow;
    private readonly Border _rightShadow;
    private readonly Border _leftGlass;
    private readonly Border _rightGlass;
    private readonly Border _leftGrain;
    private readonly Border _rightGrain;
    private readonly Border _leftRim;
    private readonly Border _rightRim;
    private readonly Border _leftSheen;
    private readonly Border _rightSheen;
    private readonly StackPanel _leftZone;
    private readonly StackPanel _centerZone;
    private readonly StackPanel _rightZone;
    private readonly Dictionary<string, Border> _mountedSlots = new(StringComparer.OrdinalIgnoreCase);

    private HwndSource? _hwndSource;
    private nint _displayPowerNotifyHandle;
    private int _lastConsoleDisplayState = -1;
    private uint _taskbarCreatedMsg;
    private bool _isFullscreenHidden;
    private bool _widgetsMounted;
    private bool _isClosed;
    public bool IsTryMode { get; set; }
    private int _layoutScheduled;
    private int _pendingForceAppBar;
    private DispatcherTimer? _workAreaDebounceTimer;
    private CancellationTokenSource? _wakeSettleCts;
    private readonly WorkAreaRecoveryGuard _workAreaRecoveryGuard = new();

    // Cached OS state so dragging visual sliders never thrashes SHAppBarMessage / SPI_SETWORKAREA
    private int _lastAppBarHeightPx = -1;
    private int _lastAppBarWidthPx = -1;
    private bool _lastAppBarActive;
    private string _lastBlurKey = string.Empty;

    public TopBarWindow(
        ISettingsStore settingsStore,
        ITaskbarGuard taskbarGuard,
        AppBarManager appBar,
        IEnumerable<ITopBarWidget> widgets,
        IShellLogger logger)
    {
        _settingsStore = settingsStore;
        _taskbarGuard = taskbarGuard;
        _appBar = appBar;
        _widgets = widgets.ToList();
        _logger = logger;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = WpfBrushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Auto);

        _leftZone = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = WpfHorizontalAlignment.Left,
            Margin = new Thickness(4, 0, 4, 0)
        };

        _centerZone = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = WpfHorizontalAlignment.Center
        };

        _rightZone = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = WpfHorizontalAlignment.Right,
            Margin = new Thickness(4, 0, 4, 0)
        };

        _leftIsland = CreateIsland(_leftZone, WpfHorizontalAlignment.Left, out _leftShadow, out _leftGlass, out _leftGrain, out _leftSheen, out _leftRim);
        _rightIsland = CreateIsland(_rightZone, WpfHorizontalAlignment.Right, out _rightShadow, out _rightGlass, out _rightGrain, out _rightSheen, out _rightRim);

        _layoutGrid = new Grid { VerticalAlignment = VerticalAlignment.Top };
        _layoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _layoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _layoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        Grid.SetColumn(_leftIsland, 0);
        Grid.SetColumn(_centerZone, 1);
        Grid.SetColumn(_rightIsland, 2);
        _layoutGrid.Children.Add(_leftIsland);
        _layoutGrid.Children.Add(_centerZone);
        _layoutGrid.Children.Add(_rightIsland);

        _railSheen = new Border { IsHitTestVisible = false };
        _railSheen.SetResourceReference(Border.BackgroundProperty, "TopBarSheenBrush");

        _bottomSpecularLine = new Border
        {
            Height = 1,
            VerticalAlignment = VerticalAlignment.Bottom,
            IsHitTestVisible = false
        };
        _bottomSpecularLine.SetResourceReference(Border.BackgroundProperty, "SpecularBottomLineBrush");

        _railBackground = new Border
        {
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            SnapsToDevicePixels = true
        };
        _railBackground.SetResourceReference(Border.BackgroundProperty, "GlassTopBarFill");

        _rootGrid = new Grid { Background = null }; // null keeps gaps between islands click-through!
        _rootGrid.Children.Add(_railBackground);
        _rootGrid.Children.Add(_railSheen);
        _rootGrid.Children.Add(_layoutGrid);
        _rootGrid.Children.Add(_bottomSpecularLine);

        Content = _rootGrid;

        SourceInitialized += OnSourceInitialized;
        _settingsStore.SettingsChanged += OnSettingsChanged;
        AdaptiveThemeManager.ThemeApplied += OnThemeApplied;
    }

    private void ScheduleLayout(bool forceAppBarUpdate)
    {
        if (_isClosed) return;
        if (forceAppBarUpdate)
            Interlocked.Exchange(ref _pendingForceAppBar, 1);
        if (Interlocked.Exchange(ref _layoutScheduled, 1) != 0)
            return;

        Dispatcher.BeginInvoke(() =>
        {
            Interlocked.Exchange(ref _layoutScheduled, 0);
            bool force = Interlocked.Exchange(ref _pendingForceAppBar, 0) != 0;
            ApplyLayoutAndStyle(_settingsStore.Current, forceAppBarUpdate: force);
        });
    }

    private void OnThemeApplied(object? sender, EventArgs e) => ScheduleLayout(forceAppBarUpdate: false);

    private static Grid CreateIsland(
        UIElement content,
        WpfHorizontalAlignment alignment,
        out Border shadowLayer,
        out Border glassLayer,
        out Border grainLayer,
        out Border sheenLayer,
        out Border rimLayer)
    {
        // Single cached glass + elevation shadow sibling (prevents double-stacked alpha opacity while keeping text razor-sharp)
        shadowLayer = new Border
        {
            IsHitTestVisible = false,
            CacheMode = new BitmapCache(),
            Effect = IslandShadowDark
        };
        shadowLayer.SetResourceReference(Border.BackgroundProperty, "GlassCapsuleFill");

        glassLayer = new Border { IsHitTestVisible = false, Visibility = Visibility.Collapsed };

        grainLayer = new Border
        {
            IsHitTestVisible = false,
            Opacity = 0.55,
            Visibility = Visibility.Collapsed
        };

        sheenLayer = new Border
        {
            Height = 1,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(12, 0, 12, 0),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        sheenLayer.SetResourceReference(Border.BackgroundProperty, "SpecularTopCatchBrush");

        rimLayer = new Border
        {
            BorderThickness = new Thickness(1),
            SnapsToDevicePixels = true,
            IsHitTestVisible = false
        };
        rimLayer.SetResourceReference(Border.BorderBrushProperty, "SpecularRimBrush");

        var island = new Grid
        {
            HorizontalAlignment = alignment,
            VerticalAlignment = VerticalAlignment.Center
        };
        island.Children.Add(shadowLayer);
        island.Children.Add(glassLayer);
        island.Children.Add(grainLayer);
        island.Children.Add(sheenLayer);
        island.Children.Add(rimLayer);
        island.Children.Add(content);
        return island;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        // WS_EX_NOACTIVATE keeps clicks from stealing focus from user apps or disrupting Dynamic Island Z-order
        Win32Interop.ApplyToolWindowStyle(hwnd, noActivate: true);

        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProc);
        _taskbarCreatedMsg = Win32Interop.RegisterWindowMessage("TaskbarCreated");

        // Emergency global hotkey: Ctrl+Alt+Shift+T restores/toggles the native Windows taskbar immediately
        Win32Interop.RegisterHotKey(
            hwnd,
            HotkeyToggleTaskbarId,
            Win32Interop.MOD_CONTROL | Win32Interop.MOD_ALT | Win32Interop.MOD_SHIFT | Win32Interop.MOD_NOREPEAT,
            (uint)'T');

        // Listen for Modern Standby (S0ix) display off -> on transitions (lid open / wake)
        var displayStateGuid = Win32Interop.GUID_CONSOLE_DISPLAY_STATE;
        _displayPowerNotifyHandle = Win32Interop.RegisterPowerSettingNotification(
            hwnd,
            ref displayStateGuid,
            Win32Interop.DEVICE_NOTIFY_WINDOW_HANDLE);

        ApplyLayoutAndStyle(_settingsStore.Current, forceAppBarUpdate: true);
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == Win32Interop.WM_HOTKEY && wParam.ToInt32() == HotkeyToggleTaskbarId)
        {
            _taskbarGuard.ToggleNativeTaskbar();
            handled = true;
        }
        else if (_taskbarCreatedMsg != 0 && msg == (int)_taskbarCreatedMsg)
        {
            // explorer.exe restarted: re-hide native taskbar (if configured), re-register AppBar, and reapply work area
            _appBar.ResetAfterExplorerRestart();
            _lastAppBarActive = false;
            _lastAppBarHeightPx = -1;
            _logger.Info(nameof(TopBarWindow), "Explorer restarted (TaskbarCreated) — re-syncing AppBar and taskbar state.");
            Dispatcher.BeginInvoke(() =>
            {
                if (_isClosed) return;
                _taskbarGuard.ResyncAfterExplorerRestart();
                ApplyLayoutAndStyle(_settingsStore.Current, forceAppBarUpdate: true);
                StartPostWakeSettleSweep();
            });
            handled = true;
        }
        else if (_appBar.CallbackMessageId != 0 &&
                 msg == (int)_appBar.CallbackMessageId &&
                 wParam.ToInt32() == 1) // ABN_POSCHANGED
        {
            if (!_isFullscreenHidden && _taskbarGuard.IsNativeTaskbarHidden)
                ScheduleDebouncedWorkAreaReapply();
        }
        else if (msg == (int)Win32Interop.WM_SETTINGCHANGE &&
                 wParam == (nint)Win32Interop.SPI_SETWORKAREA)
        {
            // Cove's own SPI_SETWORKAREA omits SPIF_SENDCHANGE, so any broadcast here came
            // from Explorer or another AppBar resetting the work area (e.g. after sleep/wake).
            if (!_isFullscreenHidden && _taskbarGuard.IsNativeTaskbarHidden)
                ScheduleDebouncedWorkAreaReapply();
        }
        else if (msg == (int)Win32Interop.WM_DISPLAYCHANGE)
        {
            NotifySystemWakeOrDisplayChange("WM_DISPLAYCHANGE");
        }
        else if (msg == (int)Win32Interop.WM_POWERBROADCAST)
        {
            int powerEvent = wParam.ToInt32();
            if (powerEvent == Win32Interop.PBT_APMRESUMEAUTOMATIC ||
                powerEvent == Win32Interop.PBT_APMRESUMESUSPEND)
            {
                NotifySystemWakeOrDisplayChange("WM_POWERBROADCAST");
            }
            else if (powerEvent == Win32Interop.PBT_POWERSETTINGCHANGE &&
                     Win32Interop.TryReadPowerSettingDword(lParam, out var guid, out int displayState) &&
                     guid == Win32Interop.GUID_CONSOLE_DISPLAY_STATE)
            {
                int priorState = _lastConsoleDisplayState;
                _lastConsoleDisplayState = displayState;
                // Trigger wake recovery only when returning to Display On (1) from Off (0) or Dimmed (2),
                // ignoring the initial state broadcast emitted upon RegisterPowerSettingNotification.
                if (displayState == 1 && priorState is 0 or 2)
                    NotifySystemWakeOrDisplayChange("DisplayOn");
            }
        }
        return 0;
    }

    private void ScheduleDebouncedWorkAreaReapply()
    {
        if (_isClosed || _isFullscreenHidden || !_taskbarGuard.IsNativeTaskbarHidden)
            return;

        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(ScheduleDebouncedWorkAreaReapply);
            return;
        }

        if (_workAreaDebounceTimer is null)
        {
            _workAreaDebounceTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(WorkAreaRecoveryGuard.DefaultDebounceMs)
            };
            _workAreaDebounceTimer.Tick += OnWorkAreaDebounceTick;
        }

        // Trailing debounce: wait until Explorer's burst settles, then re-expand once.
        _workAreaDebounceTimer.Stop();
        _workAreaDebounceTimer.Start();
    }

    private void OnWorkAreaDebounceTick(object? sender, EventArgs e)
    {
        _workAreaDebounceTimer?.Stop();
        if (_isClosed || _isFullscreenHidden || !_taskbarGuard.IsNativeTaskbarHidden)
            return;

        if (!_workAreaRecoveryGuard.TryConsume(Environment.TickCount64))
        {
            _logger.Warn(nameof(TopBarWindow), "Work-area reapply burst guard active; skipping rapid repeat.");
            return;
        }

        _taskbarGuard.ReapplyWorkAreaIfHidden(refreshClippedMaximized: true);
    }

    public void NotifySystemWakeOrDisplayChange(string reason)
    {
        if (_isClosed) return;

        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => NotifySystemWakeOrDisplayChange(reason));
            return;
        }

        _logger.Info(nameof(TopBarWindow), $"System wake/display sync triggered ({reason}).");
        _workAreaRecoveryGuard.Reset();
        ScheduleLayout(forceAppBarUpdate: true);
        StartPostWakeSettleSweep();
    }

    private void StartPostWakeSettleSweep()
    {
        _wakeSettleCts?.Cancel();
        _wakeSettleCts?.Dispose();

        if (_isClosed || !_taskbarGuard.IsNativeTaskbarHidden)
        {
            _wakeSettleCts = null;
            return;
        }

        var cts = new CancellationTokenSource();
        _wakeSettleCts = cts;
        _ = RunPostWakeSettleSweepAsync(cts.Token);
    }

    private async Task RunPostWakeSettleSweepAsync(CancellationToken ct)
    {
        int elapsedMs = 0;
        foreach (int checkpointMs in WorkAreaRecoveryGuard.PostWakeCheckpointsMs)
        {
            int delayMs = Math.Max(0, checkpointMs - elapsedMs);
            elapsedMs = checkpointMs;
            try
            {
                await Task.Delay(delayMs, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (ct.IsCancellationRequested || _isClosed || _isFullscreenHidden || !_taskbarGuard.IsNativeTaskbarHidden)
                return;

            _taskbarGuard.ReapplyWorkAreaIfHidden(refreshClippedMaximized: true);
        }
    }

    public async Task MountAndStartWidgetsAsync(CancellationToken ct)
    {
        var settings = _settingsStore.Current;
        _leftZone.Children.Clear();
        _centerZone.Children.Clear();
        _rightZone.Children.Clear();

        var ordered = _widgets.OrderBy(w => w.Order).ToList();
        var startTasks = new List<Task>(ordered.Count);

        foreach (var widget in ordered)
        {
            try
            {
                if (widget.CreateView() is UIElement view)
                {
                    var targetZone = widget.Zone switch
                    {
                        TopBarZone.Left => _leftZone,
                        TopBarZone.Center => _centerZone,
                        _ => _rightZone
                    };
                    var slot = new Border
                    {
                        Child = view,
                        Margin = new Thickness(1, 0, 1, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                        Visibility = IsWidgetSlotVisible(settings, widget.Id) ? Visibility.Visible : Visibility.Collapsed
                    };
                    _mountedSlots[widget.Id] = slot;
                    targetZone.Children.Add(slot);
                }

                startTasks.Add(StartWidgetIsolatedAsync(widget, ct));
            }
            catch (Exception ex)
            {
                // Strict module isolation: one failing widget degrades safely without killing the shell
                _logger.Error(nameof(TopBarWindow), $"Widget '{widget.Id}' failed to create view", ex);
            }
        }

        await Task.WhenAll(startTasks);

        _widgetsMounted = true;
        ApplyLayoutAndStyle(_settingsStore.Current, forceAppBarUpdate: false);
    }

    private async Task StartWidgetIsolatedAsync(ITopBarWidget widget, CancellationToken ct)
    {
        try
        {
            await widget.StartAsync(ct);
        }
        catch (Exception ex)
        {
            // Strict module isolation: one failing widget degrades safely without killing the shell
            _logger.Error(nameof(TopBarWindow), $"Widget '{widget.Id}' failed to start", ex);
        }
    }

    public void SetFullscreenHidden(bool hidden)
    {
        _isFullscreenHidden = hidden;
        Dispatcher.BeginInvoke(() =>
        {
            if (!_settingsStore.Current.TopBar.HideOnFullscreen)
                return;

            if (hidden)
                Hide();
            else
            {
                Show();
                ApplyLayoutAndStyle(_settingsStore.Current, forceAppBarUpdate: true);
            }
        });
    }

    public void ReapplyLayout() => ScheduleLayout(forceAppBarUpdate: true);

    private void OnSettingsChanged(object? sender, ShellSettings settings) => ScheduleLayout(forceAppBarUpdate: false);

    private static bool IsWidgetSlotVisible(ShellSettings settings, string widgetId)
    {
        if (string.Equals(widgetId, "telemetry", StringComparison.OrdinalIgnoreCase))
        {
            bool explicitEnabled = settings.EnabledWidgets.TryGetValue(widgetId, out bool e) && e;
            return settings.TopBar.ShowLiveTelemetry || explicitEnabled;
        }
        if (string.Equals(widgetId, "ai-usage", StringComparison.OrdinalIgnoreCase))
        {
            bool explicitEnabled = settings.EnabledWidgets.TryGetValue(widgetId, out bool e) && e;
            return settings.AiUsage.Enabled || explicitEnabled;
        }
        return settings.IsWidgetEnabled(widgetId);
    }

    private void ApplyLayoutAndStyle(ShellSettings settings, bool forceAppBarUpdate)
    {
        if (_isClosed) return;

        foreach (var kv in _mountedSlots)
        {
            kv.Value.Visibility = IsWidgetSlotVisible(settings, kv.Key) ? Visibility.Visible : Visibility.Collapsed;
        }

        if (!settings.TopBar.HideOnFullscreen && _isFullscreenHidden && !IsVisible)
            Show();

        var mon = WindowEffectsBridge.Current?.GetPrimaryMonitor();
        double dpiScale = mon is not null ? Math.Max(0.5, mon.DpiScale) : 1.0;
        double screenLeftDip = mon is not null ? mon.BoundsPx.Left / dpiScale : 0;
        double screenTopDip = mon is not null ? mon.BoundsPx.Top / dpiScale : 0;
        double screenWidthDip = mon is not null ? mon.BoundsPx.Width / dpiScale : SystemParameters.PrimaryScreenWidth;

        var bar = settings.TopBar;
        int heightDip = Math.Clamp(bar.HeightPx, 26, 48);
        int edgePad = Math.Clamp(bar.HorizontalPaddingPx, 2, 24);
        int topMargin = bar.Style == TopBarVisualStyle.FloatingIslands ? Math.Clamp(bar.TopMarginPx, 2, 12) : 0;
        double islandCr = Math.Clamp(bar.IslandCornerRadiusPx, 6, 18);

        bool isIslands = bar.Style == TopBarVisualStyle.FloatingIslands;
        bool isBare = bar.Style == TopBarVisualStyle.BareTransparent;
        bool isLight = AdaptiveThemeManager.IsCurrentlyLight;

        Left = screenLeftDip;
        Top = screenTopDip;
        Width = screenWidthDip;
        Height = isIslands ? heightDip + topMargin + IslandShadowAllowance : heightDip;

        _layoutGrid.Height = heightDip;
        _layoutGrid.Margin = new Thickness(edgePad, topMargin, edgePad, 0);

        if (isIslands)
        {
            _railBackground.Visibility = Visibility.Collapsed;
            _railSheen.Visibility = Visibility.Collapsed;
            _bottomSpecularLine.Visibility = Visibility.Collapsed;

            ApplyIslandChrome(_leftIsland, _leftShadow, _leftGlass, _leftGrain, _leftSheen, _leftRim, _leftZone, enabled: true, islandCr, heightDip - 2, isLight);
            ApplyIslandChrome(_rightIsland, _rightShadow, _rightGlass, _rightGrain, _rightSheen, _rightRim, _rightZone, enabled: true, islandCr, heightDip - 2, isLight);
        }
        else if (isBare)
        {
            _railBackground.Visibility = Visibility.Collapsed;
            _railSheen.Visibility = Visibility.Collapsed;
            _bottomSpecularLine.Visibility = Visibility.Collapsed;

            ApplyIslandChrome(_leftIsland, _leftShadow, _leftGlass, _leftGrain, _leftSheen, _leftRim, _leftZone, enabled: false, 0, heightDip, isLight, bareReadabilityShadow: true);
            ApplyIslandChrome(_rightIsland, _rightShadow, _rightGlass, _rightGrain, _rightSheen, _rightRim, _rightZone, enabled: false, 0, heightDip, isLight, bareReadabilityShadow: true);
        }
        else // FrostedRail (authentic macOS real-blur menu bar)
        {
            _railBackground.Visibility = Visibility.Visible;
            _railBackground.Height = heightDip;
            _railSheen.Visibility = Visibility.Collapsed; // Zero fake glossy sheen
            _bottomSpecularLine.Visibility = Visibility.Visible;
            _bottomSpecularLine.VerticalAlignment = VerticalAlignment.Bottom;

            ApplyIslandChrome(_leftIsland, _leftShadow, _leftGlass, _leftGrain, _leftSheen, _leftRim, _leftZone, enabled: false, 0, heightDip, isLight, bareReadabilityShadow: false);
            ApplyIslandChrome(_rightIsland, _rightShadow, _rightGlass, _rightGrain, _rightSheen, _rightRim, _rightZone, enabled: false, 0, heightDip, isLight, bareReadabilityShadow: false);
        }

        // Only collapse empty island shells AFTER widgets have actually mounted!
        if (_widgetsMounted)
        {
            bool anyLeft = _leftZone.Children.Cast<UIElement>().Any(c => c.Visibility == Visibility.Visible);
            bool anyRight = _rightZone.Children.Cast<UIElement>().Any(c => c.Visibility == Visibility.Visible);
            _leftIsland.Visibility = anyLeft ? Visibility.Visible : Visibility.Collapsed;
            _rightIsland.Visibility = anyRight ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            _leftIsland.Visibility = Visibility.Visible;
            _rightIsland.Visibility = Visibility.Visible;
        }

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0) return;

        // Only update DWM blur policy when style or theme polarity actually changed
        string blurKey = $"{bar.Style}|{isLight}";
        if (forceAppBarUpdate || !string.Equals(blurKey, _lastBlurKey, StringComparison.Ordinal))
        {
            _lastBlurKey = blurKey;
            if (bar.Style == TopBarVisualStyle.FrostedRail)
            {
                byte tint = isLight ? (byte)242 : (byte)16;
                byte alpha = isLight ? (byte)168 : (byte)152;
                Win32Interop.EnableAcrylicBlur(hwnd, alpha: alpha, r: tint, g: tint, b: (byte)Math.Min(255, tint + 5));
            }
            else
            {
                Win32Interop.DisableBlur(hwnd);
            }
        }

        // Only call SHAppBarMessage / SPI_SETWORKAREA when reserved height or active state actually changes!
        int screenWidthPx = mon is not null ? mon.BoundsPx.Width : (int)Math.Round(screenWidthDip * dpiScale);
        int reservedHeightDip = isIslands ? heightDip + topMargin + 2 : heightDip;
        int barHeightPx = (int)Math.Round(reservedHeightDip * dpiScale);
        bool shouldReserve = bar.ReserveAppBarSpace && !_isFullscreenHidden && !IsTryMode;

        if (forceAppBarUpdate ||
            shouldReserve != _lastAppBarActive ||
            (shouldReserve && (barHeightPx != _lastAppBarHeightPx || screenWidthPx != _lastAppBarWidthPx)))
        {
            _lastAppBarActive = shouldReserve;
            _lastAppBarHeightPx = barHeightPx;
            _lastAppBarWidthPx = screenWidthPx;

            if (shouldReserve)
                _appBar.RegisterTopBar(hwnd, mon?.BoundsPx.Left ?? 0, mon?.BoundsPx.Top ?? 0, screenWidthPx, barHeightPx);
            else
                _appBar.Unregister();

            _taskbarGuard.ReapplyWorkAreaIfHidden();
        }
    }

    private static void ApplyIslandChrome(
        Grid island,
        Border shadowLayer,
        Border glassLayer,
        Border grainLayer,
        Border sheenLayer,
        Border rimLayer,
        StackPanel zoneContent,
        bool enabled,
        double cornerRadius,
        double height,
        bool isLight,
        bool bareReadabilityShadow = false)
    {
        island.Height = height;
        if (enabled)
        {
            var cr = new CornerRadius(cornerRadius);
            shadowLayer.CornerRadius = cr;
            shadowLayer.Visibility = Visibility.Visible;
            shadowLayer.Effect = isLight ? IslandShadowLight : IslandShadowDark;

            glassLayer.Visibility = Visibility.Collapsed;

            grainLayer.CornerRadius = cr;
            grainLayer.Background = GlassNoiseBrush.GetForTheme(isLight);
            grainLayer.Visibility = Visibility.Visible;

            sheenLayer.Visibility = Visibility.Visible;

            rimLayer.CornerRadius = cr;
            rimLayer.Visibility = Visibility.Visible;

            zoneContent.Effect = null;
            zoneContent.Margin = new Thickness(4, 0, 4, 0);
        }
        else
        {
            shadowLayer.Visibility = Visibility.Collapsed;
            glassLayer.Visibility = Visibility.Collapsed;
            grainLayer.Visibility = Visibility.Collapsed;
            sheenLayer.Visibility = Visibility.Collapsed;
            rimLayer.Visibility = Visibility.Collapsed;
            zoneContent.Margin = new Thickness(0);
            zoneContent.Effect = bareReadabilityShadow
                ? (isLight ? BareShadowLight : BareShadowDark)
                : null;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        if (_workAreaDebounceTimer is not null)
        {
            _workAreaDebounceTimer.Stop();
            _workAreaDebounceTimer.Tick -= OnWorkAreaDebounceTick;
            _workAreaDebounceTimer = null;
        }
        _wakeSettleCts?.Cancel();
        _wakeSettleCts?.Dispose();
        _wakeSettleCts = null;

        _settingsStore.SettingsChanged -= OnSettingsChanged;
        AdaptiveThemeManager.ThemeApplied -= OnThemeApplied;
        if (_displayPowerNotifyHandle != 0)
        {
            Win32Interop.UnregisterPowerSettingNotification(_displayPowerNotifyHandle);
            _displayPowerNotifyHandle = 0;
        }
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0)
            Win32Interop.UnregisterHotKey(hwnd, HotkeyToggleTaskbarId);

        _hwndSource?.RemoveHook(WndProc);
        _appBar.Unregister();

        foreach (var w in _widgets)
        {
            try { w.Dispose(); } catch { }
        }
        base.OnClosed(e);
    }
}
