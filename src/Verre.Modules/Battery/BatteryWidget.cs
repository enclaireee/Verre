using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Verre.Core.Config;
using Verre.Core.Contracts;
using Verre.DesignSystem.Controls;

namespace Verre.Modules.Battery;

/// <summary>
/// Authentic macOS-style vector battery indicator in the Top Bar Right zone.
/// Auto-hides cleanly on desktop PCs without a battery.
/// Click opens Power &amp; Battery flyout: remaining time, Windows Power Mode switcher, and Keep Awake timer.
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

        var visual = VerreIcons.CreateBatteryVisual(out _batteryFill, out _chargingBolt);
        _percentText = new TextBlock
        {
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            Margin = new Thickness(5, 0, 0, 0),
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
            Padding = new Thickness(6, 3, 6, 3),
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
            UpdateUi(snap);
            _flyout?.Refresh(snap);
        });

    private void OnSettingsChanged(object? sender, ShellSettings settings) =>
        _triggerButton.Dispatcher.BeginInvoke(() => UpdateUi(_systemStatus.Current));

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

        _batteryFill.Width = Math.Max(2.0, (Math.Clamp(snap.BatteryPercent, 0, 100) / 100.0) * 15.5);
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
        _flyout = new BatteryFlyout(_systemStatus, _caffeine);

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
        private readonly Dictionary<WindowsPowerMode, Button> _modeBtns = new();
        private readonly TextBlock _awakeStatus;

        public BatteryFlyout(ISystemStatusService systemStatus, ICaffeineService caffeine)
        {
            _systemStatus = systemStatus;
            _caffeine = caffeine;

            var root = new StackPanel { Width = 264 };

            var headerGrid = new Grid { Margin = new Thickness(2, 0, 2, 4) };
            var lbl = new TextBlock { Text = "Battery", FontSize = 12.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            lbl.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
            lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

            _pctBig = new TextBlock { Text = "100%", FontSize = 18, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Right };
            _pctBig.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
            _pctBig.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            Typography.SetNumeralAlignment(_pctBig, FontNumeralAlignment.Tabular);
            headerGrid.Children.Add(lbl);
            headerGrid.Children.Add(_pctBig);
            root.Children.Add(headerGrid);

            _subtitle = new TextBlock { Text = "Power Source: Battery", FontSize = 11.5, Margin = new Thickness(2, 0, 2, 8) };
            _subtitle.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            root.Children.Add(_subtitle);

            root.Children.Add(MakeDivider());

            var modeLbl = new TextBlock { Text = "Power Mode", FontSize = 11, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 0, 2, 6) };
            modeLbl.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            root.Children.Add(modeLbl);

            var modeGrid = new Grid();
            modeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            modeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
            modeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            modeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
            modeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var bEff = MakeModeBtn("Efficiency", WindowsPowerMode.Efficiency);
            var bBal = MakeModeBtn("Balanced", WindowsPowerMode.Balanced);
            var bPerf = MakeModeBtn("Perform", WindowsPowerMode.Performance);
            Grid.SetColumn(bEff, 0);
            Grid.SetColumn(bBal, 2);
            Grid.SetColumn(bPerf, 4);
            modeGrid.Children.Add(bEff);
            modeGrid.Children.Add(bBal);
            modeGrid.Children.Add(bPerf);
            root.Children.Add(modeGrid);

            root.Children.Add(MakeDivider());

            var awakeHeader = new Grid { Margin = new Thickness(2, 0, 2, 6) };
            var awakeLbl = new TextBlock { Text = "Keep Awake", FontSize = 11, FontWeight = FontWeights.SemiBold };
            awakeLbl.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            _awakeStatus = new TextBlock { Text = _caffeine.StatusLabel, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Right };
            _awakeStatus.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
            awakeHeader.Children.Add(awakeLbl);
            awakeHeader.Children.Add(_awakeStatus);
            root.Children.Add(awakeHeader);

            var awakeRow = new Grid();
            for (int i = 0; i < 4; i++)
            {
                if (i > 0) awakeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
                awakeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            }

            void AddAwake(string txt, int col, Action act)
            {
                var b = new Button { Content = txt, FontSize = 11, Padding = new Thickness(4, 5, 4, 5), HorizontalContentAlignment = HorizontalAlignment.Center };
                b.SetResourceReference(FrameworkElement.StyleProperty, "LiquidRowButtonStyle");
                b.SetResourceReference(Control.BackgroundProperty, "SubtleControlFill");
                b.Click += (_, _) => { act(); _awakeStatus.Text = _caffeine.StatusLabel; };
                Grid.SetColumn(b, col * 2);
                awakeRow.Children.Add(b);
            }

            AddAwake("Off", 0, () => _caffeine.Disable());
            AddAwake("30m", 1, () => _caffeine.SetDuration(TimeSpan.FromMinutes(30)));
            AddAwake("1h", 2, () => _caffeine.SetDuration(TimeSpan.FromHours(1)));
            AddAwake("∞", 3, () => _caffeine.SetDuration(null));
            root.Children.Add(awakeRow);

            SetFlyoutContent(root, padding: new Thickness(12));
            Refresh(_systemStatus.Current);
        }

        private Button MakeModeBtn(string label, WindowsPowerMode mode)
        {
            var btn = new Button
            {
                Content = label,
                FontSize = 11,
                Padding = new Thickness(4, 6, 4, 6),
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
            string eta = FormatEta(snap.BatterySecondsRemaining, snap.IsCharging);
            _subtitle.Text = snap.IsCharging
                ? "Power Source: Power Adapter (Charging)"
                : string.IsNullOrEmpty(eta) ? "Power Source: Battery" : $"On Battery · {eta}";

            foreach (var kv in _modeBtns)
            {
                kv.Value.SetResourceReference(Control.BackgroundProperty, kv.Key == snap.PowerMode ? "AccentSoftFill" : "SubtleControlFill");
            }
            _awakeStatus.Text = _caffeine.StatusLabel;
        }

        private static Border MakeDivider()
        {
            var b = new Border { Height = 1, Margin = new Thickness(2, 8, 2, 8) };
            b.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
            return b;
        }
    }
}
