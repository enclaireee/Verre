using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Verre.Core.Config;
using Verre.Core.Contracts;
using Verre.DesignSystem.Controls;

namespace Verre.Modules.ControlCenter;

/// <summary>
/// Minimal monochrome status cluster on the Right zone (Wi-Fi, scroll-to-volume speaker,
/// laptop battery, tabular clock) that opens Verre's concentric Control Center flyout
/// with WASAPI per-app audio mixer, display brightness, and quick system toggles.
/// </summary>
public sealed class ControlCenterWidget : ITopBarWidget
{
    private readonly IAudioMixerService _audio;
    private readonly IBrightnessService _brightness;
    private readonly ISystemStatusService _systemStatus;
    private readonly IIconProvider _icons;
    private readonly ISettingsStore _settingsStore;

    private readonly StackPanel _rightCluster;
    private readonly TextBlock _wifiGlyph;
    private readonly TextBlock _volumeGlyph;
    private readonly StackPanel _batteryPanel;
    private readonly TextBlock _batteryGlyph;
    private readonly TextBlock _batteryText;
    private readonly TextBlock _clockText;
    private readonly Button _triggerButton;
    private readonly DispatcherTimer _clockTimer;

    private ControlCenterFlyout? _flyout;

    public string Id => "control-center";
    public string DisplayName => "Status & Control Center";
    public TopBarZone Zone => TopBarZone.Right;
    public int Order => 10;

    public ControlCenterWidget(
        IAudioMixerService audio,
        IBrightnessService brightness,
        ISystemStatusService systemStatus,
        IIconProvider icons,
        ISettingsStore settingsStore)
    {
        _audio = audio;
        _brightness = brightness;
        _systemStatus = systemStatus;
        _icons = icons;
        _settingsStore = settingsStore;

        _wifiGlyph = MakeIcon("\uE701", 12.5);
        _wifiGlyph.Margin = new Thickness(0, 0, 10, 0);

        _volumeGlyph = MakeIcon("\uE767", 12.5);
        var volumeWrapper = new Border
        {
            Background = Brushes.Transparent,
            Padding = new Thickness(3, 2, 3, 2),
            Margin = new Thickness(0, 0, 7, 0),
            ToolTip = "Scroll to adjust volume",
            Child = _volumeGlyph
        };
        volumeWrapper.MouseWheel += (_, e) =>
        {
            e.Handled = true;
            _audio.AdjustMasterVolume(e.Delta > 0 ? 0.04f : -0.04f);
            UpdateVolumeGlyph();
            volumeWrapper.ToolTip = $"Volume: {Math.Round(_audio.MasterVolume * 100)}%";
        };

        _batteryGlyph = MakeIcon("\uE83F", 13);
        _batteryText = new TextBlock
        {
            FontSize = 11.5,
            Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        _batteryText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _batteryText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        Typography.SetNumeralAlignment(_batteryText, FontNumeralAlignment.Tabular);

        _batteryPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
            Visibility = Visibility.Collapsed
        };
        _batteryPanel.Children.Add(_batteryGlyph);
        _batteryPanel.Children.Add(_batteryText);

        _clockText = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center
        };
        _clockText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _clockText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        Typography.SetNumeralAlignment(_clockText, FontNumeralAlignment.Tabular);

        _rightCluster = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        _rightCluster.Children.Add(_wifiGlyph);
        _rightCluster.Children.Add(volumeWrapper);
        _rightCluster.Children.Add(_batteryPanel);
        _rightCluster.Children.Add(_clockText);

        _triggerButton = new Button
        {
            Content = _rightCluster,
            Padding = new Thickness(8, 3, 8, 3),
            ToolTip = "Open Control Center"
        };
        _triggerButton.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
        _triggerButton.Click += (_, _) => ToggleFlyout();

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => UpdateClock();
    }

    public object CreateView() => _triggerButton;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _audio.AudioStateChanged += OnAudioChanged;
        _systemStatus.StatusChanged += OnSystemStatusChanged;
        _settingsStore.SettingsChanged += OnSettingsChanged;

        await _systemStatus.RefreshAsync();

        _triggerButton.Dispatcher.Invoke(() =>
        {
            UpdateClock();
            UpdateVolumeGlyph();
            UpdateSystemIcons(_systemStatus.Current);
            _clockTimer.Start();
        });
    }

    private void OnAudioChanged(object? sender, EventArgs e)
    {
        _triggerButton.Dispatcher.BeginInvoke(() =>
        {
            UpdateVolumeGlyph();
            _flyout?.RefreshAudio();
        });
    }

    private void OnSystemStatusChanged(object? sender, SystemToggleSnapshot snap)
    {
        _triggerButton.Dispatcher.BeginInvoke(() =>
        {
            UpdateSystemIcons(snap);
            _flyout?.RefreshToggles(snap);
        });
    }

    private void OnSettingsChanged(object? sender, ShellSettings settings)
    {
        _triggerButton.Dispatcher.BeginInvoke(UpdateClock);
    }

    private void UpdateClock()
    {
        string fmt = string.IsNullOrWhiteSpace(_settingsStore.Current.TopBar.ClockFormat)
            ? "ddd, HH:mm"
            : _settingsStore.Current.TopBar.ClockFormat;
        try { _clockText.Text = DateTime.Now.ToString(fmt); }
        catch { _clockText.Text = DateTime.Now.ToString("ddd, HH:mm"); }
    }

    private void UpdateVolumeGlyph()
    {
        bool muted = _audio.IsMasterMuted || _audio.MasterVolume <= 0.005f;
        _volumeGlyph.Text = muted ? "\uE74F"
            : _audio.MasterVolume < 0.34f ? "\uE993"
            : _audio.MasterVolume < 0.67f ? "\uE994"
            : "\uE767";
        _volumeGlyph.SetResourceReference(TextBlock.ForegroundProperty, muted ? "StateDangerBrush" : "TextPrimaryBrush");
    }

    private void UpdateSystemIcons(SystemToggleSnapshot snap)
    {
        _wifiGlyph.Opacity = !snap.WifiAvailable || snap.WifiEnabled ? 0.95 : 0.38;

        if (snap.BatteryPresent)
        {
            _batteryPanel.Visibility = Visibility.Visible;
            _batteryText.Text = $"{snap.BatteryPercent}%";
            _batteryGlyph.Text = snap.IsCharging ? "\uE83E" : "\uE83F";
            _batteryGlyph.SetResourceReference(TextBlock.ForegroundProperty,
                snap.IsCharging ? "StateSuccessBrush" : snap.BatteryPercent <= 15 ? "StateDangerBrush" : "TextPrimaryBrush");
        }
        else
        {
            _batteryPanel.Visibility = Visibility.Collapsed;
        }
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
        _flyout = new ControlCenterFlyout(_audio, _brightness, _systemStatus, _icons);

        var screenPt = _triggerButton.PointToScreen(new Point(_triggerButton.ActualWidth, _triggerButton.ActualHeight));
        var source = PresentationSource.FromVisual(_triggerButton);
        double dpiX = source?.CompositionTarget?.TransformFromDevice.M11 ?? 1.0;
        double dpiY = source?.CompositionTarget?.TransformFromDevice.M22 ?? 1.0;

        _flyout.ShowAnchoredBelow((screenPt.X * dpiX) - 160, (screenPt.Y * dpiY) + 4);
    }

    private static TextBlock MakeIcon(string glyph, double size)
    {
        var tb = new TextBlock
        {
            Text = glyph,
            FontSize = size,
            VerticalAlignment = VerticalAlignment.Center
        };
        tb.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcons");
        tb.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        return tb;
    }

    public void Dispose()
    {
        _clockTimer.Stop();
        _audio.AudioStateChanged -= OnAudioChanged;
        _systemStatus.StatusChanged -= OnSystemStatusChanged;
        _settingsStore.SettingsChanged -= OnSettingsChanged;
        _flyout?.Dispatcher.Invoke(() => _flyout?.Close());
    }

    private sealed class ControlCenterFlyout : FluidFlyoutWindow
    {
        private readonly IAudioMixerService _audio;
        private readonly IBrightnessService _brightness;
        private readonly ISystemStatusService _systemStatus;
        private readonly IIconProvider _icons;

        private readonly Button _wifiBtn;
        private readonly Button _btBtn;
        private readonly Slider _masterSlider;
        private readonly TextBlock _masterPct;
        private readonly TextBlock _masterMuteGlyph;
        private readonly StackPanel _mixerList;
        private bool _updatingSliders;

        public ControlCenterFlyout(
            IAudioMixerService audio,
            IBrightnessService brightness,
            ISystemStatusService systemStatus,
            IIconProvider icons)
        {
            _audio = audio;
            _brightness = brightness;
            _systemStatus = systemStatus;
            _icons = icons;

            var root = new StackPanel { Width = 304 };

            // 1. Quick Toggles Row (Wi-Fi, Bluetooth, Night Light)
            var togglesGrid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            togglesGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            togglesGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
            togglesGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            togglesGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
            togglesGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            _wifiBtn = MakeToggleTile("\uE701", "Wi-Fi", () => _ = _systemStatus.ToggleWifiAsync());
            _btBtn = MakeToggleTile("\uE702", "Bluetooth", () => _ = _systemStatus.ToggleBluetoothAsync());
            var displayBtn = MakeToggleTile("\uE708", "Night Light", () => _systemStatus.OpenWindowsDisplaySettings());

            Grid.SetColumn(_wifiBtn, 0);
            Grid.SetColumn(_btBtn, 2);
            Grid.SetColumn(displayBtn, 4);
            togglesGrid.Children.Add(_wifiBtn);
            togglesGrid.Children.Add(_btBtn);
            togglesGrid.Children.Add(displayBtn);
            root.Children.Add(togglesGrid);

            root.Children.Add(MakeDivider());

            // 2. Display Brightness Slider
            root.Children.Add(MakeSectionHeader("Display", _brightness.IsSupported ? $"{_brightness.CurrentPercent}%" : "Unavailable", out var briPctText));
            var briSlider = new Slider
            {
                Minimum = 0,
                Maximum = 100,
                Value = _brightness.CurrentPercent,
                IsEnabled = _brightness.IsSupported,
                ToolTip = _brightness.StatusNote,
                Margin = new Thickness(0, 2, 0, 6)
            };
            briSlider.SetResourceReference(FrameworkElement.StyleProperty, "LiquidSliderStyle");
            briSlider.ValueChanged += (_, e) =>
            {
                if (!_brightness.IsSupported) return;
                int val = (int)Math.Round(e.NewValue);
                briPctText.Text = $"{val}%";
                _brightness.SetBrightness(val);
            };
            root.Children.Add(briSlider);

            // 3. Master Sound Slider
            var masterRow = new Grid { Margin = new Thickness(0, 4, 0, 0) };
            masterRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
            masterRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            masterRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });

            _masterMuteGlyph = new TextBlock { Text = "\uE767", FontSize = 13.5, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            _masterMuteGlyph.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcons");
            _masterMuteGlyph.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

            var muteBtn = new Button { Content = _masterMuteGlyph, Padding = new Thickness(4), ToolTip = "Mute master audio" };
            muteBtn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
            muteBtn.Click += (_, _) => _audio.ToggleMasterMute();

            _masterPct = new TextBlock
            {
                Text = $"{Math.Round(_audio.MasterVolume * 100)}%",
                FontSize = 11.5,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            _masterPct.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            Typography.SetNumeralAlignment(_masterPct, FontNumeralAlignment.Tabular);

            _masterSlider = new Slider { Minimum = 0, Maximum = 100, Value = _audio.MasterVolume * 100, Margin = new Thickness(4, 0, 6, 0) };
            _masterSlider.SetResourceReference(FrameworkElement.StyleProperty, "LiquidSliderStyle");
            _masterSlider.ValueChanged += (_, e) =>
            {
                if (_updatingSliders) return;
                _audio.SetMasterVolume((float)(e.NewValue / 100.0));
                _masterPct.Text = $"{Math.Round(e.NewValue)}%";
            };

            Grid.SetColumn(_masterSlider, 1);
            Grid.SetColumn(_masterPct, 2);
            masterRow.Children.Add(muteBtn);
            masterRow.Children.Add(_masterSlider);
            masterRow.Children.Add(_masterPct);

            root.Children.Add(MakeSectionHeader("Sound", string.Empty, out _));
            root.Children.Add(masterRow);

            root.Children.Add(MakeDivider());

            // 4. Per-App Audio Mixer (WASAPI)
            root.Children.Add(MakeSectionHeader("App Mixer", string.Empty, out _));

            _mixerList = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
            var scroller = new ScrollViewer
            {
                MaxHeight = 190,
                Content = _mixerList
            };
            scroller.SetResourceReference(FrameworkElement.StyleProperty, "LiquidThinScrollViewer");
            root.Children.Add(scroller);

            SetFlyoutContent(root, new CornerRadius(16), new Thickness(14));

            RefreshToggles(_systemStatus.Current);
            RefreshAudio();
        }

        public void RefreshToggles(SystemToggleSnapshot snap)
        {
            ApplyToggleVisual(_wifiBtn, snap.WifiAvailable && snap.WifiEnabled);
            ApplyToggleVisual(_btBtn, snap.BluetoothAvailable && snap.BluetoothEnabled);
        }

        public void RefreshAudio()
        {
            _updatingSliders = true;
            try
            {
                _masterSlider.Value = _audio.MasterVolume * 100.0;
                _masterPct.Text = $"{Math.Round(_audio.MasterVolume * 100)}%";
                bool muted = _audio.IsMasterMuted || _audio.MasterVolume <= 0.005f;
                _masterMuteGlyph.Text = muted ? "\uE74F" : "\uE767";
                _masterMuteGlyph.SetResourceReference(TextBlock.ForegroundProperty, muted ? "StateDangerBrush" : "TextPrimaryBrush");
            }
            finally
            {
                _updatingSliders = false;
            }

            RebuildMixerRows();
        }

        private void RebuildMixerRows()
        {
            _mixerList.Children.Clear();
            var sessions = _audio.GetSessions();
            if (sessions.Count == 0)
            {
                var empty = new TextBlock
                {
                    Text = "No active app audio streams",
                    FontSize = 11.5,
                    Margin = new Thickness(4, 4, 4, 4)
                };
                empty.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
                _mixerList.Children.Add(empty);
                return;
            }

            foreach (var session in sessions)
            {
                var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(88) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });

                var bmp = BitmapHelper.FromBytes(_icons.GetAppIconPng(session.ExecutablePath), decodePixelWidth: 36);
                UIElement iconVisual = bmp is not null
                    ? new Image { Source = bmp, Width = 16, Height = 16, Stretch = Stretch.Uniform }
                    : new TextBlock { Text = "\uE8D6", FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
                if (iconVisual is TextBlock tbFallback)
                {
                    tbFallback.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcons");
                    tbFallback.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
                }

                var nameLbl = new TextBlock
                {
                    Text = session.DisplayName,
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(2, 0, 6, 0),
                    ToolTip = session.DisplayName
                };
                nameLbl.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

                var slider = new Slider
                {
                    Minimum = 0,
                    Maximum = 100,
                    Value = session.Volume * 100.0,
                    VerticalAlignment = VerticalAlignment.Center
                };
                slider.SetResourceReference(FrameworkElement.StyleProperty, "LiquidSliderStyle");
                string sid = session.SessionId;
                slider.ValueChanged += (_, e) => _audio.SetSessionVolume(sid, (float)(e.NewValue / 100.0));

                var muteIcon = new TextBlock
                {
                    Text = session.IsMuted ? "\uE74F" : "\uE767",
                    FontSize = 11.5,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                muteIcon.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcons");
                muteIcon.SetResourceReference(TextBlock.ForegroundProperty, session.IsMuted ? "StateDangerBrush" : "TextSecondaryBrush");

                var muteBtn = new Button { Content = muteIcon, Padding = new Thickness(4), ToolTip = session.IsMuted ? "Unmute" : "Mute" };
                muteBtn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
                muteBtn.Click += (_, _) => _audio.ToggleSessionMute(sid);

                Grid.SetColumn(nameLbl, 1);
                Grid.SetColumn(slider, 2);
                Grid.SetColumn(muteBtn, 3);
                row.Children.Add(iconVisual);
                row.Children.Add(nameLbl);
                row.Children.Add(slider);
                row.Children.Add(muteBtn);

                _mixerList.Children.Add(row);
            }
        }

        private static Button MakeToggleTile(string glyph, string label, Action onClick)
        {
            var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 4) };
            var icon = new TextBlock { Text = glyph, FontSize = 15, HorizontalAlignment = HorizontalAlignment.Center };
            icon.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcons");
            icon.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

            var lbl = new TextBlock { Text = label, FontSize = 11, Margin = new Thickness(0, 4, 0, 0), HorizontalAlignment = HorizontalAlignment.Center };
            lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

            stack.Children.Add(icon);
            stack.Children.Add(lbl);

            var btn = new Button
            {
                Content = stack,
                Padding = new Thickness(6, 6, 6, 6),
                HorizontalContentAlignment = HorizontalAlignment.Center
            };
            btn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidRowButtonStyle");
            btn.SetResourceReference(Control.BackgroundProperty, "SubtleControlFill");
            btn.Click += (_, _) => onClick();
            return btn;
        }

        private static void ApplyToggleVisual(Button btn, bool active)
        {
            btn.SetResourceReference(Control.BackgroundProperty, active ? "AccentSoftFill" : "SubtleControlFill");
        }

        private static Grid MakeSectionHeader(string title, string rightValue, out TextBlock valueText)
        {
            var g = new Grid { Margin = new Thickness(2, 2, 2, 2) };
            var lbl = new TextBlock { Text = title, FontSize = 11.5, FontWeight = FontWeights.SemiBold };
            lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

            valueText = new TextBlock { Text = rightValue, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Right };
            valueText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            Typography.SetNumeralAlignment(valueText, FontNumeralAlignment.Tabular);

            g.Children.Add(lbl);
            g.Children.Add(valueText);
            return g;
        }

        private static Border MakeDivider()
        {
            var b = new Border { Height = 1, Margin = new Thickness(2, 8, 2, 8) };
            b.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
            return b;
        }
    }
}
