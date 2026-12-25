using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Cove.Core.Contracts;
using Cove.DesignSystem.Controls;

namespace Cove.Modules.Audio;

/// <summary>
/// Dedicated macOS-style Sound icon in the Top Bar Right zone.
/// - Scroll wheel: smooth master volume adjust
/// - Middle-click: instant master mute
/// - Right-click: cycle audio output devices
/// - Left-click: focused Sound flyout (24px Capsule Master Slider, Microphone Mute, Output Switcher,
///   and smooth in-place WASAPI Per-App Mixer that never destroys sliders mid-drag)
/// </summary>
public sealed class AudioWidget : ITopBarWidget
{
    private readonly IAudioMixerService _audio;
    private readonly IAudioOutputDeviceService _devices;
    private readonly IPrivacyMonitorService _privacy;
    private readonly IOsdBus _osd;
    private readonly IBitmapIconCache _iconCache;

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
        IBitmapIconCache iconCache)
    {
        _audio = audio;
        _devices = devices;
        _privacy = privacy;
        _osd = osd;
        _iconCache = iconCache;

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
            Padding = new Thickness(6, 0, 6, 0),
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

    private string? _lastIconState;

    private void OnAudioChanged(object? sender, EventArgs e) =>
        _triggerButton.Dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            UpdateVisual();
            if (_flyout is { IsVisible: true } f)
                f.RefreshAudio();
        });

    private void OnPrivacyChanged(object? sender, PrivacyStatusSnapshot snap) =>
        _triggerButton.Dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            UpdateVisual();
            if (_flyout is { IsVisible: true } f)
                f.RefreshMic(snap);
        });

    private void UpdateVisual()
    {
        bool muted = _audio.IsMasterMuted || _audio.MasterVolume <= 0.005f;
        string path = muted ? CoveIcons.SpeakerMute
            : _audio.MasterVolume < 0.45f ? CoveIcons.SpeakerLow
            : CoveIcons.SpeakerHigh;
        string brushKey = muted ? "StateDangerBrush" : "TextPrimaryBrush";
        string stateKey = $"{path}|{brushKey}";

        if (!string.Equals(stateKey, _lastIconState, StringComparison.Ordinal))
        {
            _lastIconState = stateKey;
            _iconHost.Child = CoveIcons.Create(path, 13.5, brushKey);
        }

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
            if (_flyout is { IsVisible: true } f)
                f.RefreshOutputDevices();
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
        var flyout = new AudioFlyout(_audio, _devices, _privacy, _osd, _iconCache);
        flyout.Closed += (_, _) => { if (ReferenceEquals(_flyout, flyout)) _flyout = null; };
        _flyout = flyout;

        var (anchorX, bottomY) = FluidFlyoutWindow.GetAnchorPoint(_triggerButton, FlyoutAnchorAlignment.Center);
        flyout.ShowAnchoredBelow(anchorX, bottomY, FlyoutAnchorAlignment.Center);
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
        private readonly IBitmapIconCache _iconCache;

        private readonly Slider _masterSlider;
        private readonly TextBlock _masterPct;
        private readonly Border _masterIconHost;
        private readonly Button _micRowBtn;
        private readonly Border _micIconHost;
        private readonly TextBlock _micLabel;
        private readonly TextBlock _micStateBadge;
        private readonly StackPanel _deviceList;
        private readonly StackPanel _mixerList;
        private readonly Dictionary<string, MixerRowRef> _mixerRows = new(StringComparer.OrdinalIgnoreCase);

        private string? _draggingSessionId;
        private bool _isDraggingMaster;
        private bool _updating;

        public AudioFlyout(
            IAudioMixerService audio,
            IAudioOutputDeviceService devices,
            IPrivacyMonitorService privacy,
            IOsdBus osd,
            IBitmapIconCache iconCache)
        {
            _audio = audio;
            _devices = devices;
            _privacy = privacy;
            _osd = osd;
            _iconCache = iconCache;

            var root = new StackPanel { Width = 316 };

            // 1. Header + 24px Capsule Master Slider
            root.Children.Add(MakeHeader("Sound", $"{Math.Round(_audio.MasterVolume * 100)}%", out _masterPct));

            var masterRow = new Grid { Margin = new Thickness(0, 6, 0, 8) };
            masterRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
            masterRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            _masterIconHost = new Border { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            var muteBtn = new Button
            {
                Content = _masterIconHost,
                Width = 26,
                Height = 24,
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Left,
                ToolTip = "Mute master volume"
            };
            muteBtn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
            muteBtn.Click += (_, _) => _audio.ToggleMasterMute();

            _masterSlider = new Slider { Minimum = 0, Maximum = 100, Value = _audio.MasterVolume * 100, VerticalAlignment = VerticalAlignment.Center };
            _masterSlider.SetResourceReference(FrameworkElement.StyleProperty, "LiquidCapsuleSliderStyle");
            _masterSlider.PreviewMouseLeftButtonDown += (_, _) => _isDraggingMaster = true;
            _masterSlider.PreviewMouseLeftButtonUp += (_, _) => _isDraggingMaster = false;
            _masterSlider.LostMouseCapture += (_, _) => _isDraggingMaster = false;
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

            // 2. Global Microphone Toggle Row
            var micGrid = new Grid();
            micGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
            micGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            micGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            _micIconHost = new Border { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
            _micLabel = new TextBlock { Text = "Microphone", FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            _micLabel.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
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
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            _micRowBtn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidRowButtonStyle");
            _micRowBtn.SetResourceReference(Control.BackgroundProperty, "GlassCardFill");
            _micRowBtn.Click += (_, _) => _privacy.ToggleMicMute();
            root.Children.Add(_micRowBtn);

            root.Children.Add(CoveUiChrome.MakeHairlineDivider(verticalMargin: 10));

            // 3. Output Devices
            root.Children.Add(MakeHeader("Output", string.Empty, out _));
            _deviceList = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
            root.Children.Add(_deviceList);

            root.Children.Add(CoveUiChrome.MakeHairlineDivider(verticalMargin: 10));

            // 4. Per-App Mixer (WASAPI)
            root.Children.Add(MakeHeader("App Mixer", string.Empty, out _));
            _mixerList = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
            var scroller = new ScrollViewer { MaxHeight = 176, Content = _mixerList };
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
            _micIconHost.Child = CoveIcons.Create(muted ? CoveIcons.MicOff : CoveIcons.Mic, 13, muted ? "StateDangerBrush" : snap.IsMicInUse ? "PrivacyMicBrush" : "TextSecondaryBrush");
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
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var ico = dev.IsDefault
                    ? CoveIcons.Create(CoveIcons.Check, 12, "AccentBrush", strokeThickness: 2.2)
                    : CoveIcons.Create(CoveIcons.SpeakerLow, 12, "TextMutedBrush");

                var lbl = new TextBlock
                {
                    Text = dev.FriendlyName,
                    FontSize = 12,
                    FontWeight = dev.IsDefault ? FontWeights.SemiBold : FontWeights.Normal,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                };
                lbl.SetResourceReference(TextBlock.ForegroundProperty, dev.IsDefault ? "TextPrimaryBrush" : "TextSecondaryBrush");
                Grid.SetColumn(lbl, 1);

                row.Children.Add(ico);
                row.Children.Add(lbl);

                var btn = new Button { Content = row, Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(0, 1, 0, 1) };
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

        private bool? _lastMasterMuted;

        public void RefreshAudio()
        {
            _updating = true;
            try
            {
                if (!_isDraggingMaster)
                {
                    _masterSlider.Value = _audio.MasterVolume * 100.0;
                    _masterPct.Text = $"{Math.Round(_audio.MasterVolume * 100)}%";
                }
                bool muted = _audio.IsMasterMuted || _audio.MasterVolume <= 0.005f;
                if (_lastMasterMuted != muted)
                {
                    _lastMasterMuted = muted;
                    _masterIconHost.Child = CoveIcons.Create(muted ? CoveIcons.SpeakerMute : CoveIcons.SpeakerHigh, 13.5, muted ? "StateDangerBrush" : "TextPrimaryBrush");
                }
            }
            finally { _updating = false; }

            var sessions = _audio.GetSessions();
            if (sessions.Count == 0)
            {
                _mixerRows.Clear();
                _mixerList.Children.Clear();
                var empty = new TextBlock { Text = "No active app audio streams", FontSize = 11.5, Margin = new Thickness(4, 4, 4, 2) };
                empty.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
                _mixerList.Children.Add(empty);
                return;
            }

            // Diff in-place so dragging any app's volume slider NEVER destroys or interrupts it mid-drag!
            var liveIds = new HashSet<string>(sessions.Select(s => s.SessionId), StringComparer.OrdinalIgnoreCase);
            bool structureChanged = _mixerRows.Count != sessions.Count || _mixerRows.Keys.Any(k => !liveIds.Contains(k));

            if (structureChanged && _draggingSessionId is null)
            {
                _mixerRows.Clear();
                _mixerList.Children.Clear();

                foreach (var session in sessions)
                {
                    var rowRef = CreateMixerRow(session);
                    _mixerRows[session.SessionId] = rowRef;
                    _mixerList.Children.Add(rowRef.Root);
                }
                return;
            }

            _updating = true;
            try
            {
                foreach (var session in sessions)
                {
                    if (!_mixerRows.TryGetValue(session.SessionId, out var rowRef))
                        continue;

                    if (!string.Equals(_draggingSessionId, session.SessionId, StringComparison.OrdinalIgnoreCase))
                    {
                        rowRef.Slider.Value = session.Volume * 100.0;
                        rowRef.PercentText.Text = $"{Math.Round(session.Volume * 100)}%";
                    }

                    if (rowRef.LastMuted != session.IsMuted)
                    {
                        rowRef.LastMuted = session.IsMuted;
                        rowRef.MuteIconHost.Child = CoveIcons.Create(
                            session.IsMuted ? CoveIcons.SpeakerMute : CoveIcons.SpeakerHigh,
                            12,
                            session.IsMuted ? "StateDangerBrush" : "TextSecondaryBrush");
                        rowRef.MuteButton.ToolTip = session.IsMuted ? "Unmute" : "Mute";
                    }
                }
            }
            finally { _updating = false; }
        }

        private MixerRowRef CreateMixerRow(AudioSessionInfo session)
        {
            var row = new Grid { Margin = new Thickness(0, 4, 0, 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });

            var iconHost = new Border { Width = 18, Height = 18, VerticalAlignment = VerticalAlignment.Center };
            if (_iconCache.TryGet(session.ExecutablePath, 0, decodePx: 32, out var bmp))
            {
                iconHost.Child = bmp is not null
                    ? new Image { Source = bmp, Width = 16, Height = 16, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center }
                    : CoveIcons.Create(CoveIcons.Music, 12.5, "TextSecondaryBrush");
            }
            else
            {
                iconHost.Child = CoveIcons.Create(CoveIcons.Music, 12.5, "TextSecondaryBrush");
                if (!string.IsNullOrWhiteSpace(session.ExecutablePath))
                {
                    string exePath = session.ExecutablePath;
                    _ = _iconCache.GetOrLoadAsync(exePath, 0, decodePx: 32).ContinueWith(t =>
                    {
                        var loaded = t.Status == TaskStatus.RanToCompletion ? t.Result : null;
                        if (loaded is null) return;
                        Dispatcher.BeginInvoke(() =>
                        {
                            if (!IsLoaded) return;
                            iconHost.Child = new Image { Source = loaded, Width = 16, Height = 16, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center };
                        });
                    }, TaskScheduler.Default);
                }
            }
            UIElement iconVisual = iconHost;

            var nameLbl = new TextBlock
            {
                Text = session.DisplayName,
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(2, 0, 6, 0),
                ToolTip = session.DisplayName
            };
            nameLbl.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
            nameLbl.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

            var pctText = new TextBlock
            {
                Text = $"{Math.Round(session.Volume * 100)}%",
                FontSize = 10.5,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 4, 0)
            };
            pctText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            Typography.SetNumeralAlignment(pctText, FontNumeralAlignment.Tabular);

            string sid = session.SessionId;
            var slider = new Slider { Minimum = 0, Maximum = 100, Value = session.Volume * 100.0, VerticalAlignment = VerticalAlignment.Center };
            slider.SetResourceReference(FrameworkElement.StyleProperty, "LiquidSliderStyle");
            slider.PreviewMouseLeftButtonDown += (_, _) => _draggingSessionId = sid;
            slider.PreviewMouseLeftButtonUp += (_, _) => _draggingSessionId = null;
            slider.LostMouseCapture += (_, _) => { if (string.Equals(_draggingSessionId, sid, StringComparison.OrdinalIgnoreCase)) _draggingSessionId = null; };
            slider.ValueChanged += (_, e) =>
            {
                if (_updating) return;
                pctText.Text = $"{Math.Round(e.NewValue)}%";
                _audio.SetSessionVolume(sid, (float)(e.NewValue / 100.0));
            };

            var muteIconHost = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = CoveIcons.Create(session.IsMuted ? CoveIcons.SpeakerMute : CoveIcons.SpeakerHigh, 12, session.IsMuted ? "StateDangerBrush" : "TextSecondaryBrush")
            };

            var muteBtn = new Button
            {
                Content = muteIconHost,
                Width = 24,
                Height = 24,
                Padding = new Thickness(0),
                ToolTip = session.IsMuted ? "Unmute" : "Mute"
            };
            muteBtn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
            muteBtn.Click += (_, _) => _audio.ToggleSessionMute(sid);

            Grid.SetColumn(nameLbl, 1);
            Grid.SetColumn(slider, 2);
            Grid.SetColumn(pctText, 3);
            Grid.SetColumn(muteBtn, 4);
            row.Children.Add(iconVisual);
            row.Children.Add(nameLbl);
            row.Children.Add(slider);
            row.Children.Add(pctText);
            row.Children.Add(muteBtn);

            return new MixerRowRef(row, slider, pctText, muteBtn, muteIconHost, session.IsMuted);
        }

        private static Grid MakeHeader(string title, string rightVal, out TextBlock valueText)
        {
            var g = new Grid { Margin = new Thickness(2, 0, 2, 0) };
            var lbl = new TextBlock { Text = title, FontSize = 11.5, FontWeight = FontWeights.SemiBold };
            lbl.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
            lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            valueText = new TextBlock { Text = rightVal, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            valueText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            Typography.SetNumeralAlignment(valueText, FontNumeralAlignment.Tabular);
            g.Children.Add(lbl);
            g.Children.Add(valueText);
            return g;
        }

        private sealed class MixerRowRef(Grid root, Slider slider, TextBlock percentText, Button muteButton, Border muteIconHost, bool initialMuted)
        {
            public Grid Root { get; } = root;
            public Slider Slider { get; } = slider;
            public TextBlock PercentText { get; } = percentText;
            public Button MuteButton { get; } = muteButton;
            public Border MuteIconHost { get; } = muteIconHost;
            public bool LastMuted { get; set; } = initialMuted;
        }
    }
}
