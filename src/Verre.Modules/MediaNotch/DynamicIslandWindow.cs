using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Verre.Core.Config;
using Verre.Core.Contracts;
using Verre.Core.Focus;
using Verre.Core.Lyrics;
using Verre.Core.Physics;
using Verre.DesignSystem.Controls;
using Verre.DesignSystem.Motion;
using WpfClipboard = System.Windows.Clipboard;
using WpfPath = System.Windows.Shapes.Path;

namespace Verre.Modules.MediaNotch;

/// <summary>
/// True single-surface 120Hz spring-morphing macOS Notch &amp; Dynamic Island host.
/// Physically animates width, height, and corner radius of ONE continuous obsidian capsule
/// anchored flush to the top-center of the screen with concave MacBook-style ears (or floating pill).
/// Transparent areas outside the capsule remain 100% click-through.
/// </summary>
public sealed class DynamicIslandWindow : Window
{
    public enum IslandView { Media, Tools, Shelf, Focus }

    private const double HostWindowWidth = 468;
    private const double HostWindowHeight = 310;
    private const double ExpandedWidth = 424;

    private readonly IMediaService _media;
    private readonly IAudioMixerService _audio;
    private readonly IPrivacyMonitorService _privacy;
    private readonly IScreenCaptureService _capture;
    private readonly IShellActions _actions;
    private readonly IOsdBus _osd;
    private readonly FocusTimerEngine _focus;
    private readonly ISettingsStore _settingsStore;
    private readonly List<string> _shelfFiles;

    // 120Hz single-surface morph springs
    private readonly SpringHost _springHost = new();
    private readonly DampedSpring _widthSpring = new(142, SpringConfig.NotchOpen);
    private readonly DampedSpring _heightSpring = new(30, SpringConfig.NotchOpen);
    private readonly DampedSpring _radiusSpring = new(14, SpringConfig.NotchOpen);
    private readonly DampedSpring _expandSpring = new(0, SpringConfig.NotchOpen);

    // Capsule chrome & concave MacBook top ears
    private readonly Grid _capsuleAssembly;
    private readonly WpfPath _leftEar;
    private readonly WpfPath _rightEar;
    private readonly Border _capsuleBorder;
    private readonly Border _ambientWash;

    // Compact live strip
    private readonly Grid _compactStrip;
    private readonly Border _miniArtHost;
    private readonly Image _miniArt;
    private readonly Border _osdIconHost;
    private readonly TextBlock _compactLabel;
    private readonly Border _osdProgressTrack;
    private readonly Border _osdProgressFill;
    private readonly StackPanel _eqBarsPanel;
    private readonly Border[] _eqBars = new Border[4];
    private readonly Ellipse _privacyMicDot;
    private readonly Ellipse _privacyCamDot;
    private readonly TextBlock _focusCompactBadge;
    private readonly Border _idleNotchIndicator;

    // Expanded unified surface
    private readonly Grid _expandedContainer;
    private readonly StackPanel _headerStatusStack;
    private readonly Dictionary<IslandView, Border> _modeButtons = new();
    private readonly UIElement _mediaView;
    private readonly UIElement _toolsView;
    private readonly UIElement _shelfView;
    private readonly UIElement _focusView;

    // Media controls
    private readonly Image _coverImage;
    private readonly Border _coverFallback;
    private readonly TextBlock _titleText;
    private readonly TextBlock _artistText;
    private readonly StackPanel _sessionSwitcherRow;
    private readonly Border _playPauseIconHost;
    private readonly Slider _seekSlider;
    private readonly TextBlock _elapsedText;
    private readonly TextBlock _durationText;
    private readonly Border _lyricsContainer;
    private readonly TextBlock _lyricPrev;
    private readonly TextBlock _lyricCurrent;
    private readonly TextBlock _lyricNext;

    // Tools controls
    private readonly Border _micToolTile;
    private readonly TextBlock _micToolLabel;
    private readonly Border _micToolIconHost;

    // Shelf controls
    private readonly StackPanel _shelfList;
    private readonly TextBlock _shelfStatusText;

    // Focus controls
    private readonly TextBlock _focusPhaseLabel;
    private readonly TextBlock _focusTimeLabel;
    private readonly Border _focusProgressFill;
    private readonly Button _focusStartPauseBtn;
    private readonly TextBlock _focusSessionsLabel;

    // Timers
    private readonly DispatcherTimer _hoverOpenTimer;
    private readonly DispatcherTimer _hoverCloseTimer;
    private readonly DispatcherTimer _tickTimer;
    private readonly DispatcherTimer _eqTimer;
    private readonly Random _eqRng = new(42);

    private MediaSnapshot _mediaSnap = MediaSnapshot.Empty;
    private LyricsDocument _lyricsDoc = LyricsDocument.NotFound;
    private PrivacyStatusSnapshot _privacySnap = PrivacyStatusSnapshot.Empty;
    private OsdNotification? _activeOsd;
    private IslandView _activeView = IslandView.Tools;
    private bool _isExpanded;
    private bool _isDraggingSeek;
    private bool _isDraggingOut;
    private bool _isFullscreenHidden;
    private bool _isClosed;
    private bool _manualTabSelected;
    private string _lastArtColorKey = string.Empty;

    public DynamicIslandWindow(
        IMediaService media,
        IAudioMixerService audio,
        IPrivacyMonitorService privacy,
        IScreenCaptureService capture,
        IShellActions actions,
        IOsdBus osd,
        FocusTimerEngine focus,
        ISettingsStore settingsStore,
        List<string> shelfFiles)
    {
        _media = media;
        _audio = audio;
        _privacy = privacy;
        _capture = capture;
        _actions = actions;
        _osd = osd;
        _focus = focus;
        _settingsStore = settingsStore;
        _shelfFiles = shelfFiles;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        Width = HostWindowWidth;
        Height = HostWindowHeight;
        UseLayoutRounding = true;
        AllowDrop = true;

        var notchSurface = new SolidColorBrush(Color.FromRgb(8, 9, 12));
        notchSurface.Freeze();

        // Concave MacBook-style ears seamlessly blending the obsidian notch into the top screen edge
        _leftEar = new WpfPath
        {
            Width = 10,
            Height = 10,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Right,
            Fill = notchSurface,
            Data = Geometry.Parse("M 10,0 L 10,10 A 10,10 0 0 0 0,0 Z"),
            IsHitTestVisible = false
        };
        _rightEar = new WpfPath
        {
            Width = 10,
            Height = 10,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Left,
            Fill = notchSurface,
            Data = Geometry.Parse("M 0,0 L 0,10 A 10,10 0 0 1 10,0 Z"),
            IsHitTestVisible = false
        };

        // Subtle radial ambient wash (updated from album artwork in media view)
        _ambientWash = new Border
        {
            IsHitTestVisible = false,
            Opacity = 0.0
        };

        // --- COMPACT STRIP (visible when collapsed) ---
        _miniArt = new Image { Width = 18, Height = 18, Stretch = Stretch.UniformToFill };
        RenderOptions.SetBitmapScalingMode(_miniArt, BitmapScalingMode.HighQuality);
        _miniArtHost = new Border
        {
            Width = 18,
            Height = 18,
            CornerRadius = new CornerRadius(4.5),
            ClipToBounds = true,
            Margin = new Thickness(0, 0, 7, 0),
            Child = _miniArt,
            Visibility = Visibility.Collapsed
        };

        _osdIconHost = new Border
        {
            Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };

        _compactLabel = new TextBlock
        {
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            MaxWidth = 148,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        _compactLabel.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _compactLabel.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextPrimary");
        Typography.SetNumeralAlignment(_compactLabel, FontNumeralAlignment.Tabular);

        _osdProgressFill = new Border
        {
            Height = 3.5,
            Width = 0,
            CornerRadius = new CornerRadius(1.75),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        _osdProgressFill.SetResourceReference(Border.BackgroundProperty, "AccentBrush");

        _osdProgressTrack = new Border
        {
            Width = 54,
            Height = 3.5,
            CornerRadius = new CornerRadius(1.75),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Color.FromArgb(44, 255, 255, 255)),
            Child = _osdProgressFill,
            Visibility = Visibility.Collapsed
        };

        // Animated 4-bar audio equalizer (only ticks when actively playing!)
        _eqBarsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            Height = 12,
            Visibility = Visibility.Collapsed
        };
        for (int i = 0; i < 4; i++)
        {
            var bar = new Border
            {
                Width = 2,
                Height = 4 + (i % 2) * 4,
                CornerRadius = new CornerRadius(1),
                Margin = new Thickness(i == 0 ? 0 : 1.5, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Bottom
            };
            bar.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
            _eqBars[i] = bar;
            _eqBarsPanel.Children.Add(bar);
        }

        _privacyMicDot = new Ellipse
        {
            Width = 6,
            Height = 6,
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            ToolTip = "Microphone active"
        };
        _privacyMicDot.SetResourceReference(Shape.FillProperty, "PrivacyMicBrush");

        _privacyCamDot = new Ellipse
        {
            Width = 6,
            Height = 6,
            Margin = new Thickness(5, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            ToolTip = "Camera active"
        };
        _privacyCamDot.SetResourceReference(Shape.FillProperty, "PrivacyCamBrush");

        _focusCompactBadge = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(7, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        _focusCompactBadge.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _focusCompactBadge.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        Typography.SetNumeralAlignment(_focusCompactBadge, FontNumeralAlignment.Tabular);

        _idleNotchIndicator = new Border
        {
            Width = 28,
            Height = 3,
            CornerRadius = new CornerRadius(1.5),
            Background = new SolidColorBrush(Color.FromArgb(42, 255, 255, 255)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var compactRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        compactRow.Children.Add(_osdIconHost);
        compactRow.Children.Add(_miniArtHost);
        compactRow.Children.Add(_compactLabel);
        compactRow.Children.Add(_osdProgressTrack);
        compactRow.Children.Add(_eqBarsPanel);
        compactRow.Children.Add(_focusCompactBadge);
        compactRow.Children.Add(_privacyMicDot);
        compactRow.Children.Add(_privacyCamDot);

        _compactStrip = new Grid
        {
            Height = 30,
            Margin = new Thickness(12, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Top
        };
        _compactStrip.Children.Add(_idleNotchIndicator);
        _compactStrip.Children.Add(compactRow);

        // --- EXPANDED UNIFIED CONTENT ---
        _expandedContainer = new Grid
        {
            Opacity = 0,
            IsHitTestVisible = false,
            Margin = new Thickness(16, 12, 16, 14)
        };
        _expandedContainer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _expandedContainer.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var headerBar = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        headerBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _headerStatusStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        headerBar.Children.Add(_headerStatusStack);

        var modeStrip = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        modeStrip.Children.Add(MakeModeIconButton(IslandView.Media, VerreIcons.Music, "Now Playing"));
        modeStrip.Children.Add(MakeModeIconButton(IslandView.Tools, VerreIcons.Sparkles, "Quick Tools"));
        modeStrip.Children.Add(MakeModeIconButton(IslandView.Shelf, VerreIcons.Folder, "Drop Shelf"));
        modeStrip.Children.Add(MakeModeIconButton(IslandView.Focus, VerreIcons.Timer, "Focus Timer"));
        Grid.SetColumn(modeStrip, 1);
        headerBar.Children.Add(modeStrip);
        _expandedContainer.Children.Add(headerBar);

        _mediaView = BuildMediaView(
            out _coverImage, out _coverFallback, out _titleText, out _artistText,
            out _sessionSwitcherRow, out _playPauseIconHost, out _seekSlider,
            out _elapsedText, out _durationText, out _lyricsContainer,
            out _lyricPrev, out _lyricCurrent, out _lyricNext);

        _toolsView = BuildToolsView(out _micToolTile, out _micToolLabel, out _micToolIconHost);
        _shelfView = BuildShelfView(out _shelfList, out _shelfStatusText);
        _focusView = BuildFocusView(out _focusPhaseLabel, out _focusTimeLabel, out _focusProgressFill, out _focusStartPauseBtn, out _focusSessionsLabel);

        var bodyHost = new Grid();
        bodyHost.Children.Add(_mediaView);
        bodyHost.Children.Add(_toolsView);
        bodyHost.Children.Add(_shelfView);
        bodyHost.Children.Add(_focusView);
        Grid.SetRow(bodyHost, 1);
        _expandedContainer.Children.Add(bodyHost);

        // Capsule inner composition
        var capsuleContent = new Grid { ClipToBounds = true };
        capsuleContent.Children.Add(_ambientWash);
        capsuleContent.Children.Add(_compactStrip);
        capsuleContent.Children.Add(_expandedContainer);

        _capsuleBorder = new Border
        {
            Width = 142,
            Height = 30,
            Background = notchSurface,
            CornerRadius = new CornerRadius(0, 0, 14, 14),
            BorderThickness = new Thickness(0),
            ClipToBounds = true,
            Cursor = Cursors.Hand,
            Child = capsuleContent
        };
        _capsuleBorder.SetResourceReference(Border.BorderBrushProperty, "NotchBorderBrush");

        // Assemble [LeftEar][Capsule][RightEar] centered horizontally at top
        _capsuleAssembly = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top
        };
        _capsuleAssembly.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _capsuleAssembly.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _capsuleAssembly.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        Grid.SetColumn(_leftEar, 0);
        Grid.SetColumn(_capsuleBorder, 1);
        Grid.SetColumn(_rightEar, 2);
        _capsuleAssembly.Children.Add(_leftEar);
        _capsuleAssembly.Children.Add(_capsuleBorder);
        _capsuleAssembly.Children.Add(_rightEar);

        // Root grid has Background = null so every pixel outside the obsidian capsule is 100% click-through!
        var root = new Grid { Background = null };
        root.Children.Add(_capsuleAssembly);
        Content = root;

        // Timers
        _hoverOpenTimer = new DispatcherTimer();
        _hoverOpenTimer.Tick += (_, _) =>
        {
            _hoverOpenTimer.Stop();
            if (_capsuleBorder.IsMouseOver && !_isExpanded)
                Expand(autoSelectContext: true);
        };

        _hoverCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        _hoverCloseTimer.Tick += (_, _) =>
        {
            _hoverCloseTimer.Stop();
            if (!_capsuleBorder.IsMouseOver && _isExpanded && !_isDraggingSeek && !_isDraggingOut)
                Collapse();
        };

        _tickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _tickTimer.Tick += (_, _) => UpdateTimelineAndLyrics();

        _eqTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(95) };
        _eqTimer.Tick += (_, _) => AnimateEqualizerBars();

        // Interactions on the obsidian capsule
        _capsuleBorder.MouseEnter += (_, _) =>
        {
            _hoverCloseTimer.Stop();
            if (!_isExpanded && _settingsStore.Current.Notch.ExpandOnHover)
            {
                _hoverOpenTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(_settingsStore.Current.Notch.HoverExpandDelayMs, 60, 500));
                _hoverOpenTimer.Start();
            }
        };

        _capsuleBorder.MouseLeave += (_, _) =>
        {
            _hoverOpenTimer.Stop();
            if (_isExpanded && !_isDraggingSeek && !_isDraggingOut)
                _hoverCloseTimer.Start();
        };

        _capsuleBorder.MouseLeftButtonUp += (_, e) =>
        {
            if (!_isExpanded)
            {
                e.Handled = true;
                _hoverOpenTimer.Stop();
                Expand(autoSelectContext: true);
            }
        };

        // Middle-click toggles Play/Pause immediately from compact notch
        _capsuleBorder.MouseDown += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Middle && _mediaSnap.HasSession)
            {
                e.Handled = true;
                _ = _media.TogglePlayPauseAsync();
            }
        };

        // Scroll wheel over compact notch adjusts master volume smoothly
        _capsuleBorder.MouseWheel += (_, e) =>
        {
            if (!_isExpanded)
            {
                e.Handled = true;
                _audio.AdjustMasterVolume(e.Delta > 0 ? 0.04f : -0.04f);
            }
        };

        // Drag files anywhere over the notch -> immediately bloom Drop Shelf!
        DragEnter += (_, e) =>
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effects = DragDropEffects.Copy;
                _hoverCloseTimer.Stop();
                SelectView(IslandView.Shelf, manual: true);
                if (!_isExpanded) Expand(autoSelectContext: false);
            }
        };
        DragOver += (_, e) =>
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
                e.Effects = DragDropEffects.Copy;
        };
        Drop += (_, e) => HandleFileDrop(e);

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && _isExpanded)
                Collapse();
        };

        Deactivated += (_, _) =>
        {
            if (_isExpanded && !_isDraggingOut && !_capsuleBorder.IsMouseOver)
                Collapse();
        };

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != 0)
                WindowEffectsBridge.Current?.ApplyToolWindowStyle(hwnd, noActivate: true);
            RepositionAndStyle();
        };

        SelectView(IslandView.Tools, manual: false);
    }

    public void RepositionAndStyle()
    {
        if (_isClosed) return;

        var mon = WindowEffectsBridge.Current?.GetPrimaryMonitor();
        double scale = mon is not null ? Math.Max(0.5, mon.DpiScale) : 1.0;
        double screenLeft = mon is not null ? mon.BoundsPx.Left / scale : 0;
        double screenTop = mon is not null ? mon.BoundsPx.Top / scale : 0;
        double screenWidth = mon is not null ? mon.BoundsPx.Width / scale : SystemParameters.PrimaryScreenWidth;

        bool isMacNotch = _settingsStore.Current.Notch.Style == NotchVisualStyle.MacNotch;
        Left = screenLeft + ((screenWidth - HostWindowWidth) / 2.0);
        Top = isMacNotch ? screenTop : screenTop + 3;

        _leftEar.Visibility = isMacNotch ? Visibility.Visible : Visibility.Collapsed;
        _rightEar.Visibility = isMacNotch ? Visibility.Visible : Visibility.Collapsed;
        _capsuleBorder.BorderThickness = isMacNotch ? new Thickness(0, 0, 0, 1) : new Thickness(1);

        double barH = Math.Clamp(_settingsStore.Current.TopBar.HeightPx, 26, 44);
        _compactStrip.Height = isMacNotch ? barH : Math.Max(24, barH - 4);

        RefreshVisualState(animate: false);
    }

    public void SetFullscreenHidden(bool hidden)
    {
        _isFullscreenHidden = hidden;
        Dispatcher.BeginInvoke(() =>
        {
            if (!_settingsStore.Current.TopBar.HideOnFullscreen) return;
            if (hidden)
            {
                _eqTimer.Stop();
                _tickTimer.Stop();
                Hide();
            }
            else if (!_isClosed)
            {
                Show();
                RepositionAndStyle();
                UpdateEqTimerState();
            }
        });
    }

    public void UpdateMedia(MediaSnapshot snap, LyricsDocument lyrics)
    {
        _mediaSnap = snap;
        _lyricsDoc = lyrics;
        UpdateMediaUi();
        UpdateEqTimerState();
        RefreshVisualState(animate: true);
    }

    public void UpdatePrivacy(PrivacyStatusSnapshot snap)
    {
        _privacySnap = snap;
        UpdatePrivacyUi();
        RefreshVisualState(animate: true);
    }

    public void SetActiveOsd(OsdNotification? osd)
    {
        _activeOsd = osd;
        RefreshVisualState(animate: true);
    }

    public void RefreshFocus()
    {
        var snap = _focus.Snapshot;
        _focusTimeLabel.Text = snap.FormattedRemaining;
        _focusPhaseLabel.Text = snap.Phase switch
        {
            FocusPhase.Focus => snap.IsRunning ? "Deep Focus" : "Focus Paused",
            FocusPhase.Break => snap.IsRunning ? "Short Break" : "Break Ready",
            _ => "Focus Timer"
        };
        _focusProgressFill.Width = snap.Progress01 * 384.0;
        _focusStartPauseBtn.Content = snap.IsRunning ? "Pause" : snap.Phase == FocusPhase.Break ? "Start Break" : "Start Focus";
        _focusSessionsLabel.Text = snap.CompletedSessions == 0
            ? "Ready when you are"
            : $"{snap.CompletedSessions} session{(snap.CompletedSessions == 1 ? "" : "s")} completed today";
        RefreshVisualState(animate: true);
    }

    public void RefreshShelf()
    {
        _shelfList.Children.Clear();
        _shelfStatusText.Text = _shelfFiles.Count == 0
            ? "Drop files here or click Stash Clipboard to carry items across workspaces"
            : $"{_shelfFiles.Count} item{(_shelfFiles.Count == 1 ? "" : "s")} ready · Drag any chip out into another app";

        foreach (string path in _shelfFiles.ToList())
        {
            _shelfList.Children.Add(BuildShelfChip(path));
        }
        RefreshVisualState(animate: true);
    }

    public void Expand(bool autoSelectContext)
    {
        if (_isClosed) return;

        if (autoSelectContext && !_manualTabSelected)
        {
            if (_mediaSnap.HasSession)
                SelectView(IslandView.Media, manual: false);
            else if (_focus.Snapshot.Phase != FocusPhase.Idle)
                SelectView(IslandView.Focus, manual: false);
            else if (_shelfFiles.Count > 0)
                SelectView(IslandView.Shelf, manual: false);
            else
                SelectView(IslandView.Tools, manual: false);
        }

        _isExpanded = true;
        RefreshHeaderStatus();
        RefreshSessionSwitcher();
        UpdateMediaUi();
        UpdatePrivacyUi();
        _tickTimer.Start();

        _expandedContainer.IsHitTestVisible = true;
        AnimateCapsuleGeometry(SpringConfig.NotchOpen);
    }

    public void Collapse()
    {
        if (!_isExpanded) return;
        _isExpanded = false;
        _manualTabSelected = false;
        _tickTimer.Stop();
        _expandedContainer.IsHitTestVisible = false;
        AnimateCapsuleGeometry(SpringConfig.NotchClose);
    }

    private void SelectView(IslandView view, bool manual)
    {
        _activeView = view;
        if (manual) _manualTabSelected = true;

        _mediaView.Visibility = view == IslandView.Media ? Visibility.Visible : Visibility.Collapsed;
        _toolsView.Visibility = view == IslandView.Tools ? Visibility.Visible : Visibility.Collapsed;
        _shelfView.Visibility = view == IslandView.Shelf ? Visibility.Visible : Visibility.Collapsed;
        _focusView.Visibility = view == IslandView.Focus ? Visibility.Visible : Visibility.Collapsed;

        foreach (var kv in _modeButtons)
        {
            kv.Value.SetResourceReference(
                Border.BackgroundProperty,
                kv.Key == view ? "NotchHoverFill" : "NotchSubtleFill");
            kv.Value.Opacity = kv.Key == view ? 1.0 : 0.65;
        }

        _ambientWash.Opacity = (view == IslandView.Media && _mediaSnap.HasSession) ? 0.24 : 0.0;

        if (_isExpanded)
            AnimateCapsuleGeometry(SpringConfig.OsdMorph);
    }

    private void RefreshVisualState(bool animate)
    {
        if (_isClosed) return;

        bool showPrivacy = _settingsStore.Current.Notch.ShowPrivacyIndicators;
        _privacyMicDot.Visibility = showPrivacy && _privacySnap.IsMicInUse ? Visibility.Visible : Visibility.Collapsed;
        _privacyCamDot.Visibility = showPrivacy && _privacySnap.IsCameraInUse ? Visibility.Visible : Visibility.Collapsed;

        var focusSnap = _focus.Snapshot;
        bool focusActive = focusSnap.Phase != FocusPhase.Idle;

        // Configure compact strip content
        if (_activeOsd is { } osd)
        {
            _idleNotchIndicator.Visibility = Visibility.Collapsed;
            _miniArtHost.Visibility = Visibility.Collapsed;
            _eqBarsPanel.Visibility = Visibility.Collapsed;
            _focusCompactBadge.Visibility = Visibility.Collapsed;

            _osdIconHost.Child = VerreIcons.CreateFixed(ResolveOsdIconPath(osd), 13, (Brush)Application.Current.FindResource("NotchTextPrimary"));
            _osdIconHost.Visibility = Visibility.Visible;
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
            _capsuleBorder.Opacity = 1.0;
        }
        else
        {
            _osdIconHost.Visibility = Visibility.Collapsed;
            _osdProgressTrack.Visibility = Visibility.Collapsed;

            if (focusActive)
            {
                _focusCompactBadge.Text = focusSnap.Phase == FocusPhase.Break
                    ? $"Break {focusSnap.FormattedRemaining}"
                    : focusSnap.FormattedRemaining;
                _focusCompactBadge.Visibility = Visibility.Visible;
            }
            else
            {
                _focusCompactBadge.Visibility = Visibility.Collapsed;
            }

            if (_mediaSnap.HasSession)
            {
                _idleNotchIndicator.Visibility = Visibility.Collapsed;
                _compactLabel.Text = _mediaSnap.Title;
                _compactLabel.Visibility = Visibility.Visible;
                _eqBarsPanel.Visibility = _mediaSnap.IsPlaying ? Visibility.Visible : Visibility.Collapsed;

                var bmp = BitmapHelper.FromBytes(_mediaSnap.ThumbnailBytes, decodePixelWidth: 48);
                if (bmp is not null)
                {
                    _miniArt.Source = bmp;
                    _miniArtHost.Visibility = Visibility.Visible;
                }
                else
                {
                    _miniArtHost.Visibility = Visibility.Collapsed;
                }
                _capsuleBorder.Opacity = 1.0;
            }
            else if (showPrivacy && (_privacySnap.IsMicInUse || _privacySnap.IsCameraInUse))
            {
                _idleNotchIndicator.Visibility = Visibility.Collapsed;
                _miniArtHost.Visibility = Visibility.Collapsed;
                _eqBarsPanel.Visibility = Visibility.Collapsed;
                string app = _privacySnap.CameraAppName ?? _privacySnap.MicAppName ?? "Live";
                _compactLabel.Text = _privacySnap.IsMicMuted ? $"{app} · Muted" : app;
                _compactLabel.Visibility = Visibility.Visible;
                _capsuleBorder.Opacity = 1.0;
            }
            else if (focusActive)
            {
                _idleNotchIndicator.Visibility = Visibility.Collapsed;
                _miniArtHost.Visibility = Visibility.Collapsed;
                _eqBarsPanel.Visibility = Visibility.Collapsed;
                _compactLabel.Visibility = Visibility.Collapsed;
                _capsuleBorder.Opacity = 1.0;
            }
            else if (_shelfFiles.Count > 0)
            {
                _idleNotchIndicator.Visibility = Visibility.Collapsed;
                _miniArtHost.Visibility = Visibility.Collapsed;
                _eqBarsPanel.Visibility = Visibility.Collapsed;
                _osdIconHost.Child = VerreIcons.CreateFixed(VerreIcons.Folder, 12.5, (Brush)Application.Current.FindResource("NotchTextSecondary"));
                _osdIconHost.Visibility = Visibility.Visible;
                _compactLabel.Text = $"{_shelfFiles.Count} on shelf";
                _compactLabel.Visibility = Visibility.Visible;
                _capsuleBorder.Opacity = 1.0;
            }
            else
            {
                _miniArtHost.Visibility = Visibility.Collapsed;
                _eqBarsPanel.Visibility = Visibility.Collapsed;
                _compactLabel.Visibility = Visibility.Collapsed;
                _idleNotchIndicator.Visibility = Visibility.Visible;

                bool hiddenIdle = _settingsStore.Current.Notch.IdleMode == NotchIdleMode.HiddenUntilActive && !_isExpanded;
                _capsuleBorder.Opacity = hiddenIdle ? 0.08 : 1.0;
            }
        }

        _leftEar.Opacity = _capsuleBorder.Opacity;
        _rightEar.Opacity = _capsuleBorder.Opacity;

        RefreshHeaderStatus();

        if (animate)
            AnimateCapsuleGeometry(_isExpanded ? SpringConfig.OsdMorph : SpringConfig.NotchClose);
        else
            SnapCapsuleGeometry();
    }

    private (double Width, double Height, double Radius) ComputeTargetGeometry()
    {
        bool isMacNotch = _settingsStore.Current.Notch.Style == NotchVisualStyle.MacNotch;
        double barH = Math.Clamp(_settingsStore.Current.TopBar.HeightPx, 26, 44);
        double compactH = isMacNotch ? barH : Math.Max(24, barH - 4);

        if (_isExpanded)
        {
            double expH = _activeView switch
            {
                IslandView.Media => HasActiveLyricsToShow() ? 228 : 174,
                IslandView.Tools => 178,
                IslandView.Shelf => _shelfFiles.Count == 0 ? 182 : Math.Min(268, 168 + (_shelfFiles.Count * 36)),
                IslandView.Focus => 206,
                _ => 182
            };
            return (ExpandedWidth, expH, 22);
        }

        double compactW;
        if (_activeOsd is not null)
            compactW = _activeOsd.Progress01.HasValue ? 236 : 196;
        else if (_mediaSnap.HasSession)
            compactW = _focus.Snapshot.Phase != FocusPhase.Idle ? 286 : 244;
        else if (_settingsStore.Current.Notch.ShowPrivacyIndicators && (_privacySnap.IsMicInUse || _privacySnap.IsCameraInUse))
            compactW = 196;
        else if (_focus.Snapshot.Phase != FocusPhase.Idle)
            compactW = 152;
        else if (_shelfFiles.Count > 0)
            compactW = 164;
        else
            compactW = isMacNotch ? 132 : 96;

        return (compactW, compactH, isMacNotch ? 13 : compactH / 2.0);
    }

    private void AnimateCapsuleGeometry(SpringConfig config)
    {
        var (tw, th, tr) = ComputeTargetGeometry();
        bool isMacNotch = _settingsStore.Current.Notch.Style == NotchVisualStyle.MacNotch;
        double targetExpand = _isExpanded ? 1.0 : 0.0;

        _springHost.RespectReduceMotion = _settingsStore.Current.Theme.RespectReduceMotion;
        _springHost.Animate(_widthSpring, tw, w => _capsuleBorder.Width = Math.Max(72, w), config);
        _springHost.Animate(_heightSpring, th, h => _capsuleBorder.Height = Math.Max(22, h), config);
        _springHost.Animate(_radiusSpring, tr, r =>
        {
            double cr = Math.Max(4, r);
            _capsuleBorder.CornerRadius = isMacNotch
                ? new CornerRadius(0, 0, cr, cr)
                : new CornerRadius(cr);
        }, config);

        _springHost.Animate(_expandSpring, targetExpand, p =>
        {
            double clamped = Math.Clamp(p, 0.0, 1.0);
            _compactStrip.Opacity = Math.Clamp(1.0 - (clamped * 2.2), 0.0, 1.0);
            _compactStrip.IsHitTestVisible = clamped < 0.25;
            _expandedContainer.Opacity = Math.Clamp((clamped - 0.18) / 0.82, 0.0, 1.0);
        }, config);
    }

    private void SnapCapsuleGeometry()
    {
        var (tw, th, tr) = ComputeTargetGeometry();
        bool isMacNotch = _settingsStore.Current.Notch.Style == NotchVisualStyle.MacNotch;
        double exp = _isExpanded ? 1.0 : 0.0;

        _widthSpring.SnapTo(tw);
        _heightSpring.SnapTo(th);
        _radiusSpring.SnapTo(tr);
        _expandSpring.SnapTo(exp);

        _capsuleBorder.Width = tw;
        _capsuleBorder.Height = th;
        _capsuleBorder.CornerRadius = isMacNotch ? new CornerRadius(0, 0, tr, tr) : new CornerRadius(tr);
        _compactStrip.Opacity = _isExpanded ? 0.0 : 1.0;
        _expandedContainer.Opacity = _isExpanded ? 1.0 : 0.0;
    }

    private void RefreshHeaderStatus()
    {
        _headerStatusStack.Children.Clear();

        if (_settingsStore.Current.Notch.ShowPrivacyIndicators && (_privacySnap.IsMicInUse || _privacySnap.IsCameraInUse))
        {
            var dot = new Ellipse
            {
                Width = 7,
                Height = 7,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            dot.SetResourceReference(Shape.FillProperty, _privacySnap.IsCameraInUse ? "PrivacyCamBrush" : "PrivacyMicBrush");

            string text = _privacySnap.IsCameraInUse
                ? $"Camera · {_privacySnap.CameraAppName}"
                : $"Mic · {_privacySnap.MicAppName}";
            var lbl = new TextBlock { Text = text, FontSize = 11, FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center };
            lbl.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextPrimary");

            _headerStatusStack.Children.Add(dot);
            _headerStatusStack.Children.Add(lbl);

            if (_privacySnap.IsMicInUse)
            {
                var muteChip = new Border
                {
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(7, 2, 7, 2),
                    Margin = new Thickness(8, 0, 0, 0),
                    Cursor = Cursors.Hand,
                    Background = _privacySnap.IsMicMuted
                        ? new SolidColorBrush(Color.FromArgb(66, 255, 100, 100))
                        : new SolidColorBrush(Color.FromArgb(30, 255, 255, 255)),
                    Child = new TextBlock
                    {
                        Text = _privacySnap.IsMicMuted ? "Unmute" : "Mute",
                        FontSize = 10.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = (Brush)Application.Current.FindResource("NotchTextPrimary")
                    }
                };
                muteChip.MouseLeftButtonUp += (_, e) => { e.Handled = true; _privacy.ToggleMicMute(); };
                _headerStatusStack.Children.Add(muteChip);
            }
            return;
        }

        string title = _activeView switch
        {
            IslandView.Media => _mediaSnap.HasSession ? "Now Playing" : "Media",
            IslandView.Tools => "Quick Actions",
            IslandView.Shelf => "Drop Shelf",
            IslandView.Focus => "Focus Timer",
            _ => "Verre"
        };
        var titleBlock = new TextBlock
        {
            Text = title,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleBlock.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        titleBlock.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextSecondary");
        _headerStatusStack.Children.Add(titleBlock);
    }

    private Border MakeModeIconButton(IslandView view, string iconPath, string tooltip)
    {
        var pill = new Border
        {
            Width = 26,
            Height = 24,
            CornerRadius = new CornerRadius(7),
            Margin = new Thickness(4, 0, 0, 0),
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            Child = VerreIcons.CreateFixed(iconPath, 12.5, (Brush)Application.Current.FindResource("NotchTextPrimary"))
        };
        pill.SetResourceReference(Border.BackgroundProperty, "NotchSubtleFill");
        pill.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            SelectView(view, manual: true);
            RefreshHeaderStatus();
        };
        _modeButtons[view] = pill;
        return pill;
    }

    private UIElement BuildMediaView(
        out Image coverImage,
        out Border coverFallback,
        out TextBlock titleText,
        out TextBlock artistText,
        out StackPanel sessionSwitcherRow,
        out Border playPauseIconHost,
        out Slider seekSlider,
        out TextBlock elapsedText,
        out TextBlock durationText,
        out Border lyricsContainer,
        out TextBlock lyricPrev,
        out TextBlock lyricCurrent,
        out TextBlock lyricNext)
    {
        var panel = new StackPanel();

        var topRow = new Grid();
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        coverImage = new Image { Width = 58, Height = 58, Stretch = Stretch.UniformToFill };
        RenderOptions.SetBitmapScalingMode(coverImage, BitmapScalingMode.HighQuality);

        coverFallback = new Border
        {
            Child = VerreIcons.CreateFixed(VerreIcons.Music, 22, (Brush)Application.Current.FindResource("NotchTextMuted")),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var artGrid = new Grid();
        artGrid.Children.Add(coverFallback);
        artGrid.Children.Add(coverImage);

        var artBorder = new Border
        {
            Width = 58,
            Height = 58,
            CornerRadius = new CornerRadius(12),
            ClipToBounds = true,
            Cursor = Cursors.Hand,
            ToolTip = "Click to focus media app",
            Child = artGrid
        };
        artBorder.SetResourceReference(Border.BackgroundProperty, "NotchSubtleFill");
        artBorder.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            _media.FocusActiveMediaApp();
            Collapse();
        };
        topRow.Children.Add(artBorder);

        var metaStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 10, 0) };
        titleText = new TextBlock
        {
            Text = "Nothing playing",
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        titleText.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
        titleText.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextPrimary");

        artistText = new TextBlock
        {
            Text = "Play audio in Spotify, Chrome, or VLC",
            FontSize = 11.5,
            Margin = new Thickness(0, 2, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        artistText.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextSecondary");

        sessionSwitcherRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 5, 0, 0),
            Visibility = Visibility.Collapsed
        };

        metaStack.Children.Add(titleText);
        metaStack.Children.Add(artistText);
        metaStack.Children.Add(sessionSwitcherRow);
        Grid.SetColumn(metaStack, 1);
        topRow.Children.Add(metaStack);

        var transport = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        transport.Children.Add(MakeMediaButton(VerreIcons.PrevFilled, "Previous", () => _ = _media.PreviousAsync(), primary: false, out _));
        transport.Children.Add(MakeMediaButton(VerreIcons.PlayFilled, "Play / Pause", () => _ = _media.TogglePlayPauseAsync(), primary: true, out playPauseIconHost));
        transport.Children.Add(MakeMediaButton(VerreIcons.NextFilled, "Next", () => _ = _media.NextAsync(), primary: false, out _));
        Grid.SetColumn(transport, 2);
        topRow.Children.Add(transport);
        panel.Children.Add(topRow);

        var seekGrid = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        seekGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
        seekGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        seekGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });

        elapsedText = MakeTimeLabel("0:00", HorizontalAlignment.Left);
        durationText = MakeTimeLabel("0:00", HorizontalAlignment.Right);

        seekSlider = new Slider { Minimum = 0, Maximum = 100, Value = 0, Margin = new Thickness(6, 0, 6, 0) };
        seekSlider.SetResourceReference(FrameworkElement.StyleProperty, "LiquidSliderStyle");
        seekSlider.PreviewMouseLeftButtonDown += (_, _) => _isDraggingSeek = true;
        seekSlider.PreviewMouseLeftButtonUp += (_, _) =>
        {
            _isDraggingSeek = false;
            if (_mediaSnap.Duration > TimeSpan.Zero)
                _ = _media.SeekAsync(TimeSpan.FromSeconds(_seekSlider.Value));
        };

        Grid.SetColumn(seekSlider, 1);
        Grid.SetColumn(durationText, 2);
        seekGrid.Children.Add(elapsedText);
        seekGrid.Children.Add(seekSlider);
        seekGrid.Children.Add(durationText);
        panel.Children.Add(seekGrid);

        // Collapsible synced lyrics drawer (hidden completely when no lyrics are found — zero empty slop!)
        lyricPrev = new TextBlock { FontSize = 10.5, TextTrimming = TextTrimming.CharacterEllipsis, TextAlignment = TextAlignment.Center, Opacity = 0.52 };
        lyricPrev.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextSecondary");
        lyricCurrent = new TextBlock { FontSize = 12.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 2, 0, 2) };
        lyricCurrent.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextPrimary");
        lyricNext = new TextBlock { FontSize = 10.5, TextTrimming = TextTrimming.CharacterEllipsis, TextAlignment = TextAlignment.Center, Opacity = 0.62 };
        lyricNext.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextSecondary");

        var lyricsStack = new StackPanel();
        lyricsStack.Children.Add(new Border { Height = 1, Margin = new Thickness(0, 8, 0, 7), Background = (Brush)Application.Current.FindResource("NotchBorderBrush") });
        lyricsStack.Children.Add(lyricPrev);
        lyricsStack.Children.Add(lyricCurrent);
        lyricsStack.Children.Add(lyricNext);

        lyricsContainer = new Border { Child = lyricsStack, Visibility = Visibility.Collapsed };
        panel.Children.Add(lyricsContainer);

        return panel;
    }

    private UIElement BuildToolsView(out Border micTile, out TextBlock micLabel, out Border micIconHost)
    {
        var grid = new Grid();
        for (int c = 0; c < 4; c++)
        {
            if (c > 0) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(7) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(7) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        void Place(UIElement el, int row, int col)
        {
            Grid.SetRow(el, row * 2);
            Grid.SetColumn(el, col * 2);
            grid.Children.Add(el);
        }

        Place(MakeToolTile(VerreIcons.Search, "Spotlight", "Alt+Space", () => { Collapse(); _actions.OpenSpotlight(); }, out _, out _), 0, 0);
        Place(MakeToolTile(VerreIcons.Clipboard, "Clipboard", "Alt+V", () => { Collapse(); _actions.OpenClipboard(); }, out _, out _), 0, 1);
        Place(MakeToolTile(VerreIcons.Note, "Scratchpad", "Alt+N", () => { Collapse(); _actions.OpenScratchpad(); }, out _, out _), 0, 2);
        micTile = MakeToolTile(VerreIcons.Mic, "Mic Live", "Toggle mute", () => _privacy.ToggleMicMute(), out micLabel, out micIconHost);
        Place(micTile, 0, 3);

        Place(MakeToolTile(VerreIcons.ScanText, "Screen OCR", "Alt+Shift+O", () => { Collapse(); _actions.StartOcrCapture(); }, out _, out _), 1, 0);
        Place(MakeToolTile(VerreIcons.Pipette, "Color Pick", "Alt+Shift+C", () => { Collapse(); _actions.StartColorPicker(); }, out _, out _), 1, 1);
        Place(MakeToolTile(VerreIcons.Crop, "Pin Region", "Alt+Shift+S", () => { Collapse(); _actions.StartRegionCapture(); }, out _, out _), 1, 2);
        Place(MakeToolTile(VerreIcons.Timer, "25m Focus", "Start timer", () =>
        {
            _focus.SetPreset(25, 5);
            if (!_focus.IsRunning) _focus.TogglePause();
            SelectView(IslandView.Focus, manual: true);
            RefreshFocus();
        }, out _, out _), 1, 3);

        return grid;
    }

    private Border MakeToolTile(string iconPath, string title, string tooltip, Action onClick, out TextBlock titleBlock, out Border iconHost)
    {
        iconHost = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = VerreIcons.CreateFixed(iconPath, 16, (Brush)Application.Current.FindResource("NotchTextPrimary"))
        };

        titleBlock = new TextBlock
        {
            Text = title,
            FontSize = 11,
            FontWeight = FontWeights.Medium,
            Margin = new Thickness(0, 6, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        titleBlock.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        titleBlock.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextPrimary");

        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(iconHost);
        stack.Children.Add(titleBlock);

        var tile = new Border
        {
            Height = 56,
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(6, 8, 6, 8),
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            Child = stack
        };
        tile.SetResourceReference(Border.BackgroundProperty, "NotchSubtleFill");
        tile.MouseEnter += (_, _) => tile.SetResourceReference(Border.BackgroundProperty, "NotchHoverFill");
        tile.MouseLeave += (_, _) =>
        {
            if (tile == _micToolTile && _privacySnap.IsMicMuted)
                tile.Background = new SolidColorBrush(Color.FromArgb(62, 255, 92, 92));
            else
                tile.SetResourceReference(Border.BackgroundProperty, "NotchSubtleFill");
        };
        tile.MouseLeftButtonUp += (_, e) => { e.Handled = true; onClick(); };
        return tile;
    }

    private UIElement BuildShelfView(out StackPanel shelfList, out TextBlock statusText)
    {
        var panel = new StackPanel();

        statusText = new TextBlock
        {
            Text = "Drop files here or stash a clipboard screenshot to carry across workspaces",
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(2, 0, 2, 8)
        };
        statusText.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextSecondary");
        panel.Children.Add(statusText);

        shelfList = new StackPanel();
        var scroller = new ScrollViewer { MaxHeight = 128, Content = shelfList };
        scroller.SetResourceReference(FrameworkElement.StyleProperty, "LiquidThinScrollViewer");
        panel.Children.Add(scroller);

        var actionsRow = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        actionsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actionsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        actionsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actionsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        actionsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actionsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        actionsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var dragAll = MakeIslandActionPill("Drag All Out", accent: true, () => { });
        dragAll.MouseMove += (_, e) =>
        {
            if (e.LeftButton == MouseButtonState.Pressed && _shelfFiles.Count > 0)
            {
                _isDraggingOut = true;
                try
                {
                    var data = new DataObject(DataFormats.FileDrop, _shelfFiles.ToArray());
                    DragDrop.DoDragDrop(dragAll, data, DragDropEffects.Copy | DragDropEffects.Move);
                }
                finally { _isDraggingOut = false; }
            }
        };

        var stashClip = MakeIslandActionPill("+ Clipboard", accent: false, StashFromClipboard);
        var zipAll = MakeIslandActionPill("Zip", accent: false, ZipShelfItems);
        var clearBtn = MakeIslandActionPill("Clear", accent: false, () =>
        {
            _shelfFiles.Clear();
            RefreshShelf();
        });

        Grid.SetColumn(dragAll, 0);
        Grid.SetColumn(stashClip, 2);
        Grid.SetColumn(zipAll, 4);
        Grid.SetColumn(clearBtn, 6);
        actionsRow.Children.Add(dragAll);
        actionsRow.Children.Add(stashClip);
        actionsRow.Children.Add(zipAll);
        actionsRow.Children.Add(clearBtn);
        panel.Children.Add(actionsRow);

        return panel;
    }

    private Border BuildShelfChip(string path)
    {
        bool isImg = IsImageFile(path);
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        UIElement thumb;
        if (isImg && File.Exists(path))
        {
            var img = new Image { Width = 22, Height = 22, Stretch = Stretch.UniformToFill };
            try
            {
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.DecodePixelWidth = 48;
                bi.UriSource = new Uri(path);
                bi.EndInit();
                bi.Freeze();
                img.Source = bi;
            }
            catch { }
            thumb = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(5),
                ClipToBounds = true,
                Child = img
            };
        }
        else
        {
            thumb = VerreIcons.CreateFixed(
                Directory.Exists(path) ? VerreIcons.Folder : VerreIcons.FileDoc,
                14,
                (Brush)Application.Current.FindResource("NotchTextSecondary"));
        }

        var name = new TextBlock
        {
            Text = System.IO.Path.GetFileName(path),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = path
        };
        name.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextPrimary");
        Grid.SetColumn(name, 1);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (isImg)
        {
            var ocrBtn = MakeMiniShelfIcon(VerreIcons.ScanText, "Extract text (OCR)", () => _ = RunOcrOnShelfImageAsync(path));
            btns.Children.Add(ocrBtn);
        }
        btns.Children.Add(MakeMiniShelfIcon(VerreIcons.Clipboard, "Copy path", () =>
        {
            try { WpfClipboard.SetText(path); } catch { }
            _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE8C8", "Path Copied", DurationMs: 900));
        }));
        btns.Children.Add(MakeMiniShelfIcon(VerreIcons.Close, "Remove", () =>
        {
            _shelfFiles.Remove(path);
            RefreshShelf();
        }));
        Grid.SetColumn(btns, 2);

        row.Children.Add(thumb);
        row.Children.Add(name);
        row.Children.Add(btns);

        var chip = new Border
        {
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(7, 5, 6, 5),
            Margin = new Thickness(0, 2, 0, 2),
            Cursor = Cursors.Hand,
            Child = row
        };
        chip.SetResourceReference(Border.BackgroundProperty, "NotchSubtleFill");
        chip.MouseMove += (_, e) =>
        {
            if (e.LeftButton == MouseButtonState.Pressed)
            {
                _isDraggingOut = true;
                try
                {
                    var data = new DataObject(DataFormats.FileDrop, new[] { path });
                    DragDrop.DoDragDrop(chip, data, DragDropEffects.Copy | DragDropEffects.Move);
                }
                finally { _isDraggingOut = false; }
            }
        };
        return chip;
    }

    private Border MakeMiniShelfIcon(string iconPath, string tooltip, Action onClick)
    {
        var b = new Border
        {
            Width = 22,
            Height = 22,
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(3, 0, 0, 0),
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            Background = Brushes.Transparent,
            Child = VerreIcons.CreateFixed(iconPath, 11.5, (Brush)Application.Current.FindResource("NotchTextSecondary"))
        };
        b.MouseEnter += (_, _) => b.SetResourceReference(Border.BackgroundProperty, "NotchHoverFill");
        b.MouseLeave += (_, _) => b.Background = Brushes.Transparent;
        b.MouseLeftButtonUp += (_, e) => { e.Handled = true; onClick(); };
        return b;
    }

    private void StashFromClipboard()
    {
        try
        {
            if (WpfClipboard.ContainsFileDropList())
            {
                var files = WpfClipboard.GetFileDropList();
                int added = 0;
                foreach (string? f in files)
                {
                    if (!string.IsNullOrWhiteSpace(f) && (File.Exists(f) || Directory.Exists(f)) &&
                        !_shelfFiles.Contains(f, StringComparer.OrdinalIgnoreCase))
                    {
                        _shelfFiles.Add(f);
                        added++;
                    }
                }
                if (added > 0) RefreshShelf();
                return;
            }

            if (WpfClipboard.ContainsImage())
            {
                var img = WpfClipboard.GetImage();
                if (img is not null)
                {
                    string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "VerreShelf");
                    Directory.CreateDirectory(dir);
                    string path = System.IO.Path.Combine(dir, $"Clipboard-{DateTime.Now:HHmmss}.png");
                    var enc = new PngBitmapEncoder();
                    enc.Frames.Add(BitmapFrame.Create(img));
                    using (var fs = File.Create(path)) enc.Save(fs);
                    _shelfFiles.Add(path);
                    RefreshShelf();
                    return;
                }
            }

            _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE77F", "No file or image in clipboard", DurationMs: 1100));
        }
        catch { }
    }

    private void ZipShelfItems()
    {
        if (_shelfFiles.Count == 0) return;
        try
        {
            string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "VerreShelf");
            Directory.CreateDirectory(dir);
            string zipPath = System.IO.Path.Combine(dir, $"Verre-Bundle-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                foreach (string item in _shelfFiles)
                {
                    if (File.Exists(item))
                        zip.CreateEntryFromFile(item, System.IO.Path.GetFileName(item), CompressionLevel.Fastest);
                }
            }
            _shelfFiles.Clear();
            _shelfFiles.Add(zipPath);
            RefreshShelf();
            _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE8B7", "Bundled to ZIP", DurationMs: 1100));
        }
        catch { }
    }

    private async Task RunOcrOnShelfImageAsync(string path)
    {
        try
        {
            byte[] bytes = await File.ReadAllBytesAsync(path);
            string text = await _capture.RecognizeTextAsync(bytes);
            if (!string.IsNullOrWhiteSpace(text))
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    try { WpfClipboard.SetText(text); } catch { }
                    _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE8C8", "OCR text copied", DurationMs: 1300));
                });
            }
            else
            {
                _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE7BA", "No text recognized", DurationMs: 1100));
            }
        }
        catch { }
    }

    private UIElement BuildFocusView(
        out TextBlock phaseLabel,
        out TextBlock timeLabel,
        out Border progressFill,
        out Button startPauseBtn,
        out TextBlock sessionsLabel)
    {
        var panel = new StackPanel();

        phaseLabel = new TextBlock
        {
            Text = "Focus Timer",
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        phaseLabel.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextSecondary");

        timeLabel = new TextBlock
        {
            Text = "25:00",
            FontSize = 34,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 6)
        };
        timeLabel.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
        timeLabel.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextPrimary");
        Typography.SetNumeralAlignment(timeLabel, FontNumeralAlignment.Tabular);

        progressFill = new Border
        {
            Height = 4,
            Width = 0,
            CornerRadius = new CornerRadius(2),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        progressFill.SetResourceReference(Border.BackgroundProperty, "AccentBrush");

        var track = new Border
        {
            Width = 384,
            Height = 4,
            CornerRadius = new CornerRadius(2),
            Background = new SolidColorBrush(Color.FromArgb(30, 255, 255, 255)),
            Margin = new Thickness(0, 0, 0, 10),
            Child = progressFill
        };

        var controlsRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        controlsRow.Children.Add(MakeIslandButton("15m", false, () => { _focus.SetPreset(15, 3); RefreshFocus(); }));
        controlsRow.Children.Add(MakeIslandButton("25m", false, () => { _focus.SetPreset(25, 5); RefreshFocus(); }));
        controlsRow.Children.Add(MakeIslandButton("50m", false, () => { _focus.SetPreset(50, 10); RefreshFocus(); }));
        startPauseBtn = MakeIslandButton("Start Focus", true, () => { _focus.TogglePause(); RefreshFocus(); });
        controlsRow.Children.Add(startPauseBtn);
        controlsRow.Children.Add(MakeIslandButton("Reset", false, () => { _focus.Reset(); RefreshFocus(); }));

        sessionsLabel = new TextBlock
        {
            Text = "Ready when you are",
            FontSize = 10.5,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 8, 0, 0)
        };
        sessionsLabel.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextMuted");

        panel.Children.Add(phaseLabel);
        panel.Children.Add(timeLabel);
        panel.Children.Add(track);
        panel.Children.Add(controlsRow);
        panel.Children.Add(sessionsLabel);
        return panel;
    }

    private void UpdateMediaUi()
    {
        if (!_mediaSnap.HasSession)
        {
            _titleText.Text = "Nothing playing";
            _artistText.Text = "Start audio in Spotify, Chrome, or VLC";
            _coverImage.Source = null;
            _coverFallback.Visibility = Visibility.Visible;
            _playPauseIconHost.Child = VerreIcons.CreateFixed(VerreIcons.PlayFilled, 14, (Brush)Application.Current.FindResource("NotchTextPrimary"), filled: true);
            _seekSlider.IsEnabled = false;
            _seekSlider.Value = 0;
            _elapsedText.Text = "0:00";
            _durationText.Text = "0:00";
            _lyricsContainer.Visibility = Visibility.Collapsed;
            _ambientWash.Opacity = 0.0;
            return;
        }

        _titleText.Text = _mediaSnap.Title;
        _artistText.Text = string.IsNullOrWhiteSpace(_mediaSnap.Artist) ? _mediaSnap.Album : _mediaSnap.Artist;
        _playPauseIconHost.Child = VerreIcons.CreateFixed(
            _mediaSnap.IsPlaying ? VerreIcons.PauseFilled : VerreIcons.PlayFilled,
            14,
            (Brush)Application.Current.FindResource("NotchTextPrimary"),
            filled: true);

        var bmp = BitmapHelper.FromBytes(_mediaSnap.ThumbnailBytes, decodePixelWidth: 128);
        _coverImage.Source = bmp;
        _coverFallback.Visibility = bmp is null ? Visibility.Visible : Visibility.Collapsed;

        UpdateAlbumAmbientTint(bmp);

        _seekSlider.IsEnabled = _mediaSnap.Duration > TimeSpan.Zero;
        if (_mediaSnap.Duration > TimeSpan.Zero)
        {
            _seekSlider.Maximum = _mediaSnap.Duration.TotalSeconds;
            _durationText.Text = FormatTime(_mediaSnap.Duration);
        }

        UpdateTimelineAndLyrics();
    }

    private void UpdateAlbumAmbientTint(BitmapSource? bmp)
    {
        string key = $"{_mediaSnap.Artist}|{_mediaSnap.Title}";
        if (string.Equals(key, _lastArtColorKey, StringComparison.Ordinal)) return;
        _lastArtColorKey = key;

        if (bmp is null)
        {
            _ambientWash.Background = null;
            _ambientWash.Opacity = 0;
            return;
        }

        try
        {
            var color = SampleDominantColor(bmp);
            var grad = new RadialGradientBrush(
                Color.FromArgb(145, color.R, color.G, color.B),
                Color.FromArgb(0, color.R, color.G, color.B))
            {
                GradientOrigin = new Point(0.18, 0.25),
                Center = new Point(0.18, 0.25),
                RadiusX = 0.78,
                RadiusY = 0.92
            };
            grad.Freeze();
            _ambientWash.Background = grad;
            _ambientWash.Opacity = _activeView == IslandView.Media ? 0.28 : 0.0;
        }
        catch
        {
            _ambientWash.Opacity = 0;
        }
    }

    private static Color SampleDominantColor(BitmapSource source)
    {
        var converted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        int w = converted.PixelWidth;
        int h = converted.PixelHeight;
        int stride = w * 4;
        byte[] pixels = new byte[stride * h];
        converted.CopyPixels(pixels, stride, 0);

        long rSum = 0, gSum = 0, bSum = 0, count = 0;
        int stepY = Math.Max(1, h / 12);
        int stepX = Math.Max(1, w / 12);
        for (int y = 0; y < h; y += stepY)
        {
            for (int x = 0; x < w; x += stepX)
            {
                int idx = (y * stride) + (x * 4);
                byte b = pixels[idx];
                byte g = pixels[idx + 1];
                byte r = pixels[idx + 2];
                if (r + g + b < 40) continue; // skip pure black borders
                rSum += r;
                gSum += g;
                bSum += b;
                count++;
            }
        }

        if (count == 0) return Color.FromRgb(91, 164, 255);
        return Color.FromRgb((byte)(rSum / count), (byte)(gSum / count), (byte)(bSum / count));
    }

    private void RefreshSessionSwitcher()
    {
        _sessionSwitcherRow.Children.Clear();
        var sessions = _media.GetSessions();
        if (sessions.Count <= 1)
        {
            _sessionSwitcherRow.Visibility = Visibility.Collapsed;
            return;
        }

        _sessionSwitcherRow.Visibility = Visibility.Visible;
        foreach (var s in sessions.Take(3))
        {
            string sid = s.Id;
            var chip = new Border
            {
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 2, 6, 2),
                Margin = new Thickness(0, 0, 4, 0),
                Cursor = Cursors.Hand,
                Child = new TextBlock
                {
                    Text = s.AppName,
                    FontSize = 10,
                    FontWeight = s.IsActive ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = (Brush)Application.Current.FindResource(s.IsActive ? "NotchTextPrimary" : "NotchTextSecondary")
                }
            };
            chip.SetResourceReference(Border.BackgroundProperty, s.IsActive ? "AccentSoftFill" : "NotchSubtleFill");
            chip.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                _ = _media.SelectSessionAsync(sid);
            };
            _sessionSwitcherRow.Children.Add(chip);
        }
    }

    private void UpdatePrivacyUi()
    {
        bool muted = _privacySnap.IsMicMuted;
        _micToolLabel.Text = muted ? "Mic Muted" : _privacySnap.IsMicInUse ? $"Mic · {_privacySnap.MicAppName}" : "Mic Live";
        _micToolIconHost.Child = VerreIcons.CreateFixed(
            muted ? VerreIcons.MicOff : VerreIcons.Mic,
            16,
            (Brush)Application.Current.FindResource(muted ? "StateDangerBrush" : _privacySnap.IsMicInUse ? "PrivacyMicBrush" : "NotchTextPrimary"));
        if (muted)
            _micToolTile.Background = new SolidColorBrush(Color.FromArgb(62, 255, 92, 92));
        else
            _micToolTile.SetResourceReference(Border.BackgroundProperty, "NotchSubtleFill");
    }

    private bool HasActiveLyricsToShow() =>
        _settingsStore.Current.Notch.EnableSyncedLyrics &&
        _mediaSnap.HasSession &&
        _lyricsDoc.IsSynced &&
        _lyricsDoc.SyncedLines.Count > 0;

    private void UpdateTimelineAndLyrics()
    {
        if (!_mediaSnap.HasSession) return;
        var pos = _mediaSnap.EstimatedPosition;
        if (!_isDraggingSeek && _mediaSnap.Duration > TimeSpan.Zero)
            _seekSlider.Value = Math.Clamp(pos.TotalSeconds, 0, _mediaSnap.Duration.TotalSeconds);
        _elapsedText.Text = FormatTime(pos);

        bool showLyrics = HasActiveLyricsToShow();
        bool wasVisible = _lyricsContainer.Visibility == Visibility.Visible;
        _lyricsContainer.Visibility = showLyrics ? Visibility.Visible : Visibility.Collapsed;

        if (showLyrics)
        {
            int idx = _lyricsDoc.FindActiveLineIndex(pos);
            _lyricPrev.Text = idx > 0 ? _lyricsDoc.SyncedLines[idx - 1].Text : string.Empty;
            _lyricCurrent.Text = idx >= 0 ? _lyricsDoc.SyncedLines[idx].Text : _lyricsDoc.SyncedLines[0].Text;
            _lyricNext.Text = idx + 1 < _lyricsDoc.SyncedLines.Count ? _lyricsDoc.SyncedLines[idx + 1].Text : string.Empty;
        }

        if (wasVisible != showLyrics && _isExpanded && _activeView == IslandView.Media)
            AnimateCapsuleGeometry(SpringConfig.OsdMorph);
    }

    private void UpdateEqTimerState()
    {
        bool shouldTick = !_isFullscreenHidden && _mediaSnap.HasSession && _mediaSnap.IsPlaying && !_isClosed;
        if (shouldTick && !_eqTimer.IsEnabled) _eqTimer.Start();
        else if (!shouldTick && _eqTimer.IsEnabled) _eqTimer.Stop();
    }

    private void AnimateEqualizerBars()
    {
        if (!_mediaSnap.IsPlaying) return;
        for (int i = 0; i < _eqBars.Length; i++)
            _eqBars[i].Height = _eqRng.Next(3, 12);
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
            SelectView(IslandView.Shelf, manual: true);
            RefreshShelf();
        }
    }

    private static bool IsImageFile(string path)
    {
        string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        return ext is ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp" or ".gif";
    }

    private static string ResolveOsdIconPath(OsdNotification osd) => osd.Kind switch
    {
        OsdKind.Volume => osd.Title.Contains("Mute", StringComparison.OrdinalIgnoreCase) ? VerreIcons.SpeakerMute : VerreIcons.SpeakerHigh,
        OsdKind.Brightness => VerreIcons.Sun,
        OsdKind.Caffeine => VerreIcons.Coffee,
        OsdKind.Workspace or OsdKind.AutoTile => VerreIcons.SnapLeft,
        _ => osd.Title.Contains("Mic", StringComparison.OrdinalIgnoreCase)
            ? (osd.Title.Contains("Muted", StringComparison.OrdinalIgnoreCase) ? VerreIcons.MicOff : VerreIcons.Mic)
            : VerreIcons.Sparkles
    };

    private static Border MakeMediaButton(string iconPath, string tooltip, Action onClick, bool primary, out Border iconHost)
    {
        iconHost = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = VerreIcons.CreateFixed(iconPath, primary ? 14 : 11.5, (Brush)Application.Current.FindResource("NotchTextPrimary"), filled: true)
        };

        var btn = new Border
        {
            Width = primary ? 34 : 26,
            Height = primary ? 34 : 26,
            CornerRadius = new CornerRadius(primary ? 17 : 13),
            Margin = new Thickness(2, 0, 2, 0),
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            Child = iconHost
        };
        if (primary)
            btn.SetResourceReference(Border.BackgroundProperty, "NotchHoverFill");
        else
            btn.Background = Brushes.Transparent;

        btn.MouseEnter += (_, _) => btn.SetResourceReference(Border.BackgroundProperty, primary ? "AccentSoftFill" : "NotchSubtleFill");
        btn.MouseLeave += (_, _) =>
        {
            if (primary) btn.SetResourceReference(Border.BackgroundProperty, "NotchHoverFill");
            else btn.Background = Brushes.Transparent;
        };
        btn.MouseLeftButtonUp += (_, e) => { e.Handled = true; onClick(); };
        return btn;
    }

    private static Border MakeIslandActionPill(string text, bool accent, Action onClick)
    {
        var pill = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 6, 10, 6),
            Cursor = Cursors.Hand,
            Child = new TextBlock
            {
                Text = text,
                FontSize = 11,
                FontWeight = accent ? FontWeights.SemiBold : FontWeights.Medium,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = (Brush)Application.Current.FindResource("NotchTextPrimary")
            }
        };
        pill.SetResourceReference(Border.BackgroundProperty, accent ? "AccentSoftFill" : "NotchSubtleFill");
        pill.MouseEnter += (_, _) => pill.SetResourceReference(Border.BackgroundProperty, "NotchHoverFill");
        pill.MouseLeave += (_, _) => pill.SetResourceReference(Border.BackgroundProperty, accent ? "AccentSoftFill" : "NotchSubtleFill");
        pill.MouseLeftButtonUp += (_, e) => { e.Handled = true; onClick(); };
        return pill;
    }

    private static Button MakeIslandButton(string text, bool accent, Action onClick)
    {
        var btn = new Button
        {
            Content = text,
            FontSize = 11.5,
            FontWeight = accent ? FontWeights.SemiBold : FontWeights.Normal,
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(2.5, 0, 2.5, 0)
        };
        btn.SetResourceReference(Control.ForegroundProperty, "NotchTextPrimary");
        btn.SetResourceReference(Control.BackgroundProperty, accent ? "AccentSoftFill" : "NotchSubtleFill");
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
            VerticalAlignment = VerticalAlignment.Center
        };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextSecondary");
        Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);
        return tb;
    }

    private static string FormatTime(TimeSpan ts) =>
        ts.TotalHours >= 1 ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}" : $"{ts.Minutes}:{ts.Seconds:D2}";

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        _hoverOpenTimer.Stop();
        _hoverCloseTimer.Stop();
        _tickTimer.Stop();
        _eqTimer.Stop();
        _springHost.Dispose();
        base.OnClosed(e);
    }
}
