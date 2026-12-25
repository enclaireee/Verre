using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.DesignSystem.Controls;

namespace Cove.Modules.Battery;

/// <summary>
/// Authentic macOS-style vector battery indicator in the Top Bar Right zone.
/// Auto-hides cleanly on desktop PCs without a battery.
/// Click opens Power &amp; Battery flyout: remaining time, Windows Power Mode segmented switcher, and Keep Awake timer.
/// </summary>
public sealed class BatteryWidget : ITopBarWidget
{
    private readonly ISystemStatusService _systemStatus;
    private readonly ICaffeineService _caffeine;
    private readonly ISettingsStore _settingsStore;

    private readonly Button _triggerButton;
    private readonly Border _batteryFill;
    private readonly UIElement _chargingBolt;
    private readonly TextBlock _percentText;
    private BatteryFlyout? _flyout;
    private bool _disposed;

    public string Id => "battery-status";
    public string DisplayName => "Battery & Power Mode";
    public TopBarZone Zone => TopBarZone.Right;
    public int Order => 15;

    public BatteryWidget(ISystemStatusService systemStatus, ICaffeineService caffeine, ISettingsStore settingsStore)
    {
        _systemStatus = systemStatus;
        _caffeine = caffeine;
        _settingsStore = settingsStore;

        var visual = CoveIcons.CreateBatteryVisual(out _batteryFill, out _chargingBolt);
        _percentText = new TextBlock
        {
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        _percentText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _percentText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        Typography.SetNumeralAlignment(_percentText, FontNumeralAlignment.Tabular);

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(visual);
        row.Children.Add(_percentText);

        _triggerButton = new Button
        {
            Content = row,
            Padding = new Thickness(8, 0, 8, 0),
            Visibility = Visibility.Collapsed
        };
        _triggerButton.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
        _triggerButton.Click += (_, _) => ToggleFlyout();
    }

    public object CreateView() => _triggerButton;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _systemStatus.StatusChanged += OnStatusChanged;
        _settingsStore.SettingsChanged += OnSettingsChanged;
        await _systemStatus.RefreshAsync();
        _triggerButton.Dispatcher.Invoke(() => UpdateUi(_systemStatus.Current));
    }

    private void OnStatusChanged(object? sender, SystemToggleSnapshot snap) =>
        _triggerButton.Dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            UpdateUi(snap);
            if (_flyout is { IsVisible: true } f)
                f.Refresh(snap);
        });

    private void OnSettingsChanged(object? sender, ShellSettings settings) =>
        _triggerButton.Dispatcher.BeginInvoke(() => { if (!_disposed) UpdateUi(_systemStatus.Current); });

    private void UpdateUi(SystemToggleSnapshot snap)
    {
        if (!snap.BatteryPresent)
        {
            _triggerButton.Visibility = Visibility.Collapsed;
            return;
        }

        _triggerButton.Visibility = Visibility.Visible;
        bool showPct = _settingsStore.Current.TopBar.ShowBatteryPercent;
        _percentText.Visibility = showPct ? Visibility.Visible : Visibility.Collapsed;
        _percentText.Text = $"{snap.BatteryPercent}%";

        _batteryFill.Width = Math.Max(2.0, (Math.Clamp(snap.BatteryPercent, 0, 100) / 100.0) * 16.0);
        _chargingBolt.Visibility = snap.IsCharging ? Visibility.Visible : Visibility.Collapsed;

        string fillKey = snap.IsCharging ? "StateSuccessBrush"
            : snap.BatteryPercent <= 18 ? "StateDangerBrush"
            : "TextPrimaryBrush";
        _batteryFill.SetResourceReference(Border.BackgroundProperty, fillKey);

        string eta = FormatEta(snap.BatterySecondsRemaining, snap.IsCharging);
        _triggerButton.ToolTip = string.IsNullOrEmpty(eta)
            ? $"Battery: {snap.BatteryPercent}%{(snap.IsCharging ? " (Charging)" : "")}"
            : $"Battery: {snap.BatteryPercent}% · {eta}";
    }

    private static string FormatEta(int seconds, bool charging)
    {
        if (charging) return "Power Adapter";
        if (seconds <= 0 || seconds > 86400 * 3) return string.Empty;
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1 ? $"{(int)ts.TotalHours}h {ts.Minutes:D2}m remaining" : $"{Math.Max(1, ts.Minutes)}m remaining";
    }

    private void ToggleFlyout()
    {
        if (_flyout is { IsVisible: true })
        {
            _flyout.AnimateClose();
            return;
        }

        _flyout?.Close();
        var flyout = new BatteryFlyout(_systemStatus, _caffeine);
        flyout.Closed += (_, _) => { if (ReferenceEquals(_flyout, flyout)) _flyout = null; };
        _flyout = flyout;

        var (anchorX, bottomY) = FluidFlyoutWindow.GetAnchorPoint(_triggerButton, FlyoutAnchorAlignment.Center);
        flyout.ShowAnchoredBelow(anchorX, bottomY, FlyoutAnchorAlignment.Center);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _systemStatus.StatusChanged -= OnStatusChanged;
        _settingsStore.SettingsChanged -= OnSettingsChanged;
        if (_flyout is { } f && !f.Dispatcher.HasShutdownStarted && !f.Dispatcher.HasShutdownFinished)
        {
            try { f.Dispatcher.Invoke(() => { if (f.IsLoaded) f.Close(); }); } catch { }
        }
        _flyout = null;
    }

    private sealed class BatteryFlyout : FluidFlyoutWindow
    {
        private readonly ISystemStatusService _systemStatus;
        private readonly ICaffeineService _caffeine;

        private readonly TextBlock _pctBig;
        private readonly TextBlock _subtitle;
        private readonly ColumnDefinition _barFillCol;
        private readonly ColumnDefinition _barRestCol;
        private readonly Border _barFill;
        private readonly Dictionary<WindowsPowerMode, Button> _modeBtns = new();
        private readonly Dictionary<string, Button> _awakeBtns = new();
        private readonly TextBlock _awakeStatus;
        private string _selectedAwakeKey;

        public BatteryFlyout(ISystemStatusService systemStatus, ICaffeineService caffeine)
        {
            _systemStatus = systemStatus;
            _caffeine = caffeine;
            _selectedAwakeKey = caffeine.IsActive ? "inf" : "off";

            var root = new StackPanel { Width = 284 };

            var headerGrid = new Grid { Margin = new Thickness(2, 0, 2, 4) };
            var lbl = new TextBlock { Text = "Battery", FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            lbl.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
            lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

            _pctBig = new TextBlock { Text = "100%", FontSize = 20, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Right };
            _pctBig.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
            _pctBig.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            Typography.SetNumeralAlignment(_pctBig, FontNumeralAlignment.Tabular);
            headerGrid.Children.Add(lbl);
            headerGrid.Children.Add(_pctBig);
            root.Children.Add(headerGrid);

            _subtitle = new TextBlock { Text = "Power Source: Battery", FontSize = 11.5, Margin = new Thickness(2, 0, 2, 8) };
            _subtitle.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            root.Children.Add(_subtitle);

            // Responsive charge progress bar
            var barTrackGrid = new Grid();
            _barFillCol = new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) };
            _barRestCol = new ColumnDefinition { Width = new GridLength(0, GridUnitType.Star) };
            barTrackGrid.ColumnDefinitions.Add(_barFillCol);
            barTrackGrid.ColumnDefinitions.Add(_barRestCol);
            _barFill = new Border { Height = 4, CornerRadius = new CornerRadius(2) };
            _barFill.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
            barTrackGrid.Children.Add(_barFill);

            var barTrack = new Border { Height = 4, CornerRadius = new CornerRadius(2), Margin = new Thickness(2, 0, 2, 4), Child = barTrackGrid };
            barTrack.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");
            root.Children.Add(barTrack);

            root.Children.Add(CoveUiChrome.MakeHairlineDivider(verticalMargin: 10));

            root.Children.Add(CoveUiChrome.MakeSectionLabel("Power Mode", new Thickness(2, 0, 2, 6)));

            // Concentric segmented Power Mode switcher (full "Performance" fits cleanly!)
            var modeGrid = new Grid();
            modeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            modeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2) });
            modeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            modeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2) });
            modeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var bEff = MakeModeBtn("Efficiency", WindowsPowerMode.Efficiency);
            var bBal = MakeModeBtn("Balanced", WindowsPowerMode.Balanced);
            var bPerf = MakeModeBtn("Performance", WindowsPowerMode.Performance);
            Grid.SetColumn(bEff, 0);
            Grid.SetColumn(bBal, 2);
            Grid.SetColumn(bPerf, 4);
            modeGrid.Children.Add(bEff);
            modeGrid.Children.Add(bBal);
            modeGrid.Children.Add(bPerf);

            var modeTrack = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(2),
                BorderThickness = new Thickness(1),
                Child = modeGrid
            };
            modeTrack.SetResourceReference(Border.BackgroundProperty, "GlassCardFill");
            modeTrack.SetResourceReference(Border.BorderBrushProperty, "DividerBrush");
            root.Children.Add(modeTrack);

            root.Children.Add(CoveUiChrome.MakeHairlineDivider(verticalMargin: 10));

            var awakeHeader = new Grid { Margin = new Thickness(2, 0, 2, 6) };
            var awakeLbl = new TextBlock { Text = "Keep Awake", FontSize = 11, FontWeight = FontWeights.SemiBold };
            awakeLbl.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            _awakeStatus = new TextBlock { Text = _caffeine.StatusLabel, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Right };
            _awakeStatus.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
            awakeHeader.Children.Add(awakeLbl);
            awakeHeader.Children.Add(_awakeStatus);
            root.Children.Add(awakeHeader);

            var awakeGrid = new Grid();
            for (int i = 0; i < 4; i++)
            {
                if (i > 0) awakeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2) });
                awakeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            }

            void AddAwake(string key, string txt, int col, Action act)
            {
                var b = new Button
                {
                    Content = txt,
                    FontSize = 11.5,
                    Padding = new Thickness(4, 5, 4, 5),
                    BorderThickness = new Thickness(1),
                    BorderBrush = Brushes.Transparent,
                    HorizontalContentAlignment = HorizontalAlignment.Center
                };
                b.SetResourceReference(FrameworkElement.StyleProperty, "LiquidRowButtonStyle");
                b.Click += (_, _) =>
                {
                    _selectedAwakeKey = key;
                    act();
                    UpdateAwakeHighlights();
                };
                _awakeBtns[key] = b;
                Grid.SetColumn(b, col * 2);
                awakeGrid.Children.Add(b);
            }

            AddAwake("off", "Off", 0, () => _caffeine.Disable());
            AddAwake("30m", "30m", 1, () => _caffeine.SetDuration(TimeSpan.FromMinutes(30)));
            AddAwake("1h", "1h", 2, () => _caffeine.SetDuration(TimeSpan.FromHours(1)));
            AddAwake("inf", "∞", 3, () => _caffeine.SetDuration(null));

            var awakeTrack = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(2),
                BorderThickness = new Thickness(1),
                Child = awakeGrid
            };
            awakeTrack.SetResourceReference(Border.BackgroundProperty, "GlassCardFill");
            awakeTrack.SetResourceReference(Border.BorderBrushProperty, "DividerBrush");
            root.Children.Add(awakeTrack);

            SetFlyoutContent(root, padding: new Thickness(12));
            Refresh(_systemStatus.Current);
        }

        private Button MakeModeBtn(string label, WindowsPowerMode mode)
        {
            var btn = new Button
            {
                Content = label,
                FontSize = 11,
                FontWeight = FontWeights.Medium,
                Padding = new Thickness(4, 6, 4, 6),
                BorderThickness = new Thickness(1),
                BorderBrush = Brushes.Transparent,
                HorizontalContentAlignment = HorizontalAlignment.Center
            };
            btn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidRowButtonStyle");
            btn.Click += (_, _) =>
            {
                _systemStatus.SetPowerMode(mode);
                Refresh(_systemStatus.Current);
            };
            _modeBtns[mode] = btn;
            return btn;
        }

        public void Refresh(SystemToggleSnapshot snap)
        {
            _pctBig.Text = $"{snap.BatteryPercent}%";
            double frac = Math.Clamp(snap.BatteryPercent / 100.0, 0.02, 1.0);
            _barFillCol.Width = new GridLength(frac, GridUnitType.Star);
            _barRestCol.Width = new GridLength(Math.Max(0.0, 1.0 - frac), GridUnitType.Star);
            _barFill.SetResourceReference(Border.BackgroundProperty,
                snap.IsCharging ? "StateSuccessBrush" : snap.BatteryPercent <= 18 ? "StateDangerBrush" : "AccentBrush");

            string eta = FormatEta(snap.BatterySecondsRemaining, snap.IsCharging);
            _subtitle.Text = snap.IsCharging
                ? "Power Adapter · Charging"
                : string.IsNullOrEmpty(eta) ? "On Battery" : $"On Battery · {eta}";

            foreach (var kv in _modeBtns)
            {
                bool active = kv.Key == snap.PowerMode;
                if (active)
                {
                    kv.Value.SetResourceReference(Control.BackgroundProperty, "SurfaceElevatedBrush");
                    kv.Value.SetResourceReference(Control.BorderBrushProperty, "SurfaceElevatedBorderBrush");
                    kv.Value.FontWeight = FontWeights.SemiBold;
                }
                else
                {
                    kv.Value.Background = Brushes.Transparent;
                    kv.Value.BorderBrush = Brushes.Transparent;
                    kv.Value.FontWeight = FontWeights.Normal;
                }
            }

            if (!_caffeine.IsActive) _selectedAwakeKey = "off";
            UpdateAwakeHighlights();
        }

        private void UpdateAwakeHighlights()
        {
            _awakeStatus.Text = _caffeine.StatusLabel;
            foreach (var kv in _awakeBtns)
            {
                bool active = string.Equals(kv.Key, _selectedAwakeKey, StringComparison.Ordinal);
                if (active)
                {
                    kv.Value.SetResourceReference(Control.BackgroundProperty, "SurfaceElevatedBrush");
                    kv.Value.SetResourceReference(Control.BorderBrushProperty, "SurfaceElevatedBorderBrush");
                    kv.Value.FontWeight = FontWeights.SemiBold;
                }
                else
                {
                    kv.Value.Background = Brushes.Transparent;
                    kv.Value.BorderBrush = Brushes.Transparent;
                    kv.Value.FontWeight = FontWeights.Normal;
                }
            }
        }
    }
}
