using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Verre.Core.Config;
using Verre.Core.Contracts;
using Verre.Core.Focus;
using Verre.Core.Lyrics;
using Verre.Core.Physics;
using Verre.DesignSystem.Controls;
using Verre.DesignSystem.Motion;

namespace Verre.Modules.MediaNotch;

/// <summary>
/// Verre's signature Living Center Notch embedded in the Top Bar:
/// - Unified Liquid Glass OSD (Volume, Brightness, Workspace Switch, Auto-Tile, CapsLock, Toasts)
/// - Live Windows SMTC media controls + LRCLIB synced lyrics
/// - Cross-workspace File Drop Shelf (drag files onto the notch to carry across workspaces)
/// - Built-in Focus / Pomodoro countdown timer
/// </summary>
public sealed class MediaNotchWidget : ITopBarWidget
{
    private enum NotchTab { Media, Shelf, Focus }

    private readonly IMediaService _media;
    private readonly ILyricsProvider _lyrics;
    private readonly IOsdBus _osd;
    private readonly FocusTimerEngine _focusTimer;
    private readonly ISettingsStore _settingsStore;

    private readonly Border _pillBorder;
    private readonly ScaleTransform _pillScale = new(1.0, 1.0);
    private readonly SpringHost _pillSpringHost = new();
    private readonly DampedSpring _pillPulseSpring = new(1.0, SpringConfig.OsdMorph);
    private readonly Image _miniArt;
    private readonly Border _miniArtHost;
    private readonly Ellipse _statusDot;
    private readonly TextBlock _osdGlyph;
    private readonly TextBlock _compactLabel;
    private readonly Border _osdProgressTrack;
    private readonly Border _osdProgressFill;
    private readonly TextBlock _focusPillBadge;
    private readonly DispatcherTimer _hoverOpenTimer;
    private readonly DispatcherTimer _osdHideTimer;
    private readonly DispatcherTimer _focusTickTimer;

    private readonly List<string> _shelfFiles = new();
    private MediaSnapshot _snapshot = MediaSnapshot.Empty;
    private LyricsDocument _lyricsDoc = LyricsDocument.NotFound;
    private string _lyricsTrackKey = string.Empty;
    private CancellationTokenSource? _lyricsCts;
    private OsdNotification? _activeOsd;
    private NotchTab _activeTab = NotchTab.Media;
    private MediaNotchFlyout? _flyout;

    public string Id => "media-notch";
    public string DisplayName => "Living Center Notch (Media · OSD · Shelf · Focus)";
    public TopBarZone Zone => TopBarZone.Center;
    public int Order => 0;

    public MediaNotchWidget(
        IMediaService media,
        ILyricsProvider lyrics,
        IOsdBus osd,
        FocusTimerEngine focusTimer,
        ISettingsStore settingsStore)
    {
        _media = media;
        _lyrics = lyrics;
        _osd = osd;
        _focusTimer = focusTimer;
        _settingsStore = settingsStore;

        _miniArt = new Image { Width = 18, Height = 18, Stretch = Stretch.UniformToFill };
        RenderOptions.SetBitmapScalingMode(_miniArt, BitmapScalingMode.HighQuality);

        _miniArtHost = new Border
        {
            Width = 18,
            Height = 18,
            CornerRadius = new CornerRadius(5),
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

        _osdGlyph = new TextBlock
        {
            FontSize = 11.5,
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush(Color.FromRgb(245, 247, 250)),
            Visibility = Visibility.Collapsed
        };
        _osdGlyph.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcons");

        _compactLabel = new TextBlock
        {
            Text = string.Empty,
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            MaxWidth = 220,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush(Color.FromRgb(242, 245, 250))
        };
        _compactLabel.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        Typography.SetNumeralAlignment(_compactLabel, FontNumeralAlignment.Tabular);

        _osdProgressFill = new Border
        {
            Height = 4,
            Width = 0,
            CornerRadius = new CornerRadius(2),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        _osdProgressFill.SetResourceReference(Border.BackgroundProperty, "AccentBrush");

        _osdProgressTrack = new Border
        {
            Width = 54,
            Height = 4,
            CornerRadius = new CornerRadius(2),
            Margin = new Thickness(8, 0, 2, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Color.FromArgb(46, 255, 255, 255)),
            Child = _osdProgressFill,
            Visibility = Visibility.Collapsed
        };

        _focusPillBadge = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        _focusPillBadge.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _focusPillBadge.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        Typography.SetNumeralAlignment(_focusPillBadge, FontNumeralAlignment.Tabular);

        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        content.Children.Add(_osdGlyph);
        content.Children.Add(_miniArtHost);
        content.Children.Add(_statusDot);
        content.Children.Add(_compactLabel);
        content.Children.Add(_osdProgressTrack);
        content.Children.Add(_focusPillBadge);

        _pillBorder = new Border
        {
            MinWidth = 48,
            Height = 26,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(13),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            AllowDrop = true,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransform = _pillScale,
            RenderTransformOrigin = new Point(0.5, 0.5),
            Child = content
        };
        _pillBorder.SetResourceReference(Border.BackgroundProperty, "GlassNotchFill");
        _pillBorder.SetResourceReference(Border.BorderBrushProperty, "SpecularRimBrush");

        // Dragging files onto the Top Bar Center Notch blooms the File Drop Shelf immediately!
        _pillBorder.DragEnter += (_, e) =>
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effects = DragDropEffects.Copy;
                _activeTab = NotchTab.Shelf;
                OpenFlyout();
            }
        };
        _pillBorder.Drop += (_, e) => HandleFileDrop(e);

        _hoverOpenTimer = new DispatcherTimer();
        _hoverOpenTimer.Tick += (_, _) =>
        {
            _hoverOpenTimer.Stop();
            if (_pillBorder.IsMouseOver)
                OpenFlyout();
        };

        _osdHideTimer = new DispatcherTimer();
        _osdHideTimer.Tick += (_, _) =>
        {
            _osdHideTimer.Stop();
            _activeOsd = null;
            RefreshPillState();
        };

        _focusTickTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _focusTickTimer.Tick += (_, _) =>
        {
            if (_focusTimer.IsRunning)
            {
                _focusTimer.Tick(TimeSpan.FromSeconds(1));
                RefreshPillState();
                _flyout?.RefreshFocus();
            }
        };

        _focusTimer.PhaseCompleted += (_, finishedPhase) =>
        {
            _pillBorder.Dispatcher.BeginInvoke(() =>
            {
                System.Media.SystemSounds.Asterisk.Play();
                _osd.Publish(new OsdNotification(
                    OsdKind.Toast,
                    "\uE823",
                    finishedPhase == FocusPhase.Focus ? "Focus session complete! Time for a break." : "Break finished · Ready to focus",
                    DurationMs: 2600));
                RefreshPillState();
                _flyout?.RefreshFocus();
            });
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
        _osd.Notified += OnOsdNotified;
        await _media.StartAsync(cancellationToken);
        _pillBorder.Dispatcher.Invoke(() =>
        {
            ApplySnapshot(_media.Current);
            _focusTickTimer.Start();
        });
    }

    private void OnOsdNotified(object? sender, OsdNotification notification)
    {
        if (!_settingsStore.Current.Osd.Enabled) return;

        _pillBorder.Dispatcher.BeginInvoke(() =>
        {
            _activeOsd = notification;
            RefreshPillState();

            // Elastic 120Hz notch pop when OSD arrives
            _pillPulseSpring.SnapTo(0.92);
            _pillSpringHost.Animate(_pillPulseSpring, 1.0, s =>
            {
                _pillScale.ScaleX = s;
                _pillScale.ScaleY = 0.96 + (0.04 * s);
            }, SpringConfig.OsdMorph);

            _osdHideTimer.Stop();
            _osdHideTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(notification.DurationMs, 500, 4000));
            _osdHideTimer.Start();
        });
    }

    private void OnSettingsChanged(object? sender, ShellSettings settings) =>
        _pillBorder.Dispatcher.BeginInvoke(RefreshPillState);

    private void OnMediaChanged(object? sender, MediaSnapshot snapshot) =>
        _pillBorder.Dispatcher.BeginInvoke(() => ApplySnapshot(snapshot));

    private void ApplySnapshot(MediaSnapshot snap)
    {
        _snapshot = snap;
        if (snap.HasSession)
            TriggerLyricsFetchIfNeeded(snap);

        RefreshPillState();
        _flyout?.UpdateMedia(snap, _lyricsDoc);
    }

    private void RefreshPillState()
    {
        // Priority 1: Unified Liquid Glass OSD
        if (_activeOsd is { } osd)
        {
            _pillBorder.Opacity = 1.0;
            _pillBorder.MinWidth = 112;
            _miniArtHost.Visibility = Visibility.Collapsed;
            _statusDot.Visibility = Visibility.Collapsed;
            _focusPillBadge.Visibility = Visibility.Collapsed;

            _osdGlyph.Text = osd.IconGlyph;
            _osdGlyph.Visibility = Visibility.Visible;
            _compactLabel.Text = osd.Title;
            _compactLabel.Visibility = Visibility.Visible;

            if (osd.Progress01 is double prog)
            {
                _osdProgressTrack.Visibility = Visibility.Visible;
                _osdProgressFill.Width = Math.Clamp(prog, 0.0, 1.0) * 54.0;
            }
            else
            {
                _osdProgressTrack.Visibility = Visibility.Collapsed;
            }
            return;
        }

        _osdGlyph.Visibility = Visibility.Collapsed;
        _osdProgressTrack.Visibility = Visibility.Collapsed;

        // Focus badge (shown alongside media or standalone when running)
        var focusSnap = _focusTimer.Snapshot;
        bool focusActive = focusSnap.Phase != FocusPhase.Idle;
        if (focusActive)
        {
            _focusPillBadge.Text = focusSnap.Phase == FocusPhase.Break
                ? $"Break {focusSnap.FormattedRemaining}"
                : focusSnap.FormattedRemaining;
            _focusPillBadge.Visibility = Visibility.Visible;
        }
        else
        {
            _focusPillBadge.Visibility = Visibility.Collapsed;
        }

        // Priority 2: Active Media session
        if (_snapshot.HasSession)
        {
            _pillBorder.Opacity = 1.0;
            _pillBorder.MinWidth = 96;
            _compactLabel.Visibility = Visibility.Visible;
            _compactLabel.Text = string.IsNullOrWhiteSpace(_snapshot.Artist)
                ? _snapshot.Title
                : $"{_snapshot.Title} · {_snapshot.Artist}";
            _pillBorder.ToolTip = _compactLabel.Text;

            var bmp = BitmapHelper.FromBytes(_snapshot.ThumbnailBytes, decodePixelWidth: 48);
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
                _statusDot.SetResourceReference(Shape.FillProperty, _snapshot.IsPlaying ? "AccentBrush" : "TextSecondaryBrush");
            }
            return;
        }

        _miniArtHost.Visibility = Visibility.Collapsed;

        // Priority 3: Active Focus Timer or Files Stashed on Drop Shelf
        if (focusActive)
        {
            _pillBorder.Opacity = 1.0;
            _pillBorder.MinWidth = 76;
            _statusDot.Visibility = Visibility.Visible;
            _statusDot.Margin = new Thickness(0, 0, 2, 0);
            _statusDot.Opacity = 1.0;
            _statusDot.SetResourceReference(Shape.FillProperty, focusSnap.IsRunning ? "AccentBrush" : "TextSecondaryBrush");
            _compactLabel.Visibility = Visibility.Collapsed;
            _focusPillBadge.Margin = new Thickness(4, 0, 0, 0);
            return;
        }

        if (_shelfFiles.Count > 0)
        {
            _pillBorder.Opacity = 0.96;
            _pillBorder.MinWidth = 86;
            _statusDot.Visibility = Visibility.Collapsed;
            _osdGlyph.Text = "\uE8B7";
            _osdGlyph.Visibility = Visibility.Visible;
            _compactLabel.Text = $"{_shelfFiles.Count} on shelf";
            _compactLabel.Visibility = Visibility.Visible;
            _pillBorder.ToolTip = "Click to drag files out of Drop Shelf";
            return;
        }

        // Priority 4: Whisper-quiet idle pill
        _compactLabel.Visibility = Visibility.Collapsed;
        _statusDot.Visibility = Visibility.Visible;
        _statusDot.Margin = new Thickness(0);
        _statusDot.Opacity = 0.45;
        _statusDot.SetResourceReference(Shape.FillProperty, "TextMutedBrush");

        bool hiddenIdle = _settingsStore.Current.Notch.IdleMode == NotchIdleMode.HiddenUntilActive;
        _pillBorder.Opacity = hiddenIdle ? 0.16 : 0.85;
        _pillBorder.MinWidth = 36;
        _pillBorder.ToolTip = "Living Notch · Click for Media, Drop Shelf, or Focus Timer";
    }

    private void HandleFileDrop(DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] dropped) return;

        int added = 0;
        foreach (string path in dropped)
        {
            if ((File.Exists(path) || Directory.Exists(path)) &&
                !_shelfFiles.Contains(path, StringComparer.OrdinalIgnoreCase))
            {
                _shelfFiles.Add(path);
                added++;
            }
        }

        if (added > 0)
        {
            _activeTab = NotchTab.Shelf;
            RefreshPillState();
            _flyout?.SelectTab(NotchTab.Shelf);
            _flyout?.RefreshShelf();
        }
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
            _flyout = new MediaNotchFlyout(_media, _focusTimer, _shelfFiles, () =>
            {
                RefreshPillState();
            }, HandleFileDrop);

        _flyout.UpdateMedia(_snapshot, _lyricsDoc);
        _flyout.RefreshShelf();
        _flyout.RefreshFocus();
        _flyout.SelectTab(_activeTab);

        var screenPt = _pillBorder.PointToScreen(new Point(_pillBorder.ActualWidth / 2.0, _pillBorder.ActualHeight));
        var source = PresentationSource.FromVisual(_pillBorder);
        double dpiX = source?.CompositionTarget?.TransformFromDevice.M11 ?? 1.0;
        double dpiY = source?.CompositionTarget?.TransformFromDevice.M22 ?? 1.0;

        _flyout.ShowAnchoredBelow(screenPt.X * dpiX, (screenPt.Y * dpiY) + 4, SpringConfig.NotchOpen);
    }

    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _hoverOpenTimer.Stop();
        _osdHideTimer.Stop();
        _focusTickTimer.Stop();
        _pillSpringHost.Dispose();
        try { _lyricsCts?.Cancel(); } catch { }
        _lyricsCts?.Dispose();
        _lyricsCts = null;
        _media.MediaChanged -= OnMediaChanged;
        _settingsStore.SettingsChanged -= OnSettingsChanged;
        _osd.Notified -= OnOsdNotified;
        if (_flyout is { } flyout && !flyout.Dispatcher.HasShutdownStarted && !flyout.Dispatcher.HasShutdownFinished)
        {
            try { flyout.Dispatcher.Invoke(() => { if (flyout.IsLoaded) flyout.Close(); }); } catch { }
        }
        _flyout = null;
    }

    private sealed class MediaNotchFlyout : FluidFlyoutWindow
    {
        private readonly IMediaService _media;
        private readonly FocusTimerEngine _focus;
        private readonly List<string> _shelfFiles;
        private readonly Action _onShelfChanged;

        private readonly Dictionary<NotchTab, Border> _tabPills = new();
        private readonly UIElement _mediaView;
        private readonly UIElement _shelfView;
        private readonly UIElement _focusView;

        // Media controls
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
        private readonly DispatcherTimer _tickTimer;

        // Shelf controls
        private readonly StackPanel _shelfList;
        private readonly TextBlock _shelfCountLabel;

        // Focus controls
        private readonly TextBlock _focusTimeLabel;
        private readonly TextBlock _focusPhaseLabel;
        private readonly Border _focusProgressFill;
        private readonly Button _focusStartPauseBtn;
        private readonly TextBlock _focusSessionsLabel;

        private MediaSnapshot _current = MediaSnapshot.Empty;
        private LyricsDocument _lyrics = LyricsDocument.NotFound;
        private bool _isDraggingSeek;

        public MediaNotchFlyout(
            IMediaService media,
            FocusTimerEngine focus,
            List<string> shelfFiles,
            Action onShelfChanged,
            Action<DragEventArgs> onDrop)
        {
            _media = media;
            _focus = focus;
            _shelfFiles = shelfFiles;
            _onShelfChanged = onShelfChanged;

            AllowDrop = true;
            DragOver += (_, e) =>
            {
                if (e.Data.GetDataPresent(DataFormats.FileDrop))
                    e.Effects = DragDropEffects.Copy;
            };
            Drop += (_, e) => onDrop(e);

            var root = new StackPanel { Width = 348 };

            // Top Segmented Tab Switcher (Media | Shelf | Focus)
            var tabRow = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            tabRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            tabRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
            tabRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            tabRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
            tabRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var tMedia = MakeTabPill(NotchTab.Media, "\uE8D6", "Media");
            var tShelf = MakeTabPill(NotchTab.Shelf, "\uE8B7", "Drop Shelf");
            var tFocus = MakeTabPill(NotchTab.Focus, "\uE823", "Focus");
            Grid.SetColumn(tMedia, 0);
            Grid.SetColumn(tShelf, 2);
            Grid.SetColumn(tFocus, 4);
            tabRow.Children.Add(tMedia);
            tabRow.Children.Add(tShelf);
            tabRow.Children.Add(tFocus);
            root.Children.Add(tabRow);

            // --- TAB 1: MEDIA + SYNCED LYRICS ---
            var mediaPanel = new StackPanel();
            var header = new Grid();
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            _coverImage = new Image { Width = 52, Height = 52, Stretch = Stretch.UniformToFill };
            RenderOptions.SetBitmapScalingMode(_coverImage, BitmapScalingMode.HighQuality);

            _coverFallbackGlyph = new TextBlock
            {
                Text = "\uE8D6",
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
                Width = 52, Height = 52,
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
            meta.Children.Add(_titleText);
            meta.Children.Add(_artistText);
            Grid.SetColumn(meta, 1);
            header.Children.Add(meta);

            var controls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            controls.Children.Add(MakeTransportButton("\uE892", "Previous", () => _ = _media.PreviousAsync()));
            controls.Children.Add(MakeTransportButton("\uE768", "Play / Pause", () => _ = _media.TogglePlayPauseAsync(), out _playPauseGlyph, primary: true));
            controls.Children.Add(MakeTransportButton("\uE893", "Next", () => _ = _media.NextAsync()));
            Grid.SetColumn(controls, 2);
            header.Children.Add(controls);
            mediaPanel.Children.Add(header);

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
                    _ = _media.SeekAsync(TimeSpan.FromSeconds(_seekSlider.Value));
            };

            Grid.SetColumn(_seekSlider, 1);
            Grid.SetColumn(_durationText, 2);
            seekGrid.Children.Add(_elapsedText);
            seekGrid.Children.Add(_seekSlider);
            seekGrid.Children.Add(_durationText);
            mediaPanel.Children.Add(seekGrid);

            mediaPanel.Children.Add(new Border { Height = 1, Margin = new Thickness(2, 10, 2, 8), Background = new SolidColorBrush(Color.FromArgb(26, 255, 255, 255)) });

            _lyricPrev = new TextBlock { FontSize = 11.5, Foreground = new SolidColorBrush(Color.FromArgb(120, 210, 220, 235)), TextTrimming = TextTrimming.CharacterEllipsis, TextAlignment = TextAlignment.Center, Margin = new Thickness(4, 0, 4, 2) };
            _lyricCurrent = new TextBlock { Text = "Synced lyrics appear here while playing", FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(245, 247, 250)), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(4, 2, 4, 2) };
            _lyricNext = new TextBlock { FontSize = 11.5, Foreground = new SolidColorBrush(Color.FromArgb(145, 210, 220, 235)), TextTrimming = TextTrimming.CharacterEllipsis, TextAlignment = TextAlignment.Center, Margin = new Thickness(4, 2, 4, 0) };
            mediaPanel.Children.Add(_lyricPrev);
            mediaPanel.Children.Add(_lyricCurrent);
            mediaPanel.Children.Add(_lyricNext);
            _mediaView = mediaPanel;

            // --- TAB 2: FILE DROP SHELF ---
            var shelfPanel = new StackPanel();
            var dropZone = new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Color.FromArgb(55, 255, 255, 255)),
                Background = new SolidColorBrush(Color.FromArgb(18, 255, 255, 255)),
                Padding = new Thickness(10, 10, 10, 10),
                Margin = new Thickness(0, 0, 0, 8)
            };
            _shelfCountLabel = new TextBlock
            {
                Text = "Drop files here to carry across workspaces · Drag chips out into any app",
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromRgb(185, 196, 212)),
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center
            };
            dropZone.Child = _shelfCountLabel;
            shelfPanel.Children.Add(dropZone);

            _shelfList = new StackPanel();
            var shelfScroller = new ScrollViewer { MaxHeight = 140, Content = _shelfList };
            shelfScroller.SetResourceReference(FrameworkElement.StyleProperty, "LiquidThinScrollViewer");
            shelfPanel.Children.Add(shelfScroller);

            var shelfActions = new Grid { Margin = new Thickness(0, 8, 0, 0) };
            shelfActions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            shelfActions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
            shelfActions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var dragAllBtn = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 6, 10, 6),
                Cursor = Cursors.Hand,
                Background = new SolidColorBrush(Color.FromArgb(42, 91, 164, 255)),
                Child = new TextBlock
                {
                    Text = "Drag All Files Out",
                    FontSize = 11.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromRgb(245, 247, 250)),
                    HorizontalAlignment = HorizontalAlignment.Center
                }
            };
            dragAllBtn.MouseMove += (_, e) =>
            {
                if (e.LeftButton == MouseButtonState.Pressed && _shelfFiles.Count > 0)
                {
                    CloseOnDeactivate = false;
                    try
                    {
                        var data = new DataObject(DataFormats.FileDrop, _shelfFiles.ToArray());
                        DragDrop.DoDragDrop(dragAllBtn, data, DragDropEffects.Copy | DragDropEffects.Move);
                    }
                    finally { CloseOnDeactivate = true; }
                }
            };

            var clearShelfBtn = MakeNotchPillButton("Clear", () =>
            {
                _shelfFiles.Clear();
                RefreshShelf();
                _onShelfChanged();
            });
            Grid.SetColumn(clearShelfBtn, 2);
            shelfActions.Children.Add(dragAllBtn);
            shelfActions.Children.Add(clearShelfBtn);
            shelfPanel.Children.Add(shelfActions);
            _shelfView = shelfPanel;

            // --- TAB 3: FOCUS / POMODORO TIMER ---
            var focusPanel = new StackPanel();
            _focusPhaseLabel = new TextBlock
            {
                Text = "Focus Session",
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromRgb(165, 178, 198)),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            _focusTimeLabel = new TextBlock
            {
                Text = "25:00",
                FontSize = 36,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(245, 247, 250)),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 2, 0, 6)
            };
            _focusTimeLabel.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
            Typography.SetNumeralAlignment(_focusTimeLabel, FontNumeralAlignment.Tabular);

            _focusProgressFill = new Border
            {
                Height = 5,
                Width = 0,
                CornerRadius = new CornerRadius(2.5),
                HorizontalAlignment = HorizontalAlignment.Left
            };
            _focusProgressFill.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
            var focusTrack = new Border
            {
                Width = 310,
                Height = 5,
                CornerRadius = new CornerRadius(2.5),
                Background = new SolidColorBrush(Color.FromArgb(35, 255, 255, 255)),
                Margin = new Thickness(0, 0, 0, 10),
                Child = _focusProgressFill
            };

            var presetRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 10) };
            presetRow.Children.Add(MakeNotchPillButton("25 / 5", () => { _focus.SetPreset(25, 5); RefreshFocus(); _onShelfChanged(); }));
            presetRow.Children.Add(MakeNotchPillButton("50 / 10", () => { _focus.SetPreset(50, 10); RefreshFocus(); _onShelfChanged(); }));
            presetRow.Children.Add(MakeNotchPillButton("15 / 3", () => { _focus.SetPreset(15, 3); RefreshFocus(); _onShelfChanged(); }));

            var focusBtnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
            _focusStartPauseBtn = MakeNotchPillButton("Start Focus", () =>
            {
                _focus.TogglePause();
                RefreshFocus();
                _onShelfChanged();
            }, accent: true);
            var resetBtn = MakeNotchPillButton("Reset", () =>
            {
                _focus.Reset();
                RefreshFocus();
                _onShelfChanged();
            });
            focusBtnRow.Children.Add(_focusStartPauseBtn);
            focusBtnRow.Children.Add(resetBtn);

            _focusSessionsLabel = new TextBlock
            {
                Text = "0 sessions completed today",
                FontSize = 10.5,
                Foreground = new SolidColorBrush(Color.FromRgb(134, 146, 165)),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 8, 0, 0)
            };

            focusPanel.Children.Add(_focusPhaseLabel);
            focusPanel.Children.Add(_focusTimeLabel);
            focusPanel.Children.Add(focusTrack);
            focusPanel.Children.Add(presetRow);
            focusPanel.Children.Add(focusBtnRow);
            focusPanel.Children.Add(_focusSessionsLabel);
            _focusView = focusPanel;

            root.Children.Add(_mediaView);
            root.Children.Add(_shelfView);
            root.Children.Add(_focusView);

            SetFlyoutContent(root, new CornerRadius(18), new Thickness(14), (Brush)Application.Current.FindResource("GlassNotchFill"));
            SelectTab(NotchTab.Media);

            _tickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _tickTimer.Tick += (_, _) => UpdateTimelineAndLyrics();
            IsVisibleChanged += (_, _) =>
            {
                if (IsVisible) _tickTimer.Start();
                else _tickTimer.Stop();
            };
        }

        private Border MakeTabPill(NotchTab tab, string glyph, string label)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
            var ico = new TextBlock { Text = glyph, FontSize = 11, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center, Foreground = new SolidColorBrush(Color.FromRgb(220, 228, 240)) };
            ico.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcons");
            var txt = new TextBlock { Text = label, FontSize = 11, FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center, Foreground = new SolidColorBrush(Color.FromRgb(236, 240, 248)) };
            sp.Children.Add(ico);
            sp.Children.Add(txt);

            var pill = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(6, 5, 6, 5),
                Cursor = Cursors.Hand,
                Child = sp
            };
            pill.MouseLeftButtonUp += (_, e) => { e.Handled = true; SelectTab(tab); };
            _tabPills[tab] = pill;
            return pill;
        }

        public void SelectTab(NotchTab tab)
        {
            _mediaView.Visibility = tab == NotchTab.Media ? Visibility.Visible : Visibility.Collapsed;
            _shelfView.Visibility = tab == NotchTab.Shelf ? Visibility.Visible : Visibility.Collapsed;
            _focusView.Visibility = tab == NotchTab.Focus ? Visibility.Visible : Visibility.Collapsed;

            foreach (var kv in _tabPills)
            {
                kv.Value.Background = kv.Key == tab
                    ? new SolidColorBrush(Color.FromArgb(46, 255, 255, 255))
                    : new SolidColorBrush(Color.FromArgb(14, 255, 255, 255));
            }
        }

        public void RefreshShelf()
        {
            _shelfList.Children.Clear();
            _shelfCountLabel.Text = _shelfFiles.Count == 0
                ? "Drop files onto the top notch or here · Drag them out into any app"
                : $"{_shelfFiles.Count} item{(_shelfFiles.Count == 1 ? "" : "s")} stashed · Drag any item out";

            for (int i = 0; i < _shelfFiles.Count; i++)
            {
                string path = _shelfFiles[i];
                var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var ico = new TextBlock
                {
                    Text = Directory.Exists(path) ? "\uE8B7" : "\uE8A5",
                    FontSize = 12,
                    Foreground = new SolidColorBrush(Color.FromRgb(180, 194, 215)),
                    VerticalAlignment = VerticalAlignment.Center
                };
                ico.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcons");

                var name = new TextBlock
                {
                    Text = System.IO.Path.GetFileName(path),
                    FontSize = 12,
                    Foreground = new SolidColorBrush(Color.FromRgb(242, 245, 250)),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                    ToolTip = path
                };
                Grid.SetColumn(name, 1);

                var removeBtn = new Button
                {
                    Content = new TextBlock { Text = "\uE711", FontSize = 10, FontFamily = new FontFamily("Segoe Fluent Icons"), Foreground = new SolidColorBrush(Color.FromRgb(170, 180, 198)) },
                    Padding = new Thickness(5, 3, 5, 3),
                    ToolTip = "Remove from shelf"
                };
                removeBtn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
                removeBtn.Click += (_, _) =>
                {
                    _shelfFiles.Remove(path);
                    RefreshShelf();
                    _onShelfChanged();
                };
                Grid.SetColumn(removeBtn, 2);

                row.Children.Add(ico);
                row.Children.Add(name);
                row.Children.Add(removeBtn);

                var chip = new Border
                {
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(8, 5, 6, 5),
                    Margin = new Thickness(0, 2, 0, 2),
                    Background = new SolidColorBrush(Color.FromArgb(22, 255, 255, 255)),
                    Cursor = Cursors.Hand,
                    Child = row
                };
                chip.MouseMove += (_, e) =>
                {
                    if (e.LeftButton == MouseButtonState.Pressed)
                    {
                        CloseOnDeactivate = false;
                        try
                        {
                            var data = new DataObject(DataFormats.FileDrop, new[] { path });
                            DragDrop.DoDragDrop(chip, data, DragDropEffects.Copy | DragDropEffects.Move);
                        }
                        finally { CloseOnDeactivate = true; }
                    }
                };
                _shelfList.Children.Add(chip);
            }
        }

        public void RefreshFocus()
        {
            var snap = _focus.Snapshot;
            _focusTimeLabel.Text = snap.FormattedRemaining;
            _focusPhaseLabel.Text = snap.Phase switch
            {
                FocusPhase.Focus => snap.IsRunning ? "Deep Focus" : "Focus (Paused)",
                FocusPhase.Break => snap.IsRunning ? "Short Break" : "Break Ready",
                _ => "Focus Timer"
            };
            _focusProgressFill.Width = snap.Progress01 * 310.0;
            _focusStartPauseBtn.Content = snap.IsRunning ? "Pause" : snap.Phase == FocusPhase.Break ? "Start Break" : "Start Focus";
            _focusSessionsLabel.Text = $"{snap.CompletedSessions} session{(snap.CompletedSessions == 1 ? "" : "s")} completed";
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
                _seekSlider.Value = Math.Clamp(pos.TotalSeconds, 0, _current.Duration.TotalSeconds);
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
                _lyricCurrent.Text = _lyrics.PlainText.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? string.Empty;
                _lyricNext.Text = "Unsynced lyrics";
            }
            else
            {
                _lyricPrev.Text = string.Empty;
                _lyricCurrent.Text = "No synced lyrics found for this track";
                _lyricNext.Text = string.Empty;
            }
        }

        private static Button MakeNotchPillButton(string text, Action onClick, bool accent = false)
        {
            var btn = new Button
            {
                Content = text,
                FontSize = 11.5,
                FontWeight = accent ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = new SolidColorBrush(Color.FromRgb(245, 247, 250)),
                Padding = new Thickness(12, 6, 12, 6),
                Margin = new Thickness(3, 0, 3, 0),
                Background = accent
                    ? new SolidColorBrush(Color.FromArgb(62, 91, 164, 255))
                    : new SolidColorBrush(Color.FromArgb(24, 255, 255, 255))
            };
            btn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
            btn.Click += (_, _) => onClick();
            return btn;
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
