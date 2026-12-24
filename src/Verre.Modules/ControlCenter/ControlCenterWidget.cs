using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using Verre.Core.Config;
using Verre.Core.Contracts;
using Verre.DesignSystem.Controls;

namespace Verre.Modules.ControlCenter;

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
        IShellActions actions,
        IOsdBus osd,
        ISettingsStore settingsStore)
    {
        _audio = audio;
        _brightness = brightness;
        _systemStatus = systemStatus;
        _caffeine = caffeine;
        _telemetry = telemetry;
        _actions = actions;
        _osd = osd;
        _settingsStore = settingsStore;

        _caffeineIconHost = new Border
        {
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Child = VerreIcons.Create(VerreIcons.Coffee, 13, "AccentBrush")
        };

        _wifiIconHost = new Border
        {
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = VerreIcons.Create(VerreIcons.Wifi, 13.5, "TextPrimaryBrush")
        };

        var ccIcon = VerreIcons.Create(VerreIcons.ControlCenter, 13.5, "TextPrimaryBrush", strokeThickness: 1.55);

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

    private void OnAudioChanged(object? sender, EventArgs e) =>
        _triggerButton.Dispatcher.BeginInvoke(() => _flyout?.RefreshAudio());

    private void OnSystemStatusChanged(object? sender, SystemToggleSnapshot snap) =>
        _triggerButton.Dispatcher.BeginInvoke(() =>
        {
            UpdateSystemIcons(snap);
            _flyout?.RefreshToggles(snap);
        });

    private void OnCaffeineChanged(object? sender, EventArgs e) =>
        _triggerButton.Dispatcher.BeginInvoke(() =>
        {
            UpdateCaffeineIcon();
            _flyout?.RefreshCaffeine();
        });

    private void UpdateCaffeineIcon()
    {
        _caffeineIconHost.Visibility = _caffeine.IsActive ? Visibility.Visible : Visibility.Collapsed;
        _caffeineIconHost.ToolTip = $"Keep Awake: {_caffeine.StatusLabel}";
    }

    private void UpdateSystemIcons(SystemToggleSnapshot snap)
    {
        bool wifiOn = !snap.WifiAvailable || snap.WifiEnabled;
        _wifiIconHost.Child = VerreIcons.Create(wifiOn ? VerreIcons.Wifi : VerreIcons.WifiOff, 13.5, wifiOn ? "TextPrimaryBrush" : "TextMutedBrush");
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
        _brightness.Refresh();
        _flyout = new ControlCenterFlyout(_audio, _brightness, _systemStatus, _caffeine, _telemetry, _osd, _settingsStore);

        var (anchorX, bottomY) = FluidFlyoutWindow.GetAnchorPoint(_triggerButton, FlyoutAnchorAlignment.Right);
        _flyout.ShowAnchoredBelow(anchorX, bottomY, FlyoutAnchorAlignment.Right);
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
        private readonly IOsdBus _osd;
        private readonly ISettingsStore _settingsStore;

        private readonly ToggleTileRef _wifiTile;
        private readonly ToggleTileRef _btTile;
        private readonly ToggleTileRef _caffeineTile;
        private readonly Slider _masterSlider;
        private readonly TextBlock _masterPct;
        private readonly TextBlock _cpuVal;
        private readonly TextBlock _ramVal;
        private readonly TextBlock _netVal;
        private readonly DispatcherTimer _telemetryTimer;
        private bool _updatingSliders;

        public ControlCenterFlyout(
            IAudioMixerService audio,
            IBrightnessService brightness,
            ISystemStatusService systemStatus,
            ICaffeineService caffeine,
            ISystemTelemetryService telemetry,
            IOsdBus osd,
            ISettingsStore settingsStore)
        {
            _audio = audio;
            _brightness = brightness;
            _systemStatus = systemStatus;
            _caffeine = caffeine;
            _telemetry = telemetry;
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

            _wifiTile = MakeMacToggle(VerreIcons.Wifi, "Wi-Fi", "On", () => _ = _systemStatus.ToggleWifiAsync());
            _btTile = MakeMacToggle(VerreIcons.Bluetooth, "Bluetooth", "On", () => _ = _systemStatus.ToggleBluetoothAsync());
            _caffeineTile = MakeMacToggle(VerreIcons.Coffee, "Keep Awake", "Off", () => _caffeine.Toggle());
            _caffeineTile.Button.ContextMenu = BuildCaffeineMenu();
            _caffeineTile.Button.ToolTip = "Click to toggle · Right-click for duration";
            var nightTile = MakeMacToggle(VerreIcons.Moon, "Night Light", "Display", () => { AnimateClose(); _systemStatus.OpenWindowsDisplaySettings(); });

            Grid.SetRow(_wifiTile.Button, 0); Grid.SetColumn(_wifiTile.Button, 0);
            Grid.SetRow(_btTile.Button, 0); Grid.SetColumn(_btTile.Button, 2);
            Grid.SetRow(_caffeineTile.Button, 2); Grid.SetColumn(_caffeineTile.Button, 0);
            Grid.SetRow(nightTile.Button, 2); Grid.SetColumn(nightTile.Button, 2);
            grid.Children.Add(_wifiTile.Button);
            grid.Children.Add(_btTile.Button);
            grid.Children.Add(_caffeineTile.Button);
            grid.Children.Add(nightTile.Button);
            root.Children.Add(grid);

            root.Children.Add(VerreUiChrome.MakeHairlineDivider(verticalMargin: 12));

            // 2. Display Brightness (24px recessed macOS capsule slider)
            root.Children.Add(MakeSliderHeader(VerreIcons.Sun, "Display", _brightness.IsSupported ? $"{_brightness.CurrentPercent}%" : "Unavailable", out var briPctText));
            var briSlider = new Slider
            {
                Minimum = 0, Maximum = 100,
                Value = _brightness.CurrentPercent,
                IsEnabled = _brightness.IsSupported,
                ToolTip = _brightness.StatusNote,
                Margin = new Thickness(0, 6, 0, 12)
            };
            briSlider.SetResourceReference(FrameworkElement.StyleProperty, "LiquidCapsuleSliderStyle");
            briSlider.ValueChanged += (_, e) =>
            {
                if (!_brightness.IsSupported) return;
                int val = (int)Math.Round(e.NewValue);
                briPctText.Text = $"{val}%";
                _brightness.SetBrightness(val);
                if (_settingsStore.Current.Osd.Enabled && _settingsStore.Current.Osd.ShowBrightness)
                    _osd.Publish(new OsdNotification(OsdKind.Brightness, "\uE706", $"{val}%", Progress01: val / 100.0, DurationMs: 900));
            };
            root.Children.Add(briSlider);

            // 3. Master Sound (24px recessed macOS capsule slider)
            root.Children.Add(MakeSliderHeader(VerreIcons.SpeakerHigh, "Sound", $"{Math.Round(_audio.MasterVolume * 100)}%", out _masterPct));
            _masterSlider = new Slider { Minimum = 0, Maximum = 100, Value = _audio.MasterVolume * 100, Margin = new Thickness(0, 6, 0, 4) };
            _masterSlider.SetResourceReference(FrameworkElement.StyleProperty, "LiquidCapsuleSliderStyle");
            _masterSlider.ValueChanged += (_, e) =>
            {
                if (_updatingSliders) return;
                _audio.SetMasterVolume((float)(e.NewValue / 100.0));
                _masterPct.Text = $"{Math.Round(e.NewValue)}%";
            };
            root.Children.Add(_masterSlider);

            root.Children.Add(VerreUiChrome.MakeHairlineDivider(verticalMargin: 12));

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
            ApplyToggleVisual(_wifiTile, wifiOn, wifiOn ? VerreIcons.Wifi : VerreIcons.WifiOff);
            _wifiTile.Subtitle.Text = !wifiOn ? "Off" : string.IsNullOrWhiteSpace(snap.WifiSsid) ? "Connected" : snap.WifiSsid;

            bool btOn = snap.BluetoothAvailable && snap.BluetoothEnabled;
            ApplyToggleVisual(_btTile, btOn, VerreIcons.Bluetooth);
            _btTile.Subtitle.Text = btOn ? "On" : "Off";
        }

        public void RefreshCaffeine()
        {
            ApplyToggleVisual(_caffeineTile, _caffeine.IsActive, VerreIcons.Coffee);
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
            var snap = _telemetry.Sample();
            _cpuVal.Text = $"{snap.CpuPercent}%";
            _ramVal.Text = $"{snap.RamUsedGb:0.0} / {snap.RamTotalGb:0}G";
            string down = snap.DownloadKbps >= 1024 ? $"{snap.DownloadKbps / 1024.0:0.0}M" : $"{snap.DownloadKbps:0}K";
            _netVal.Text = $"↓ {down}/s";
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
                Child = VerreIcons.Create(iconPath, 13.5, "TextSecondaryBrush")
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
            tile.Badge.SetResourceReference(Border.BackgroundProperty, active ? "AccentBrush" : "SubtleControlFill");
            tile.Badge.Child = VerreIcons.Create(iconPath, 13.5, active ? "AccentForegroundBrush" : "TextSecondaryBrush");
        }

        private static Grid MakeSliderHeader(string iconPath, string title, string rightVal, out TextBlock valueText)
        {
            var g = new Grid { Margin = new Thickness(2, 0, 2, 0) };
            var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(VerreIcons.Create(iconPath, 12.5, "TextSecondaryBrush"));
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

        private sealed record ToggleTileRef(Button Button, Border Badge, TextBlock Subtitle);
    }
}
