using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Verre.Core.Contracts;
using Verre.DesignSystem.Controls;

namespace Verre.Modules.Audio;

/// <summary>
/// Dedicated macOS-style Sound icon in the Top Bar Right zone.
/// - Scroll wheel: smooth master volume adjust
/// - Middle-click: instant master mute
/// - Right-click: cycle audio output devices
/// - Left-click: focused Sound flyout (Master slider, Microphone mute, Output Switcher, WASAPI Per-App Mixer)
/// </summary>
public sealed class AudioWidget : ITopBarWidget
{
    private readonly IAudioMixerService _audio;
    private readonly IAudioOutputDeviceService _devices;
    private readonly IPrivacyMonitorService _privacy;
    private readonly IOsdBus _osd;
    private readonly IIconProvider _icons;

    private readonly Button _triggerButton;
    private readonly Border _iconHost;
    private readonly Ellipse _micActiveDot;
    private AudioFlyout? _flyout;
    private bool _disposed;

    public string Id => "audio-quick";
    public string DisplayName => "Sound & App Mixer";
    public TopBarZone Zone => TopBarZone.Right;
    public int Order => 10;

    public AudioWidget(
        IAudioMixerService audio,
        IAudioOutputDeviceService devices,
        IPrivacyMonitorService privacy,
        IOsdBus osd,
        IIconProvider icons)
    {
        _audio = audio;
        _devices = devices;
        _privacy = privacy;
        _osd = osd;
        _icons = icons;

        _iconHost = new Border { VerticalAlignment = VerticalAlignment.Center };
        _micActiveDot = new Ellipse
        {
            Width = 5,
            Height = 5,
            Margin = new Thickness(3, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Top,
            Visibility = Visibility.Collapsed,
            ToolTip = "Microphone active"
        };
        _micActiveDot.SetResourceReference(Shape.FillProperty, "PrivacyMicBrush");

        var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(_iconHost);
        content.Children.Add(_micActiveDot);

        _triggerButton = new Button
        {
            Content = content,
            Padding = new Thickness(6, 3, 6, 3),
            ToolTip = "Sound · Scroll to adjust · Middle-click mute · Right-click switch output"
        };
        _triggerButton.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
        _triggerButton.Click += (_, _) => ToggleFlyout();

        _triggerButton.PreviewMouseWheel += (_, e) =>
        {
            e.Handled = true;
            _audio.AdjustMasterVolume(e.Delta > 0 ? 0.04f : -0.04f);
            UpdateVisual();
        };

        _triggerButton.PreviewMouseDown += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Middle)
            {
                e.Handled = true;
                _audio.ToggleMasterMute();
                UpdateVisual();
            }
            else if (e.ChangedButton == MouseButton.Right)
            {
                e.Handled = true;
                CycleOutputDevice();
            }
        };
    }

    public object CreateView() => _triggerButton;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _audio.AudioStateChanged += OnAudioChanged;
        _privacy.StatusChanged += OnPrivacyChanged;
        _triggerButton.Dispatcher.Invoke(UpdateVisual);
        return Task.CompletedTask;
    }

    private void OnAudioChanged(object? sender, EventArgs e) =>
        _triggerButton.Dispatcher.BeginInvoke(() =>
        {
            UpdateVisual();
            _flyout?.RefreshAudio();
        });

    private void OnPrivacyChanged(object? sender, PrivacyStatusSnapshot snap) =>
        _triggerButton.Dispatcher.BeginInvoke(() =>
        {
            UpdateVisual();
            _flyout?.RefreshMic(snap);
        });

    private void UpdateVisual()
    {
        bool muted = _audio.IsMasterMuted || _audio.MasterVolume <= 0.005f;
        string path = muted ? VerreIcons.SpeakerMute
            : _audio.MasterVolume < 0.45f ? VerreIcons.SpeakerLow
            : VerreIcons.SpeakerHigh;

        _iconHost.Child = VerreIcons.Create(path, 13.5, muted ? "StateDangerBrush" : "TextPrimaryBrush");
        _micActiveDot.Visibility = _privacy.Current.IsMicInUse ? Visibility.Visible : Visibility.Collapsed;
        _triggerButton.ToolTip = muted
            ? "Muted · Scroll to adjust · Right-click switch output"
            : $"Volume: {Math.Round(_audio.MasterVolume * 100)}% · Scroll to adjust · Right-click switch output";
    }

    private void CycleOutputDevice()
    {
        var list = _devices.GetOutputDevices();
        if (list.Count <= 1) return;
        int idx = 0;
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].IsDefault) { idx = i; break; }
        }
        var next = list[(idx + 1) % list.Count];
        if (_devices.SetDefaultOutputDevice(next.Id))
        {
            _osd.Publish(new OsdNotification(OsdKind.Volume, "\uE7F5", next.FriendlyName, DurationMs: 1300));
            _flyout?.RefreshOutputDevices();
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
        _flyout = new AudioFlyout(_audio, _devices, _privacy, _osd, _icons);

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
        _privacy.StatusChanged -= OnPrivacyChanged;
        if (_flyout is { } f && !f.Dispatcher.HasShutdownStarted && !f.Dispatcher.HasShutdownFinished)
        {
            try { f.Dispatcher.Invoke(() => { if (f.IsLoaded) f.Close(); }); } catch { }
        }
        _flyout = null;
    }

    private sealed class AudioFlyout : FluidFlyoutWindow
    {
        private readonly IAudioMixerService _audio;
        private readonly IAudioOutputDeviceService _devices;
        private readonly IPrivacyMonitorService _privacy;
        private readonly IOsdBus _osd;
        private readonly IIconProvider _icons;

        private readonly Slider _masterSlider;
        private readonly TextBlock _masterPct;
        private readonly Border _masterIconHost;
        private readonly Button _micRowBtn;
        private readonly Border _micIconHost;
        private readonly TextBlock _micLabel;
        private readonly TextBlock _micStateBadge;
        private readonly StackPanel _deviceList;
        private readonly StackPanel _mixerList;
        private bool _updating;

        public AudioFlyout(
            IAudioMixerService audio,
            IAudioOutputDeviceService devices,
            IPrivacyMonitorService privacy,
            IOsdBus osd,
            IIconProvider icons)
        {
            _audio = audio;
            _devices = devices;
            _privacy = privacy;
            _osd = osd;
            _icons = icons;

            var root = new StackPanel { Width = 308 };

            // Header + Master Slider
            var header = MakeHeader("Sound", $"{Math.Round(_audio.MasterVolume * 100)}%", out _masterPct);
            root.Children.Add(header);

            var masterRow = new Grid { Margin = new Thickness(0, 4, 0, 6) };
            masterRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
            masterRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            _masterIconHost = new Border { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            var muteBtn = new Button { Content = _masterIconHost, Padding = new Thickness(4), ToolTip = "Mute master" };
            muteBtn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
            muteBtn.Click += (_, _) => _audio.ToggleMasterMute();

            _masterSlider = new Slider { Minimum = 0, Maximum = 100, Value = _audio.MasterVolume * 100, Margin = new Thickness(4, 0, 2, 0) };
            _masterSlider.SetResourceReference(FrameworkElement.StyleProperty, "LiquidSliderStyle");
            _masterSlider.ValueChanged += (_, e) =>
            {
                if (_updating) return;
                _audio.SetMasterVolume((float)(e.NewValue / 100.0));
                _masterPct.Text = $"{Math.Round(e.NewValue)}%";
            };

            Grid.SetColumn(_masterSlider, 1);
            masterRow.Children.Add(muteBtn);
            masterRow.Children.Add(_masterSlider);
            root.Children.Add(masterRow);

            // Global Microphone Toggle Row
            var micGrid = new Grid();
            micGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
            micGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            micGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            _micIconHost = new Border { VerticalAlignment = VerticalAlignment.Center };
            _micLabel = new TextBlock { Text = "Microphone", FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            _micLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            _micStateBadge = new TextBlock { Text = "Live", FontSize = 11, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(_micLabel, 1);
            Grid.SetColumn(_micStateBadge, 2);
            micGrid.Children.Add(_micIconHost);
            micGrid.Children.Add(_micLabel);
            micGrid.Children.Add(_micStateBadge);

            _micRowBtn = new Button
            {
                Content = micGrid,
                Padding = new Thickness(8, 6, 8, 6),
                Margin = new Thickness(0, 2, 0, 2),
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            _micRowBtn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidRowButtonStyle");
            _micRowBtn.SetResourceReference(Control.BackgroundProperty, "SubtleControlFill");
            _micRowBtn.Click += (_, _) => _privacy.ToggleMicMute();
            root.Children.Add(_micRowBtn);

            root.Children.Add(MakeDivider());

            // Output Devices
            root.Children.Add(MakeHeader("Output", string.Empty, out _));
            _deviceList = new StackPanel { Margin = new Thickness(0, 3, 0, 2) };
            root.Children.Add(_deviceList);

            root.Children.Add(MakeDivider());

            // Per-App Mixer (WASAPI)
            root.Children.Add(MakeHeader("App Mixer", string.Empty, out _));
            _mixerList = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
            var scroller = new ScrollViewer { MaxHeight = 164, Content = _mixerList };
            scroller.SetResourceReference(FrameworkElement.StyleProperty, "LiquidThinScrollViewer");
            root.Children.Add(scroller);

            SetFlyoutContent(root, padding: new Thickness(12));
            RefreshAudio();
            RefreshOutputDevices();
            RefreshMic(_privacy.Current);
        }

        public void RefreshMic(PrivacyStatusSnapshot snap)
        {
            bool muted = snap.IsMicMuted;
            _micIconHost.Child = VerreIcons.Create(muted ? VerreIcons.MicOff : VerreIcons.Mic, 13, muted ? "StateDangerBrush" : snap.IsMicInUse ? "PrivacyMicBrush" : "TextSecondaryBrush");
            _micLabel.Text = snap.IsMicInUse ? $"Mic · {snap.MicAppName}" : "Microphone";
            _micStateBadge.Text = muted ? "Muted" : snap.IsMicInUse ? "In Use" : "Live";
            _micStateBadge.SetResourceReference(TextBlock.ForegroundProperty, muted ? "StateDangerBrush" : snap.IsMicInUse ? "PrivacyMicBrush" : "TextMutedBrush");
        }

        public void RefreshOutputDevices()
        {
            _deviceList.Children.Clear();
            var devices = _devices.GetOutputDevices();
            if (devices.Count == 0)
            {
                var empty = new TextBlock { Text = "No audio output devices", FontSize = 11.5, Margin = new Thickness(4) };
                empty.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
                _deviceList.Children.Add(empty);
                return;
            }

            foreach (var dev in devices.Take(5))
            {
                string devId = dev.Id;
                var row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var ico = dev.IsDefault
                    ? VerreIcons.Create(VerreIcons.Check, 12, "AccentBrush", strokeThickness: 2.2)
                    : VerreIcons.Create(VerreIcons.SpeakerLow, 12, "TextMutedBrush");

                var lbl = new TextBlock
                {
                    Text = dev.FriendlyName,
                    FontSize = 11.5,
                    FontWeight = dev.IsDefault ? FontWeights.SemiBold : FontWeights.Normal,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                };
                lbl.SetResourceReference(TextBlock.ForegroundProperty, dev.IsDefault ? "TextPrimaryBrush" : "TextSecondaryBrush");
                Grid.SetColumn(lbl, 1);

                row.Children.Add(ico);
                row.Children.Add(lbl);

                var btn = new Button { Content = row, Padding = new Thickness(7, 5, 7, 5), Margin = new Thickness(0, 1, 0, 1) };
                btn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidRowButtonStyle");
                if (dev.IsDefault) btn.SetResourceReference(Control.BackgroundProperty, "AccentSoftFill");
                btn.Click += (_, _) =>
                {
                    if (_devices.SetDefaultOutputDevice(devId))
                    {
                        RefreshOutputDevices();
                        _osd.Publish(new OsdNotification(OsdKind.Volume, "\uE7F5", dev.FriendlyName, DurationMs: 1200));
                    }
                };
                _deviceList.Children.Add(btn);
            }
        }

        public void RefreshAudio()
        {
            _updating = true;
            try
            {
                _masterSlider.Value = _audio.MasterVolume * 100.0;
                _masterPct.Text = $"{Math.Round(_audio.MasterVolume * 100)}%";
                bool muted = _audio.IsMasterMuted || _audio.MasterVolume <= 0.005f;
                _masterIconHost.Child = VerreIcons.Create(muted ? VerreIcons.SpeakerMute : VerreIcons.SpeakerHigh, 13.5, muted ? "StateDangerBrush" : "TextPrimaryBrush");
            }
            finally { _updating = false; }

            _mixerList.Children.Clear();
            var sessions = _audio.GetSessions();
            if (sessions.Count == 0)
            {
                var empty = new TextBlock { Text = "No active app audio streams", FontSize = 11.5, Margin = new Thickness(4) };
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
                    : VerreIcons.Create(VerreIcons.Music, 12, "TextSecondaryBrush");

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

                var slider = new Slider { Minimum = 0, Maximum = 100, Value = session.Volume * 100.0, VerticalAlignment = VerticalAlignment.Center };
                slider.SetResourceReference(FrameworkElement.StyleProperty, "LiquidSliderStyle");
                string sid = session.SessionId;
                slider.ValueChanged += (_, e) => _audio.SetSessionVolume(sid, (float)(e.NewValue / 100.0));

                var muteBtn = new Button
                {
                    Content = VerreIcons.Create(session.IsMuted ? VerreIcons.SpeakerMute : VerreIcons.SpeakerHigh, 12, session.IsMuted ? "StateDangerBrush" : "TextSecondaryBrush"),
                    Padding = new Thickness(4),
                    ToolTip = session.IsMuted ? "Unmute" : "Mute"
                };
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

        private static Grid MakeHeader(string title, string rightVal, out TextBlock valueText)
        {
            var g = new Grid { Margin = new Thickness(2, 0, 2, 2) };
            var lbl = new TextBlock { Text = title, FontSize = 11.5, FontWeight = FontWeights.SemiBold };
            lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            valueText = new TextBlock { Text = rightVal, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Right };
            valueText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            Typography.SetNumeralAlignment(valueText, FontNumeralAlignment.Tabular);
            g.Children.Add(lbl);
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
