using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Verre.Core.Config;
using Verre.Core.Contracts;
using Verre.Core.Lyrics;
using Verre.Core.Physics;
using Verre.DesignSystem.Controls;

namespace Verre.Modules.MediaNotch;

/// <summary>
/// Verre's signature move: a whisper-quiet center island embedded in the top bar
/// that morphs fluidly downward via damped-spring physics into album art, scrubber,
/// playback controls, and live synced LRCLIB lyrics.
/// </summary>
public sealed class MediaNotchWidget : ITopBarWidget
{
    private readonly IMediaService _media;
    private readonly ILyricsProvider _lyrics;
    private readonly ISettingsStore _settingsStore;

    private readonly Border _pillBorder;
    private readonly Image _miniArt;
    private readonly Border _miniArtHost;
    private readonly Ellipse _statusDot;
    private readonly TextBlock _compactLabel;
    private readonly DispatcherTimer _hoverOpenTimer;

    private MediaSnapshot _snapshot = MediaSnapshot.Empty;
    private LyricsDocument _lyricsDoc = LyricsDocument.NotFound;
    private string _lyricsTrackKey = string.Empty;
    private CancellationTokenSource? _lyricsCts;
    private MediaNotchFlyout? _flyout;

    public string Id => "media-notch";
    public string DisplayName => "Living Media & Lyrics Notch";
    public TopBarZone Zone => TopBarZone.Center;
    public int Order => 0;

    public MediaNotchWidget(IMediaService media, ILyricsProvider lyrics, ISettingsStore settingsStore)
    {
        _media = media;
        _lyrics = lyrics;
        _settingsStore = settingsStore;

        _miniArt = new Image { Width = 16, Height = 16, Stretch = Stretch.UniformToFill };
        RenderOptions.SetBitmapScalingMode(_miniArt, BitmapScalingMode.HighQuality);

        _miniArtHost = new Border
        {
            Width = 16,
            Height = 16,
            CornerRadius = new CornerRadius(4),
            ClipToBounds = true,
            Margin = new Thickness(0, 0, 7, 0),
            Child = _miniArt,
            Visibility = Visibility.Collapsed
        };

        _statusDot = new Ellipse
        {
            Width = 6,
            Height = 6,
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        _statusDot.SetResourceReference(Shape.FillProperty, "TextMutedBrush");

        _compactLabel = new TextBlock
        {
            Text = string.Empty,
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            MaxWidth = 210,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush(Color.FromRgb(242, 245, 250))
        };
        _compactLabel.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");

        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        content.Children.Add(_miniArtHost);
        content.Children.Add(_statusDot);
        content.Children.Add(_compactLabel);

        _pillBorder = new Border
        {
            MinWidth = 44,
            Height = 22,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(11),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center,
            Child = content
        };
        _pillBorder.SetResourceReference(Border.BackgroundProperty, "GlassNotchFill");
        _pillBorder.SetResourceReference(Border.BorderBrushProperty, "SpecularRimBrush");

        _hoverOpenTimer = new DispatcherTimer();
        _hoverOpenTimer.Tick += (_, _) =>
        {
            _hoverOpenTimer.Stop();
            if (_pillBorder.IsMouseOver)
                OpenFlyout();
        };

        _pillBorder.MouseEnter += (_, _) =>
        {
            if (!_settingsStore.Current.Notch.ExpandOnHover) return;
            _hoverOpenTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(_settingsStore.Current.Notch.HoverExpandDelayMs, 50, 600));
            _hoverOpenTimer.Start();
        };
        _pillBorder.MouseLeave += (_, _) => _hoverOpenTimer.Stop();
        _pillBorder.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            _hoverOpenTimer.Stop();
            if (_flyout is { IsVisible: true })
                _flyout.AnimateClose(SpringConfig.NotchClose);
            else
                OpenFlyout();
        };
    }

    public object CreateView() => _pillBorder;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _media.MediaChanged += OnMediaChanged;
        _settingsStore.SettingsChanged += OnSettingsChanged;
        await _media.StartAsync(cancellationToken);
        _pillBorder.Dispatcher.Invoke(() => ApplySnapshot(_media.Current));
    }

    private void OnSettingsChanged(object? sender, ShellSettings settings)
    {
        _pillBorder.Dispatcher.BeginInvoke(() => ApplySnapshot(_snapshot));
    }

    private void OnMediaChanged(object? sender, MediaSnapshot snapshot)
    {
        _pillBorder.Dispatcher.BeginInvoke(() => ApplySnapshot(snapshot));
    }

    private void ApplySnapshot(MediaSnapshot snap)
    {
        _snapshot = snap;

        if (!snap.HasSession)
        {
            _miniArtHost.Visibility = Visibility.Collapsed;
            _compactLabel.Visibility = Visibility.Collapsed;
            _statusDot.Margin = new Thickness(0);
            _statusDot.Opacity = 0.45;
            _statusDot.SetResourceReference(Shape.FillProperty, "TextMutedBrush");

            bool hiddenIdle = _settingsStore.Current.Notch.IdleMode == NotchIdleMode.HiddenUntilActive;
            _pillBorder.Opacity = hiddenIdle ? 0.16 : 0.85;
            _pillBorder.MinWidth = 36;
            _pillBorder.ToolTip = "No media playing · Click to open";
        }
        else
        {
            _pillBorder.Opacity = 1.0;
            _pillBorder.MinWidth = 96;
            _compactLabel.Visibility = Visibility.Visible;
            _compactLabel.Text = string.IsNullOrWhiteSpace(snap.Artist)
                ? snap.Title
                : $"{snap.Title} · {snap.Artist}";
            _pillBorder.ToolTip = _compactLabel.Text;

            var bmp = BitmapHelper.FromBytes(snap.ThumbnailBytes, decodePixelWidth: 48);
            if (bmp is not null)
            {
                _miniArt.Source = bmp;
                _miniArtHost.Visibility = Visibility.Visible;
                _statusDot.Visibility = Visibility.Collapsed;
            }
            else
            {
                _miniArtHost.Visibility = Visibility.Collapsed;
                _statusDot.Visibility = Visibility.Visible;
                _statusDot.Margin = new Thickness(0, 0, 6, 0);
                _statusDot.Opacity = 1.0;
                _statusDot.SetResourceReference(Shape.FillProperty, snap.IsPlaying ? "AccentBrush" : "TextSecondaryBrush");
            }

            TriggerLyricsFetchIfNeeded(snap);
        }

        _flyout?.UpdateMedia(snap, _lyricsDoc);
    }

    private void TriggerLyricsFetchIfNeeded(MediaSnapshot snap)
    {
        if (!_settingsStore.Current.Notch.EnableSyncedLyrics || !snap.HasSession)
            return;

        string key = $"{snap.Artist}||{snap.Title}";
        if (string.Equals(key, _lyricsTrackKey, StringComparison.OrdinalIgnoreCase))
            return;

        _lyricsTrackKey = key;
        _lyricsDoc = LyricsDocument.NotFound;
        _lyricsCts?.Cancel();
        _lyricsCts?.Dispose();
        _lyricsCts = new CancellationTokenSource();
        var ct = _lyricsCts.Token;

        _ = Task.Run(async () =>
        {
            var doc = await _lyrics.GetLyricsAsync(snap.Title, snap.Artist, snap.Album, snap.Duration, ct);
            if (ct.IsCancellationRequested) return;
            _lyricsDoc = doc;
            _ = _pillBorder.Dispatcher.BeginInvoke(() => _flyout?.UpdateMedia(_snapshot, _lyricsDoc));
        }, ct);
    }

    private void OpenFlyout()
    {
        if (_flyout is null)
            _flyout = new MediaNotchFlyout(_media);

        _flyout.UpdateMedia(_snapshot, _lyricsDoc);

        var screenPt = _pillBorder.PointToScreen(new Point(_pillBorder.ActualWidth / 2.0, _pillBorder.ActualHeight));
        var source = PresentationSource.FromVisual(_pillBorder);
        double dpiX = source?.CompositionTarget?.TransformFromDevice.M11 ?? 1.0;
        double dpiY = source?.CompositionTarget?.TransformFromDevice.M22 ?? 1.0;

        _flyout.ShowAnchoredBelow(screenPt.X * dpiX, (screenPt.Y * dpiY) + 4, SpringConfig.NotchOpen);
    }

    public void Dispose()
    {
        _hoverOpenTimer.Stop();
        _lyricsCts?.Cancel();
        _lyricsCts?.Dispose();
        _media.MediaChanged -= OnMediaChanged;
        _settingsStore.SettingsChanged -= OnSettingsChanged;
        _flyout?.Dispatcher.Invoke(() => _flyout?.Close());
    }

    private sealed class MediaNotchFlyout : FluidFlyoutWindow
    {
        private readonly IMediaService _media;
        private readonly Image _coverImage;
        private readonly TextBlock _coverFallbackGlyph;
        private readonly TextBlock _titleText;
        private readonly TextBlock _artistText;
        private readonly TextBlock _playPauseGlyph;
        private readonly Slider _seekSlider;
        private readonly TextBlock _elapsedText;
        private readonly TextBlock _durationText;
        private readonly TextBlock _lyricPrev;
        private readonly TextBlock _lyricCurrent;
        private readonly TextBlock _lyricNext;
        private readonly Border _lyricsContainer;
        private readonly DispatcherTimer _tickTimer;

        private MediaSnapshot _current = MediaSnapshot.Empty;
        private LyricsDocument _lyrics = LyricsDocument.NotFound;
        private bool _isDraggingSeek;

        public MediaNotchFlyout(IMediaService media)
        {
            _media = media;

            var root = new StackPanel { Width = 340 };

            // Top row: album art + metadata + playback buttons
            var header = new Grid();
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            _coverImage = new Image { Width = 52, Height = 52, Stretch = Stretch.UniformToFill };
            RenderOptions.SetBitmapScalingMode(_coverImage, BitmapScalingMode.HighQuality);

            _coverFallbackGlyph = new TextBlock
            {
                Text = "\uE8D6", // Music note
                FontSize = 20,
                Foreground = new SolidColorBrush(Color.FromRgb(165, 178, 198)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            _coverFallbackGlyph.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcons");

            var artGrid = new Grid();
            artGrid.Children.Add(_coverFallbackGlyph);
            artGrid.Children.Add(_coverImage);

            var artBorder = new Border
            {
                Width = 52,
                Height = 52,
                CornerRadius = new CornerRadius(10),
                ClipToBounds = true,
                Background = new SolidColorBrush(Color.FromArgb(26, 255, 255, 255)),
                Child = artGrid
            };
            header.Children.Add(artBorder);

            var meta = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 8, 0) };
            _titleText = new TextBlock
            {
                Text = "Nothing playing",
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(245, 247, 250)),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            _titleText.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");

            _artistText = new TextBlock
            {
                Text = "Start audio in Spotify, Chrome, or VLC",
                FontSize = 11.5,
                Margin = new Thickness(0, 2, 0, 0),
                Foreground = new SolidColorBrush(Color.FromRgb(165, 176, 195)),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            _artistText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
            meta.Children.Add(_titleText);
            meta.Children.Add(_artistText);
            Grid.SetColumn(meta, 1);
            header.Children.Add(meta);

            var controls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            controls.Children.Add(MakeTransportButton("\uE892", "Previous", () => _ = _media.PreviousAsync()));
            var playBtn = MakeTransportButton("\uE768", "Play / Pause", () => _ = _media.TogglePlayPauseAsync(), out _playPauseGlyph, primary: true);
            controls.Children.Add(playBtn);
            controls.Children.Add(MakeTransportButton("\uE893", "Next", () => _ = _media.NextAsync()));
            Grid.SetColumn(controls, 2);
            header.Children.Add(controls);

            root.Children.Add(header);

            // Progress scrubber with tabular timestamps
            var seekGrid = new Grid { Margin = new Thickness(0, 10, 0, 0) };
            seekGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
            seekGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            seekGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });

            _elapsedText = MakeTimeLabel("0:00", HorizontalAlignment.Left);
            _durationText = MakeTimeLabel("0:00", HorizontalAlignment.Right);

            _seekSlider = new Slider { Minimum = 0, Maximum = 100, Value = 0, Margin = new Thickness(6, 0, 6, 0) };
            _seekSlider.SetResourceReference(FrameworkElement.StyleProperty, "LiquidSliderStyle");
            _seekSlider.PreviewMouseLeftButtonDown += (_, _) => _isDraggingSeek = true;
            _seekSlider.PreviewMouseLeftButtonUp += (_, _) =>
            {
                _isDraggingSeek = false;
                if (_current.Duration > TimeSpan.Zero)
                {
                    var target = TimeSpan.FromSeconds(_seekSlider.Value);
                    _ = _media.SeekAsync(target);
                }
            };

            Grid.SetColumn(_seekSlider, 1);
            Grid.SetColumn(_durationText, 2);
            seekGrid.Children.Add(_elapsedText);
            seekGrid.Children.Add(_seekSlider);
            seekGrid.Children.Add(_durationText);
            root.Children.Add(seekGrid);

            // Hairline divider + Synced Lyrics region
            var div = new Border { Height = 1, Margin = new Thickness(2, 10, 2, 8), Background = new SolidColorBrush(Color.FromArgb(26, 255, 255, 255)) };
            root.Children.Add(div);

            var lyricsStack = new StackPanel();
            _lyricPrev = new TextBlock
            {
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromArgb(120, 210, 220, 235)),
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(4, 0, 4, 2)
            };
            _lyricCurrent = new TextBlock
            {
                Text = "Synced lyrics appear here while playing",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(245, 247, 250)),
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(4, 2, 4, 2)
            };
            _lyricNext = new TextBlock
            {
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromArgb(145, 210, 220, 235)),
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(4, 2, 4, 0)
            };
            lyricsStack.Children.Add(_lyricPrev);
            lyricsStack.Children.Add(_lyricCurrent);
            lyricsStack.Children.Add(_lyricNext);

            _lyricsContainer = new Border
            {
                Padding = new Thickness(4, 2, 4, 2),
                Child = lyricsStack
            };
            root.Children.Add(_lyricsContainer);

            SetFlyoutContent(root, new CornerRadius(18), new Thickness(14), (Brush)Application.Current.FindResource("GlassNotchFill"));

            _tickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _tickTimer.Tick += (_, _) => UpdateTimelineAndLyrics();
            IsVisibleChanged += (_, _) =>
            {
                if (IsVisible) _tickTimer.Start();
                else _tickTimer.Stop();
            };
        }

        public void UpdateMedia(MediaSnapshot snap, LyricsDocument lyrics)
        {
            _current = snap;
            _lyrics = lyrics;

            if (!snap.HasSession)
            {
                _titleText.Text = "Nothing playing";
                _artistText.Text = "Play audio in any Windows app";
                _coverImage.Source = null;
                _coverFallbackGlyph.Visibility = Visibility.Visible;
                _playPauseGlyph.Text = "\uE768";
                _seekSlider.IsEnabled = false;
                _seekSlider.Value = 0;
                _elapsedText.Text = "0:00";
                _durationText.Text = "0:00";
                _lyricPrev.Text = string.Empty;
                _lyricCurrent.Text = "Synced lyrics appear automatically";
                _lyricNext.Text = string.Empty;
                return;
            }

            _titleText.Text = snap.Title;
            _artistText.Text = string.IsNullOrWhiteSpace(snap.Artist) ? snap.Album : snap.Artist;
            _playPauseGlyph.Text = snap.IsPlaying ? "\uE769" : "\uE768";

            var bmp = BitmapHelper.FromBytes(snap.ThumbnailBytes, decodePixelWidth: 128);
            _coverImage.Source = bmp;
            _coverFallbackGlyph.Visibility = bmp is null ? Visibility.Visible : Visibility.Collapsed;

            _seekSlider.IsEnabled = snap.Duration > TimeSpan.Zero;
            if (snap.Duration > TimeSpan.Zero)
            {
                _seekSlider.Maximum = snap.Duration.TotalSeconds;
                _durationText.Text = FormatTime(snap.Duration);
            }

            UpdateTimelineAndLyrics();
        }

        private void UpdateTimelineAndLyrics()
        {
            if (!_current.HasSession) return;

            var pos = _current.EstimatedPosition;
            if (!_isDraggingSeek && _current.Duration > TimeSpan.Zero)
            {
                _seekSlider.Value = Math.Clamp(pos.TotalSeconds, 0, _current.Duration.TotalSeconds);
            }
            _elapsedText.Text = FormatTime(pos);

            if (_lyrics.IsSynced && _lyrics.SyncedLines.Count > 0)
            {
                int idx = _lyrics.FindActiveLineIndex(pos);
                _lyricPrev.Text = idx > 0 ? _lyrics.SyncedLines[idx - 1].Text : string.Empty;
                _lyricCurrent.Text = idx >= 0 ? _lyrics.SyncedLines[idx].Text : _lyrics.SyncedLines[0].Text;
                _lyricNext.Text = idx + 1 < _lyrics.SyncedLines.Count ? _lyrics.SyncedLines[idx + 1].Text : string.Empty;
            }
            else if (_lyrics.Found && !string.IsNullOrWhiteSpace(_lyrics.PlainText))
            {
                _lyricPrev.Text = string.Empty;
                var firstLine = _lyrics.PlainText.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? string.Empty;
                _lyricCurrent.Text = firstLine;
                _lyricNext.Text = "Unsynced lyrics";
            }
            else
            {
                _lyricPrev.Text = string.Empty;
                _lyricCurrent.Text = "No synced lyrics found for this track";
                _lyricNext.Text = string.Empty;
            }
        }

        private static TextBlock MakeTimeLabel(string text, HorizontalAlignment align)
        {
            var tb = new TextBlock
            {
                Text = text,
                FontSize = 10.5,
                HorizontalAlignment = align,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = new SolidColorBrush(Color.FromRgb(165, 176, 195))
            };
            Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);
            return tb;
        }

        private static Button MakeTransportButton(string glyph, string tooltip, Action onClick, bool primary = false) =>
            MakeTransportButton(glyph, tooltip, onClick, out _, primary);

        private static Button MakeTransportButton(string glyph, string tooltip, Action onClick, out TextBlock glyphText, bool primary = false)
        {
            glyphText = new TextBlock
            {
                Text = glyph,
                FontSize = primary ? 14 : 12,
                Foreground = new SolidColorBrush(Color.FromRgb(245, 247, 250)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            glyphText.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcons");

            var btn = new Button
            {
                Content = glyphText,
                Width = primary ? 32 : 26,
                Height = primary ? 32 : 26,
                Margin = new Thickness(2, 0, 2, 0),
                Padding = new Thickness(0),
                ToolTip = tooltip,
                Background = primary ? new SolidColorBrush(Color.FromArgb(32, 255, 255, 255)) : Brushes.Transparent
            };
            btn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
            btn.Click += (_, _) => onClick();
            return btn;
        }

        private static string FormatTime(TimeSpan ts) =>
            ts.TotalHours >= 1 ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}" : $"{ts.Minutes}:{ts.Seconds:D2}";
    }
}
