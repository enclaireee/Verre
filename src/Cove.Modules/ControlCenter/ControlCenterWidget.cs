using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.DesignSystem.Controls;

namespace Cove.Modules.ControlCenter;

/// <summary>
/// Authentic macOS Control Center trigger in the Top Bar Right zone (Keep Awake + Wi-Fi +
/// iconic two-toggle Control Center glyph). Opens a refined frosted macOS Control Center flyout:
/// 2x2 active-circle toggles, 24px recessed capsule Display &amp; Sound sliders, and aligned 3-column telemetry.
/// </summary>
public sealed class ControlCenterWidget : ITopBarWidget
{
    private readonly IAudioMixerService _audio;
    private readonly IBrightnessService _brightness;
    private readonly ISystemStatusService _systemStatus;
    private readonly ICaffeineService _caffeine;
    private readonly ISystemTelemetryService _telemetry;
    private readonly ISystemTrayHostService _trayHost;
    private readonly IBitmapIconCache _iconCache;
    private readonly IShellActions _actions;
    private readonly IOsdBus _osd;
    private readonly ISettingsStore _settingsStore;

    private readonly Button _triggerButton;
    private readonly Border _caffeineIconHost;
    private readonly Border _wifiIconHost;
    private ControlCenterFlyout? _flyout;
    private bool _disposed;

    public string Id => "control-center";
    public string DisplayName => "Control Center";
    public TopBarZone Zone => TopBarZone.Right;
    public int Order => 20;

    public ControlCenterWidget(
        IAudioMixerService audio,
        IBrightnessService brightness,
        ISystemStatusService systemStatus,
        ICaffeineService caffeine,
        ISystemTelemetryService telemetry,
        ISystemTrayHostService trayHost,
        IBitmapIconCache iconCache,
        IShellActions actions,
        IOsdBus osd,
        ISettingsStore settingsStore)
    {
        _audio = audio;
        _brightness = brightness;
        _systemStatus = systemStatus;
        _caffeine = caffeine;
        _telemetry = telemetry;
        _trayHost = trayHost;
        _iconCache = iconCache;
        _actions = actions;
        _osd = osd;
        _settingsStore = settingsStore;

        _caffeineIconHost = new Border
        {
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Child = CoveIcons.Create(CoveIcons.Coffee, 13, "AccentBrush")
        };

        _wifiIconHost = new Border
        {
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = CoveIcons.Create(CoveIcons.Wifi, 13.5, "TextPrimaryBrush")
        };

        var ccIcon = CoveIcons.Create(CoveIcons.ControlCenter, 13.5, "TextPrimaryBrush", strokeThickness: 1.55);

        var cluster = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        cluster.Children.Add(_caffeineIconHost);
        cluster.Children.Add(_wifiIconHost);
        cluster.Children.Add(ccIcon);

        _triggerButton = new Button
        {
            Content = cluster,
            Padding = new Thickness(8, 0, 8, 0),
            ToolTip = "Control Center"
        };
        _triggerButton.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
        _triggerButton.Click += (_, _) => ToggleFlyout();
    }

    public object CreateView() => _triggerButton;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _audio.AudioStateChanged += OnAudioChanged;
        _systemStatus.StatusChanged += OnSystemStatusChanged;
        _caffeine.StateChanged += OnCaffeineChanged;

        await _systemStatus.RefreshAsync();

        _triggerButton.Dispatcher.Invoke(() =>
        {
            UpdateSystemIcons(_systemStatus.Current);
            UpdateCaffeineIcon();
        });
    }

    private bool? _lastWifiOn;

    private void OnAudioChanged(object? sender, EventArgs e) =>
        _triggerButton.Dispatcher.BeginInvoke(() =>
        {
            if (!_disposed && _flyout is { IsVisible: true } f)
                f.RefreshAudio();
        });

    private void OnSystemStatusChanged(object? sender, SystemToggleSnapshot snap) =>
        _triggerButton.Dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            UpdateSystemIcons(snap);
            if (_flyout is { IsVisible: true } f)
                f.RefreshToggles(snap);
        });

    private void OnCaffeineChanged(object? sender, EventArgs e) =>
        _triggerButton.Dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            UpdateCaffeineIcon();
            if (_flyout is { IsVisible: true } f)
                f.RefreshCaffeine();
        });

    private void UpdateCaffeineIcon()
    {
        _caffeineIconHost.Visibility = _caffeine.IsActive ? Visibility.Visible : Visibility.Collapsed;
        _caffeineIconHost.ToolTip = $"Keep Awake: {_caffeine.StatusLabel}";
    }

    private void UpdateSystemIcons(SystemToggleSnapshot snap)
    {
        bool wifiOn = !snap.WifiAvailable || snap.WifiEnabled;
        if (_lastWifiOn != wifiOn)
        {
            _lastWifiOn = wifiOn;
            _wifiIconHost.Child = CoveIcons.Create(wifiOn ? CoveIcons.Wifi : CoveIcons.WifiOff, 13.5, wifiOn ? "TextPrimaryBrush" : "TextMutedBrush");
        }
        _wifiIconHost.ToolTip = string.IsNullOrWhiteSpace(snap.WifiSsid)
            ? (wifiOn ? "Wi-Fi" : "Wi-Fi Off")
            : $"Wi-Fi · {snap.WifiSsid}";
    }

    private void ToggleFlyout()
    {
        if (_flyout is { IsVisible: true })
        {
            _flyout.AnimateClose();
            return;
        }

        _flyout?.Close();
        _trayHost.PruneDeadIcons();
        var flyout = new ControlCenterFlyout(_audio, _brightness, _systemStatus, _caffeine, _telemetry, _trayHost, _iconCache, _osd, _settingsStore);
        flyout.Closed += (_, _) => { if (ReferenceEquals(_flyout, flyout)) _flyout = null; };
        _flyout = flyout;

        var (anchorX, bottomY) = FluidFlyoutWindow.GetAnchorPoint(_triggerButton, FlyoutAnchorAlignment.Right);
        flyout.ShowAnchoredBelow(anchorX, bottomY, FlyoutAnchorAlignment.Right);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _audio.AudioStateChanged -= OnAudioChanged;
        _systemStatus.StatusChanged -= OnSystemStatusChanged;
        _caffeine.StateChanged -= OnCaffeineChanged;
        if (_flyout is { } f && !f.Dispatcher.HasShutdownStarted && !f.Dispatcher.HasShutdownFinished)
        {
            try { f.Dispatcher.Invoke(() => { if (f.IsLoaded) f.Close(); }); } catch { }
        }
        _flyout = null;
    }

    private sealed class ControlCenterFlyout : FluidFlyoutWindow
    {
        private readonly IAudioMixerService _audio;
        private readonly IBrightnessService _brightness;
        private readonly ISystemStatusService _systemStatus;
        private readonly ICaffeineService _caffeine;
        private readonly ISystemTelemetryService _telemetry;
        private readonly ISystemTrayHostService _trayHost;
        private readonly IBitmapIconCache _iconCache;
        private readonly IOsdBus _osd;
        private readonly ISettingsStore _settingsStore;

        private readonly ToggleTileRef _wifiTile;
        private readonly ToggleTileRef _btTile;
        private readonly ToggleTileRef _caffeineTile;
        private readonly Slider _briSlider;
        private readonly TextBlock _briPctText;
        private readonly Slider _masterSlider;
        private readonly TextBlock _masterPct;
        private readonly StackPanel _traySection;
        private readonly WrapPanel _trayIconsPanel;
        private readonly TextBlock _cpuVal;
        private readonly TextBlock _ramVal;
        private readonly TextBlock _netVal;
        private readonly DispatcherTimer _telemetryTimer;
        private bool _updatingSliders;
        private bool _trayPinMode;
        private volatile bool _isClosed;
        private int _telemetryInFlight;
        private int _pendingBrightness = -1;
        private int _brightnessWorkerRunning;
        private int _lastRequestedBrightness = -1;

        public ControlCenterFlyout(
            IAudioMixerService audio,
            IBrightnessService brightness,
            ISystemStatusService systemStatus,
            ICaffeineService caffeine,
            ISystemTelemetryService telemetry,
            ISystemTrayHostService trayHost,
            IBitmapIconCache iconCache,
            IOsdBus osd,
            ISettingsStore settingsStore)
        {
            _audio = audio;
            _brightness = brightness;
            _systemStatus = systemStatus;
            _caffeine = caffeine;
            _telemetry = telemetry;
            _trayHost = trayHost;
            _iconCache = iconCache;
            _osd = osd;
            _settingsStore = settingsStore;

            var root = new StackPanel { Width = 304 };

            // 1. Authentic macOS 2x2 Quick Toggle Grid (active circular icon badge, calm glass container)
            var grid = new Grid { Margin = new Thickness(0, 0, 0, 4) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(8) });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            _wifiTile = MakeMacToggle(CoveIcons.Wifi, "Wi-Fi", "On", () => _ = _systemStatus.ToggleWifiAsync());
            _btTile = MakeMacToggle(CoveIcons.Bluetooth, "Bluetooth", "On", () => _ = _systemStatus.ToggleBluetoothAsync());
            _caffeineTile = MakeMacToggle(CoveIcons.Coffee, "Keep Awake", "Off", () => _caffeine.Toggle());
            _caffeineTile.Button.ContextMenu = BuildCaffeineMenu();
            _caffeineTile.Button.ToolTip = "Click to toggle · Right-click for duration";
            var nightTile = MakeMacToggle(CoveIcons.Moon, "Night Light", "Display", () => { AnimateClose(); _systemStatus.OpenWindowsDisplaySettings(); });

            Grid.SetRow(_wifiTile.Button, 0); Grid.SetColumn(_wifiTile.Button, 0);
            Grid.SetRow(_btTile.Button, 0); Grid.SetColumn(_btTile.Button, 2);
            Grid.SetRow(_caffeineTile.Button, 2); Grid.SetColumn(_caffeineTile.Button, 0);
            Grid.SetRow(nightTile.Button, 2); Grid.SetColumn(nightTile.Button, 2);
            grid.Children.Add(_wifiTile.Button);
            grid.Children.Add(_btTile.Button);
            grid.Children.Add(_caffeineTile.Button);
            grid.Children.Add(nightTile.Button);
            root.Children.Add(grid);

            root.Children.Add(CoveUiChrome.MakeHairlineDivider(verticalMargin: 12));

            // 2. Display Brightness (24px recessed macOS capsule slider)
            root.Children.Add(MakeSliderHeader(CoveIcons.Sun, "Display", _brightness.IsSupported ? $"{_brightness.CurrentPercent}%" : "Checking…", out _briPctText));
            _briSlider = new Slider
            {
                Minimum = 0, Maximum = 100,
                Value = _brightness.CurrentPercent,
                IsEnabled = _brightness.IsSupported,
                ToolTip = _brightness.StatusNote,
                Margin = new Thickness(0, 6, 0, 12)
            };
            _briSlider.SetResourceReference(FrameworkElement.StyleProperty, "LiquidCapsuleSliderStyle");
            _briSlider.ValueChanged += (_, e) =>
            {
                if (_updatingSliders || !_brightness.IsSupported) return;
                int val = (int)Math.Round(e.NewValue);
                if (val == _lastRequestedBrightness) return;
                _lastRequestedBrightness = val;
                _briPctText.Text = $"{val}%";
                if (_settingsStore.Current.Osd.Enabled && _settingsStore.Current.Osd.ShowBrightness)
                    _osd.Publish(new OsdNotification(OsdKind.Brightness, "\uE706", $"{val}%", Progress01: val / 100.0, DurationMs: 900));
                EnqueueBrightnessWrite(val);
            };
            root.Children.Add(_briSlider);

            // 3. Master Sound (24px recessed macOS capsule slider)
            root.Children.Add(MakeSliderHeader(CoveIcons.SpeakerHigh, "Sound", $"{Math.Round(_audio.MasterVolume * 100)}%", out _masterPct));
            _masterSlider = new Slider { Minimum = 0, Maximum = 100, Value = _audio.MasterVolume * 100, Margin = new Thickness(0, 6, 0, 4) };
            _masterSlider.SetResourceReference(FrameworkElement.StyleProperty, "LiquidCapsuleSliderStyle");
            _masterSlider.ValueChanged += (_, e) =>
            {
                if (_updatingSliders) return;
                _audio.SetMasterVolume((float)(e.NewValue / 100.0));
                _masterPct.Text = $"{Math.Round(e.NewValue)}%";
            };
            root.Children.Add(_masterSlider);

            // 3b. Hosted Notification-Area (Background Apps) Tray Strip — shown only when apps are present
            _trayIconsPanel = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            var trayHeader = new Grid { Margin = new Thickness(2, 0, 2, 0) };
            trayHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            trayHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var trayTitle = new TextBlock { Text = "In the background", FontSize = 11.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            trayTitle.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
            trayTitle.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            trayHeader.Children.Add(trayTitle);

            var pinToggleText = new TextBlock { Text = "Pin icons", FontSize = 10.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            pinToggleText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
            pinToggleText.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");

            var pinToggle = new Border
            {
                Padding = new Thickness(6, 2, 6, 2),
                CornerRadius = new CornerRadius(5),
                Cursor = Cursors.Hand,
                Child = pinToggleText
            };
            pinToggle.SetResourceReference(Border.BackgroundProperty, "AccentSoftFill");
            pinToggle.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                _trayPinMode = !_trayPinMode;
                pinToggleText.Text = _trayPinMode ? "Done" : "Pin icons";
                RefreshBackgroundTray();
            };
            Grid.SetColumn(pinToggle, 1);
            trayHeader.Children.Add(pinToggle);

            _traySection = new StackPanel { Visibility = Visibility.Collapsed };
            _traySection.Children.Add(CoveUiChrome.MakeHairlineDivider(verticalMargin: 10));
            _traySection.Children.Add(trayHeader);
            _traySection.Children.Add(_trayIconsPanel);
            root.Children.Add(_traySection);

            root.Children.Add(CoveUiChrome.MakeHairlineDivider(verticalMargin: 12));

            // 4. Clean 3-column Tabular On-Demand Telemetry Footer (0% CPU when closed)
            var statsGrid = new Grid();
            statsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            statsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
            statsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            statsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
            statsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var cpuCell = MakeStatCell("CPU", "—", out _cpuVal);
            var ramCell = MakeStatCell("MEMORY", "—", out _ramVal);
            var netCell = MakeStatCell("NETWORK", "—", out _netVal);

            var vDiv1 = new Border { Width = 1, Margin = new Thickness(0, 4, 0, 4) };
            vDiv1.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
            var vDiv2 = new Border { Width = 1, Margin = new Thickness(0, 4, 0, 4) };
            vDiv2.SetResourceReference(Border.BackgroundProperty, "DividerBrush");

            Grid.SetColumn(cpuCell, 0);
            Grid.SetColumn(vDiv1, 1);
            Grid.SetColumn(ramCell, 2);
            Grid.SetColumn(vDiv2, 3);
            Grid.SetColumn(netCell, 4);
            statsGrid.Children.Add(cpuCell);
            statsGrid.Children.Add(vDiv1);
            statsGrid.Children.Add(ramCell);
            statsGrid.Children.Add(vDiv2);
            statsGrid.Children.Add(netCell);
            root.Children.Add(statsGrid);

            SetFlyoutContent(root, padding: new Thickness(12));

            _telemetryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) };
            _telemetryTimer.Tick += (_, _) => RefreshTelemetry();
            IsVisibleChanged += (_, _) =>
            {
                if (IsVisible) { RefreshTelemetry(); _telemetryTimer.Start(); }
                else _telemetryTimer.Stop();
            };

            RefreshToggles(_systemStatus.Current);
            RefreshCaffeine();
            RefreshAudio();
            RefreshBackgroundTray();
            _ = RefreshBrightnessAsync();
        }

        private void RefreshBackgroundTray()
        {
            _trayIconsPanel.Children.Clear();
            if (!_settingsStore.Current.TopBar.EnableSystemTrayHost)
            {
                _traySection.Visibility = Visibility.Collapsed;
                return;
            }

            var icons = _trayHost.GetIcons();
            if (icons.Count == 0)
            {
                _traySection.Visibility = Visibility.Collapsed;
                return;
            }

            _traySection.Visibility = Visibility.Visible;
            var pinned = new HashSet<string>(_settingsStore.Current.TopBar.PinnedTrayIcons, StringComparer.OrdinalIgnoreCase);

            foreach (var icon in icons)
            {
                bool isPinned = pinned.Contains(icon.Key);
                var tile = new Border
                {
                    Width = 32,
                    Height = 32,
                    Margin = new Thickness(0, 0, 5, 5),
                    CornerRadius = new CornerRadius(6),
                    BorderThickness = new Thickness(1),
                    Cursor = Cursors.Hand,
                    ToolTip = isPinned ? $"{icon.Tooltip} (Pinned to top bar)" : icon.Tooltip,
                    Child = BuildTrayIconVisual(icon, 16)
                };
                tile.SetResourceReference(Border.BackgroundProperty, isPinned && _trayPinMode ? "AccentSoftFill" : "SubtleControlFill");
                tile.SetResourceReference(Border.BorderBrushProperty, isPinned && _trayPinMode ? "AccentBrush" : "DividerBrush");
                tile.MouseEnter += (_, _) => tile.SetResourceReference(Border.BackgroundProperty, "HoverPillFill");
                tile.MouseLeave += (_, _) => tile.SetResourceReference(Border.BackgroundProperty, isPinned && _trayPinMode ? "AccentSoftFill" : "SubtleControlFill");

                tile.MouseLeftButtonUp += (_, e) =>
                {
                    e.Handled = true;
                    if (_trayPinMode)
                    {
                        TogglePinKey(icon.Key);
                        RefreshBackgroundTray();
                        return;
                    }
                    var pt = tile.PointToScreen(e.GetPosition(tile));
                    AnimateClose();
                    _trayHost.SendClick(icon, rightClick: false, doubleClick: e.ClickCount >= 2, (int)pt.X, (int)pt.Y);
                };
                tile.MouseRightButtonUp += (_, e) =>
                {
                    e.Handled = true;
                    if (_trayPinMode || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
                    {
                        TogglePinKey(icon.Key);
                        RefreshBackgroundTray();
                        return;
                    }
                    var pt = tile.PointToScreen(e.GetPosition(tile));
                    AnimateClose();
                    _trayHost.SendClick(icon, rightClick: true, doubleClick: false, (int)pt.X, (int)pt.Y);
                };
                _trayIconsPanel.Children.Add(tile);
            }
        }

        private UIElement BuildTrayIconVisual(HostedTrayIcon icon, double size)
        {
            System.Windows.Media.Imaging.BitmapSource? bmp = BitmapHelper.FromBytes(icon.IconPngBytes, decodePixelWidth: 32);
            if (bmp is null && !string.IsNullOrWhiteSpace(icon.ExecutablePath))
                _iconCache.TryGet(icon.ExecutablePath, icon.OwnerHwnd, decodePx: 32, out bmp);

            if (bmp is not null)
            {
                var img = new Image
                {
                    Source = bmp,
                    Width = size,
                    Height = size,
                    Stretch = Stretch.Uniform,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center
                };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                return img;
            }

            return CoveIcons.Create(CoveIcons.LayoutGrid, size - 1, "TextSecondaryBrush");
        }

        private void TogglePinKey(string key)
        {
            var settings = _settingsStore.Current;
            int idx = settings.TopBar.PinnedTrayIcons.FindIndex(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
                settings.TopBar.PinnedTrayIcons.RemoveAt(idx);
            else
                settings.TopBar.PinnedTrayIcons.Add(key);
            _settingsStore.Save(settings);
        }

        private async Task RefreshBrightnessAsync()
        {
            await _brightness.RefreshAsync().ConfigureAwait(false);
            if (_isClosed) return;
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (_isClosed) return;
                _updatingSliders = true;
                try
                {
                    _briSlider.IsEnabled = _brightness.IsSupported;
                    _briSlider.ToolTip = _brightness.StatusNote;
                    _briSlider.Value = _brightness.CurrentPercent;
                    _lastRequestedBrightness = _brightness.CurrentPercent;
                    _briPctText.Text = _brightness.IsSupported ? $"{_brightness.CurrentPercent}%" : "Unavailable";
                }
                finally { _updatingSliders = false; }
            });
        }

        private void EnqueueBrightnessWrite(int val)
        {
            Volatile.Write(ref _pendingBrightness, val);
            if (Interlocked.CompareExchange(ref _brightnessWorkerRunning, 1, 0) != 0)
                return;

            _ = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        await Task.Delay(50).ConfigureAwait(false);
                        int target = Interlocked.Exchange(ref _pendingBrightness, -1);
                        if (target < 0)
                            break;

                        _brightness.SetBrightness(target);

                        if (Volatile.Read(ref _pendingBrightness) < 0)
                            break;
                    }
                }
                catch { }
                finally
                {
                    Interlocked.Exchange(ref _brightnessWorkerRunning, 0);
                    int remaining = Volatile.Read(ref _pendingBrightness);
                    if (remaining >= 0)
                        EnqueueBrightnessWrite(remaining);
                }
            });
        }

        private ContextMenu BuildCaffeineMenu()
        {
            var menu = new ContextMenu();
            void AddDur(string label, TimeSpan? dur)
            {
                var mi = new MenuItem { Header = label };
                mi.Click += (_, _) => { if (dur == TimeSpan.Zero) _caffeine.Disable(); else _caffeine.SetDuration(dur); };
                menu.Items.Add(mi);
            }
            AddDur("Keep Awake Indefinitely", null);
            AddDur("Keep Awake for 30 min", TimeSpan.FromMinutes(30));
            AddDur("Keep Awake for 1 hour", TimeSpan.FromHours(1));
            AddDur("Keep Awake for 2 hours", TimeSpan.FromHours(2));
            menu.Items.Add(new Separator());
            AddDur("Turn Off", TimeSpan.Zero);
            return menu;
        }

        public void RefreshToggles(SystemToggleSnapshot snap)
        {
            bool wifiOn = snap.WifiAvailable && snap.WifiEnabled;
            ApplyToggleVisual(_wifiTile, wifiOn, wifiOn ? CoveIcons.Wifi : CoveIcons.WifiOff);
            _wifiTile.Subtitle.Text = !wifiOn ? "Off" : string.IsNullOrWhiteSpace(snap.WifiSsid) ? "Connected" : snap.WifiSsid;

            bool btOn = snap.BluetoothAvailable && snap.BluetoothEnabled;
            ApplyToggleVisual(_btTile, btOn, CoveIcons.Bluetooth);
            _btTile.Subtitle.Text = btOn ? "On" : "Off";
        }

        public void RefreshCaffeine()
        {
            ApplyToggleVisual(_caffeineTile, _caffeine.IsActive, CoveIcons.Coffee);
            _caffeineTile.Subtitle.Text = _caffeine.IsActive ? _caffeine.StatusLabel : "Off";
        }

        public void RefreshAudio()
        {
            _updatingSliders = true;
            try
            {
                _masterSlider.Value = _audio.MasterVolume * 100.0;
                _masterPct.Text = $"{Math.Round(_audio.MasterVolume * 100)}%";
            }
            finally { _updatingSliders = false; }
        }

        private void RefreshTelemetry()
        {
            if (_isClosed || Interlocked.CompareExchange(ref _telemetryInFlight, 1, 0) != 0)
                return;

            _ = Task.Run(() =>
            {
                try
                {
                    var snap = _telemetry.Sample();
                    if (_isClosed) return;
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (_isClosed) return;
                        _cpuVal.Text = $"{snap.CpuPercent}%";
                        _ramVal.Text = $"{snap.RamUsedGb:0.0} / {snap.RamTotalGb:0}G";
                        string down = snap.DownloadKbps >= 1024 ? $"{snap.DownloadKbps / 1024.0:0.0}M" : $"{snap.DownloadKbps:0}K";
                        _netVal.Text = $"↓ {down}/s";
                    });
                }
                catch { }
                finally
                {
                    Interlocked.Exchange(ref _telemetryInFlight, 0);
                }
            });
        }

        private static ToggleTileRef MakeMacToggle(string iconPath, string title, string sub, Action onClick)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var badge = new Border
            {
                Width = 28,
                Height = 28,
                CornerRadius = new CornerRadius(14),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Child = CoveIcons.Create(iconPath, 13.5, "TextSecondaryBrush")
            };
            badge.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");

            var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var lbl = new TextBlock { Text = title, FontSize = 12, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
            lbl.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
            lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

            var subBlock = new TextBlock { Text = sub, FontSize = 10.5, Margin = new Thickness(0, 1, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
            subBlock.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
            subBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

            textStack.Children.Add(lbl);
            textStack.Children.Add(subBlock);
            Grid.SetColumn(textStack, 1);

            grid.Children.Add(badge);
            grid.Children.Add(textStack);

            var btn = new Button
            {
                Content = grid,
                Padding = new Thickness(8, 8, 8, 8),
                BorderThickness = new Thickness(1),
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            btn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidRowButtonStyle");
            btn.SetResourceReference(Control.BackgroundProperty, "GlassCardFill");
            btn.SetResourceReference(Control.BorderBrushProperty, "DividerBrush");
            btn.Click += (_, _) => onClick();
            return new ToggleTileRef(btn, badge, subBlock);
        }

        private static void ApplyToggleVisual(ToggleTileRef tile, bool active, string iconPath)
        {
            if (tile.LastActive == active && string.Equals(tile.LastIconPath, iconPath, StringComparison.Ordinal))
                return;
            tile.LastActive = active;
            tile.LastIconPath = iconPath;
            tile.Badge.SetResourceReference(Border.BackgroundProperty, active ? "AccentBrush" : "SubtleControlFill");
            tile.Badge.Child = CoveIcons.Create(iconPath, 13.5, active ? "AccentForegroundBrush" : "TextSecondaryBrush");
        }

        private static Grid MakeSliderHeader(string iconPath, string title, string rightVal, out TextBlock valueText)
        {
            var g = new Grid { Margin = new Thickness(2, 0, 2, 0) };
            var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(CoveIcons.Create(iconPath, 12.5, "TextSecondaryBrush"));
            var lbl = new TextBlock { Text = title, FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new Thickness(6, 0, 0, 0) };
            lbl.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
            lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            left.Children.Add(lbl);

            valueText = new TextBlock { Text = rightVal, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            valueText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
            valueText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            Typography.SetNumeralAlignment(valueText, FontNumeralAlignment.Tabular);

            g.Children.Add(left);
            g.Children.Add(valueText);
            return g;
        }

        private static StackPanel MakeStatCell(string label, string initialValue, out TextBlock valueText)
        {
            var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            var lbl = new TextBlock
            {
                Text = label,
                FontSize = 9.5,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            lbl.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
            lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

            valueText = new TextBlock
            {
                Text = initialValue,
                FontSize = 11.5,
                FontWeight = FontWeights.Medium,
                Margin = new Thickness(0, 2, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            valueText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
            valueText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            Typography.SetNumeralAlignment(valueText, FontNumeralAlignment.Tabular);

            stack.Children.Add(lbl);
            stack.Children.Add(valueText);
            return stack;
        }

        protected override void OnClosed(EventArgs e)
        {
            _isClosed = true;
            _telemetryTimer.Stop();
            base.OnClosed(e);
        }

        private sealed class ToggleTileRef(Button button, Border badge, TextBlock subtitle)
        {
            public Button Button { get; } = button;
            public Border Badge { get; } = badge;
            public TextBlock Subtitle { get; } = subtitle;
            public bool? LastActive { get; set; }
            public string? LastIconPath { get; set; }
        }
    }
}
