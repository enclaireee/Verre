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
/// Authentic macOS Control Center trigger in the Top Bar Right zone (Wi-Fi + Keep Awake indicator +
/// iconic two-toggle Control Center glyph). Opens a clean frosted macOS Control Center flyout:
/// 2x2 Connectivity &amp; Focus toggles, Display Brightness (WMI + DDC/CI), Quick Sound,
/// Quick Super Utilities strip, and live compact system telemetry footer.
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
            Margin = new Thickness(0, 0, 9, 0),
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
            Padding = new Thickness(7, 3, 7, 3),
            ToolTip = "Open Control Center"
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
        _flyout = new ControlCenterFlyout(_audio, _brightness, _systemStatus, _caffeine, _telemetry, _actions, _osd, _settingsStore);

        var pt = _triggerButton.PointToScreen(new Point(_triggerButton.ActualWidth / 2.0, _triggerButton.ActualHeight));
        var src = PresentationSource.FromVisual(_triggerButton);
        double dpiX = src?.CompositionTarget?.TransformFromDevice.M11 ?? 1.0;
        double dpiY = src?.CompositionTarget?.TransformFromDevice.M22 ?? 1.0;

        _flyout.ShowAnchoredBelow(pt.X * dpiX, (pt.Y * dpiY) + 4);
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
        private readonly IShellActions _actions;
        private readonly IOsdBus _osd;
        private readonly ISettingsStore _settingsStore;

        private readonly Button _wifiBtn;
        private readonly TextBlock _wifiSub;
        private readonly Button _btBtn;
        private readonly TextBlock _btSub;
        private readonly Button _caffeineBtn;
        private readonly TextBlock _caffeineSub;
        private readonly Slider _masterSlider;
        private readonly TextBlock _masterPct;
        private readonly TextBlock _telemetryText;
        private readonly DispatcherTimer _telemetryTimer;
        private bool _updatingSliders;

        public ControlCenterFlyout(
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

            var root = new StackPanel { Width = 304 };

            // 1. macOS 2x2 Quick Toggle Grid
            var grid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(6) });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            _wifiBtn = MakeMacToggle(VerreIcons.Wifi, "Wi-Fi", "On", () => _ = _systemStatus.ToggleWifiAsync(), out _wifiSub);
            _btBtn = MakeMacToggle(VerreIcons.Bluetooth, "Bluetooth", "On", () => _ = _systemStatus.ToggleBluetoothAsync(), out _btSub);
            _caffeineBtn = MakeMacToggle(VerreIcons.Coffee, "Keep Awake", "Off", () => _caffeine.Toggle(), out _caffeineSub);
            _caffeineBtn.ContextMenu = BuildCaffeineMenu();
            var nightBtn = MakeMacToggle(VerreIcons.Moon, "Night Light", "Settings", () => { AnimateClose(); _systemStatus.OpenWindowsDisplaySettings(); }, out _);

            Grid.SetRow(_wifiBtn, 0); Grid.SetColumn(_wifiBtn, 0);
            Grid.SetRow(_btBtn, 0); Grid.SetColumn(_btBtn, 2);
            Grid.SetRow(_caffeineBtn, 2); Grid.SetColumn(_caffeineBtn, 0);
            Grid.SetRow(nightBtn, 2); Grid.SetColumn(nightBtn, 2);
            grid.Children.Add(_wifiBtn);
            grid.Children.Add(_btBtn);
            grid.Children.Add(_caffeineBtn);
            grid.Children.Add(nightBtn);
            root.Children.Add(grid);

            root.Children.Add(MakeDivider());

            // 2. Display Brightness
            root.Children.Add(MakeSliderHeader(VerreIcons.Sun, "Display", _brightness.IsSupported ? $"{_brightness.CurrentPercent}%" : "Unavailable", out var briPctText));
            var briSlider = new Slider
            {
                Minimum = 0, Maximum = 100,
                Value = _brightness.CurrentPercent,
                IsEnabled = _brightness.IsSupported,
                ToolTip = _brightness.StatusNote,
                Margin = new Thickness(0, 2, 0, 8)
            };
            briSlider.SetResourceReference(FrameworkElement.StyleProperty, "LiquidSliderStyle");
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

            // 3. Quick Master Sound
            root.Children.Add(MakeSliderHeader(VerreIcons.SpeakerHigh, "Sound", $"{Math.Round(_audio.MasterVolume * 100)}%", out _masterPct));
            _masterSlider = new Slider { Minimum = 0, Maximum = 100, Value = _audio.MasterVolume * 100, Margin = new Thickness(0, 2, 0, 4) };
            _masterSlider.SetResourceReference(FrameworkElement.StyleProperty, "LiquidSliderStyle");
            _masterSlider.ValueChanged += (_, e) =>
            {
                if (_updatingSliders) return;
                _audio.SetMasterVolume((float)(e.NewValue / 100.0));
                _masterPct.Text = $"{Math.Round(e.NewValue)}%";
            };
            root.Children.Add(_masterSlider);

            root.Children.Add(MakeDivider());

            // 4. Quick Utilities Strip (surfaces Verre's hidden power utilities cleanly!)
            var utilRow = new Grid();
            (string Icon, string Tip, Action Run)[] utils =
            [
                (VerreIcons.Search, "Spotlight (Alt+Space)", () => { AnimateClose(); _actions.OpenSpotlight(); }),
                (VerreIcons.Clipboard, "Clipboard (Alt+V)", () => { AnimateClose(); _actions.OpenClipboard(); }),
                (VerreIcons.Note, "Scratchpad (Alt+N)", () => { AnimateClose(); _actions.OpenScratchpad(); }),
                (VerreIcons.ScanText, "Screen OCR (Alt+Shift+O)", () => { AnimateClose(); _actions.StartOcrCapture(); }),
                (VerreIcons.Pipette, "Color Picker (Alt+Shift+C)", () => { AnimateClose(); _actions.StartColorPicker(); })
            ];
            for (int i = 0; i < utils.Length; i++)
            {
                if (i > 0) utilRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5) });
                utilRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var u = utils[i];
                var b = new Button
                {
                    Content = VerreIcons.Create(u.Icon, 14, "TextPrimaryBrush"),
                    Padding = new Thickness(0, 8, 0, 8),
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    ToolTip = u.Tip
                };
                b.SetResourceReference(FrameworkElement.StyleProperty, "LiquidRowButtonStyle");
                b.SetResourceReference(Control.BackgroundProperty, "SubtleControlFill");
                b.Click += (_, _) => u.Run();
                Grid.SetColumn(b, i * 2);
                utilRow.Children.Add(b);
            }
            root.Children.Add(utilRow);

            root.Children.Add(MakeDivider());

            // 5. Compact On-Demand Telemetry Footer (0% CPU when closed)
            _telemetryText = new TextBlock
            {
                Text = "CPU — · RAM — · NET —",
                FontSize = 10.5,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            _telemetryText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            Typography.SetNumeralAlignment(_telemetryText, FontNumeralAlignment.Tabular);
            root.Children.Add(_telemetryText);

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
            ApplyToggleVisual(_wifiBtn, wifiOn);
            _wifiSub.Text = !wifiOn ? "Off" : string.IsNullOrWhiteSpace(snap.WifiSsid) ? "Connected" : snap.WifiSsid;

            bool btOn = snap.BluetoothAvailable && snap.BluetoothEnabled;
            ApplyToggleVisual(_btBtn, btOn);
            _btSub.Text = btOn ? "On" : "Off";
        }

        public void RefreshCaffeine()
        {
            ApplyToggleVisual(_caffeineBtn, _caffeine.IsActive);
            _caffeineSub.Text = _caffeine.IsActive ? _caffeine.StatusLabel : "Off";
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
            string down = snap.DownloadKbps >= 1024 ? $"{snap.DownloadKbps / 1024.0:0.0} MB/s" : $"{snap.DownloadKbps:0} KB/s";
            string up = snap.UploadKbps >= 1024 ? $"{snap.UploadKbps / 1024.0:0.0} MB/s" : $"{snap.UploadKbps:0} KB/s";
            _telemetryText.Text = $"CPU {snap.CpuPercent}%  ·  RAM {snap.RamUsedGb:0.0}/{snap.RamTotalGb:0.0} GB  ·  ↓{down} ↑{up}";
        }

        private static Button MakeMacToggle(string iconPath, string title, string sub, Action onClick, out TextBlock subBlock)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var badge = new Border
            {
                Width = 26,
                Height = 26,
                CornerRadius = new CornerRadius(13),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Child = VerreIcons.Create(iconPath, 13, "TextPrimaryBrush")
            };
            badge.SetResourceReference(Border.BackgroundProperty, "HoverPillFill");

            var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) };
            var lbl = new TextBlock { Text = title, FontSize = 11.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
            lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            subBlock = new TextBlock { Text = sub, FontSize = 10, TextTrimming = TextTrimming.CharacterEllipsis };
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
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            btn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidRowButtonStyle");
            btn.SetResourceReference(Control.BackgroundProperty, "SubtleControlFill");
            btn.Click += (_, _) => onClick();
            return btn;
        }

        private static void ApplyToggleVisual(Button btn, bool active) =>
            btn.SetResourceReference(Control.BackgroundProperty, active ? "AccentSoftFill" : "SubtleControlFill");

        private static Grid MakeSliderHeader(string iconPath, string title, string rightVal, out TextBlock valueText)
        {
            var g = new Grid { Margin = new Thickness(2, 0, 2, 1) };
            var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(VerreIcons.Create(iconPath, 12, "TextSecondaryBrush"));
            var lbl = new TextBlock { Text = title, FontSize = 11.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(6, 0, 0, 0) };
            lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            left.Children.Add(lbl);

            valueText = new TextBlock { Text = rightVal, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            valueText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            Typography.SetNumeralAlignment(valueText, FontNumeralAlignment.Tabular);

            g.Children.Add(left);
            g.Children.Add(valueText);
            return g;
        }

        private static Border MakeDivider()
        {
            var b = new Border { Height = 1, Margin = new Thickness(2, 7, 2, 7) };
            b.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
            return b;
        }
    }
}
