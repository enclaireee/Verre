using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.Core.Focus;
using Cove.Core.Lyrics;
using Cove.Core.Notifications;
using Cove.Core.Physics;
using Cove.DesignSystem.Controls;
using Cove.DesignSystem.Motion;
using WpfClipboard = System.Windows.Clipboard;
using WpfPath = System.Windows.Shapes.Path;

namespace Cove.Modules.MediaNotch;

/// <summary>
/// True single-surface 120Hz spring-morphing macOS Notch &amp; Dynamic Island host.
/// Physically animates width, height, and corner radius of ONE continuous obsidian capsule
/// aligned pixel-for-pixel with the Top Bar (FloatingIslands / FrostedRail / MacNotch).
/// Transparent areas outside the capsule remain 100% click-through.
/// </summary>
public sealed class DynamicIslandWindow : Window
{
    public enum IslandView { Media, Tools, Shelf, Focus }

    private const double HostWindowWidth = 500;
    private const double HostWindowHeight = 360;
    private const double ExpandedWidth = 432;
    private const double ShadowSideAllowance = 28;
    private const double ShadowBottomAllowance = 34;

    private static readonly SolidColorBrush NotchEarBrush = FreezeBrush(Color.FromRgb(10, 11, 15));
    private static readonly LinearGradientBrush CapsuleSurfaceBrush = FreezeLinearGradient(
        Color.FromRgb(15, 17, 23),
        Color.FromRgb(7, 8, 11));
    private static readonly LinearGradientBrush MacNotchSurfaceBrush = FreezeLinearGradient(
        Color.FromRgb(10, 11, 15),
        Color.FromRgb(6, 7, 10));
    private static readonly LinearGradientBrush IslandRimBrush = FreezeLinearGradient(
        Color.FromArgb(52, 255, 255, 255),
        Color.FromArgb(20, 255, 255, 255),
        Color.FromArgb(14, 255, 255, 255));
    private static readonly LinearGradientBrush InnerTopCatchBrush = FreezeHorizontalCatch(
        Color.FromArgb(44, 255, 255, 255));
    private static readonly SolidColorBrush SubtleTileBorderBrush = FreezeBrush(Color.FromArgb(18, 255, 255, 255));
    private static readonly SolidColorBrush SubtleHoverBorderBrush = FreezeBrush(Color.FromArgb(42, 255, 255, 255));
    private static readonly SolidColorBrush DangerTileFillBrush = FreezeBrush(Color.FromArgb(54, 255, 92, 92));
    private static readonly SolidColorBrush DangerTileBorderBrush = FreezeBrush(Color.FromArgb(92, 255, 100, 100));
    private static readonly SolidColorBrush IdleBarBrush = FreezeBrush(Color.FromArgb(62, 255, 255, 255));
    private static readonly SolidColorBrush IdleBarHoverBrush = FreezeBrush(Color.FromArgb(128, 255, 255, 255));
    private static readonly SolidColorBrush ArtRimBrush = FreezeBrush(Color.FromArgb(32, 255, 255, 255));
    private static readonly SolidColorBrush CapsuleShadowFarFill = FreezeBrush(Color.FromArgb(26, 2, 3, 6));
    private static readonly SolidColorBrush CapsuleShadowMidFill = FreezeBrush(Color.FromArgb(48, 2, 3, 6));
    private static readonly SolidColorBrush CapsuleShadowNearFill = FreezeBrush(Color.FromArgb(84, 2, 3, 6));
    private static readonly SolidColorBrush PrivacyHaloFill = FreezeBrush(Color.FromArgb(42, 255, 255, 255));
    private static readonly FontFamily UiFontFamily = new("Segoe UI Variable Text, Segoe UI");
    private static readonly Typeface UiTypefaceMedium = new(UiFontFamily, FontStyles.Normal, FontWeights.Medium, FontStretches.Normal);
    private static readonly Typeface UiTypefaceSemiBold = new(UiFontFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Typeface UiTypefaceRegular = new(UiFontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    private readonly IMediaService _media;
    private readonly IAudioMixerService _audio;
    private readonly IPrivacyMonitorService _privacy;
    private readonly IScreenCaptureService _capture;
    private readonly IClipboardHistoryService _clipboard;
    private readonly IOtpNotificationService _otpService;
    private readonly IShellActions _actions;
    private readonly IOsdBus _osd;
    private readonly FocusTimerEngine _focus;
    private readonly ISettingsStore _settingsStore;
    private const int MaxShelfMetaCache = 32;
    private readonly List<string> _shelfFiles;
    private readonly Dictionary<string, (BitmapSource? Thumb, string SizeLabel, bool IsDir)> _shelfMetaCache = new(StringComparer.OrdinalIgnoreCase);
    private int _shelfGen;
    private int _sessionSwitcherGen;
    private int _zippingInFlight;

    // 120Hz single-surface morph springs
    private readonly SpringHost _springHost = new();
    private readonly DampedSpring _widthSpring = new(84, SpringConfig.NotchOpen);
    private readonly DampedSpring _heightSpring = new(26, SpringConfig.NotchOpen);
    private readonly DampedSpring _radiusSpring = new(13, SpringConfig.NotchOpen);
    private readonly DampedSpring _expandSpring = new(0, SpringConfig.NotchOpen);
    private readonly DampedSpring _tabPillXSpring = new(0, SpringConfig.SelectionGlide);
    private readonly DampedSpring _focusPillXSpring = new(28, SpringConfig.SelectionGlide);

    // Capsule chrome, zero-shader concentric shadow stack & concave MacBook top ears
    private readonly Grid _capsuleAssembly;
    private readonly Grid _capsuleShadow;
    private readonly Border _capsuleShadowFar;
    private readonly Border _capsuleShadowMid;
    private readonly Border _capsuleShadowNear;
    private readonly WpfPath _leftEar;
    private readonly WpfPath _rightEar;
    private readonly Border _capsuleBorder;
    private readonly Border _topCatchLine;
    private readonly Border _ambientWash;

    // Compact live strip (split-wing layout for crisp alignment)
    private readonly Grid _compactStrip;
    private readonly Grid _compactSplitGrid;
    private readonly StackPanel _compactLeftWing;
    private readonly StackPanel _compactRightWing;
    private readonly Border _miniArtHost;
    private readonly Image _miniArt;
    private readonly Border _osdIconHost;
    private readonly TextBlock _compactLabel;
    private readonly Border _osdProgressTrack;
    private readonly Border _osdProgressFill;
    private readonly TextBlock _osdValueText;
    private readonly StackPanel _eqBarsPanel;
    private readonly Border[] _eqBars = new Border[5];
    private readonly Border _privacyMicBadge;
    private readonly Border _privacyCamBadge;
    private readonly Border _focusCompactBadge;
    private readonly TextBlock _focusCompactText;
    private readonly Border _idleNotchIndicator;

    // Compact interactive OTP & Screenshot landing overlays
    private readonly Grid _otpCompactStrip;
    private readonly TextBlock _otpSourceText;
    private readonly TextBlock _otpCodeText;
    private readonly Grid _screenshotCompactStrip;
    private readonly Image _screenshotThumb;
    private readonly TextBlock _screenshotMetaText;
    private Point _screenshotDragStart;
    private bool _screenshotMouseDown;
    private ScreenshotMarkupWindow? _markupWindow;

    // Expanded unified surface (fixed inner width prevents text squish during morph!)
    private readonly Grid _expandedContainer;
    private readonly TranslateTransform _expandedSlide = new(0, -5);
    private readonly ScaleTransform _expandedScale = new(0.965, 0.965);
    private readonly StackPanel _headerStatusStack;
    private readonly Border _modeActivePill;
    private readonly TranslateTransform _modeActivePillTransform = new(0, 0);
    private readonly Dictionary<IslandView, Border> _modeButtons = new();
    private readonly IslandView[] _modeOrder = [IslandView.Media, IslandView.Tools, IslandView.Shelf, IslandView.Focus];
    private readonly UIElement _mediaView;
    private readonly UIElement _toolsView;
    private readonly UIElement _shelfView;
    private readonly UIElement _focusView;

    // Media controls
    private readonly Image _coverImage;
    private readonly Border _coverFallback;
    private readonly Border _coverGlow;
    private readonly TextBlock _titleText;
    private readonly TextBlock _artistText;
    private readonly StackPanel _expandedEqPanel;
    private readonly Border[] _expandedEqBars = new Border[4];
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
    private readonly TextBlock _micToolSub;
    private readonly Border _micToolIconHost;
    private readonly TextBlock _focusToolLabel;
    private readonly TextBlock _focusToolSub;

    // Shelf controls
    private readonly StackPanel _shelfList;
    private readonly Border _shelfDropZone;
    private readonly Rectangle _shelfDropDash;
    private readonly TextBlock _shelfStatusText;
    private readonly Border _shelfDragAllBtn;
    private readonly Border _shelfZipBtn;
    private readonly Border _shelfClearBtn;

    // Focus controls
    private readonly WpfPath _focusRingArc;
    private readonly TextBlock _focusRingPercent;
    private readonly TextBlock _focusPhaseLabel;
    private readonly TextBlock _focusTimeLabel;
    private readonly Border _focusStartPauseBtn;
    private readonly TextBlock _focusStartPauseLabel;
    private readonly TextBlock _focusSessionsLabel;
    private readonly Border _focusPresetPill;
    private readonly TranslateTransform _focusPresetPillTransform = new(0, 0);
    private readonly Dictionary<int, Border> _focusPresetChips = new();
    private readonly int[] _focusPresets = [15, 25, 50];

    // Timers
    private readonly DispatcherTimer _hoverOpenTimer;
    private readonly DispatcherTimer _hoverCloseTimer;
    private readonly DispatcherTimer _tickTimer;
    private readonly DispatcherTimer _eqTimer;
    private readonly ScaleTransform[] _eqScales = new ScaleTransform[5];
    private readonly ScaleTransform[] _expandedEqScales = new ScaleTransform[4];
    private readonly double[] _eqPhase = [0.0, 1.15, 2.35, 3.55, 4.75];
    private readonly double[] _eqSpeed = [0.27, 0.34, 0.41, 0.31, 0.25];
    private readonly double[] _eqEnvelope = [0.58, 0.85, 1.0, 0.82, 0.56];
    private readonly double[] _eqCurrentH = [4.0, 6.0, 8.0, 6.0, 4.0];

    private MediaSnapshot _mediaSnap = MediaSnapshot.Empty;
    private LyricsDocument _lyricsDoc = LyricsDocument.NotFound;
    private PrivacyStatusSnapshot _privacySnap = PrivacyStatusSnapshot.Empty;
    private OsdNotification? _activeOsd;
    private OtpNotification? _activeOtp;
    private ScreenshotLandingItem? _activeScreenshot;
    private CalendarEventItem? _upcomingEvent;
    private string? _activeScreenshotDragPath;
    private IslandView _activeView = IslandView.Tools;
    private bool _isExpanded;
    private bool _isDraggingSeek;
    private bool _isDraggingOut;
    private bool _isFullscreenHidden;
    private bool _isClosed;

    public bool IsPointerOrDragActive => _isDraggingOut || _capsuleBorder.IsMouseOver || (_markupWindow is { IsVisible: true });
    private bool _manualTabSelected;
    private string _lastArtColorKey = string.Empty;
    private Color? _albumAccentColor;
    private int _activeFocusPreset = 25;

    // Cached decoded bitmaps & state signatures to avoid redundant WIC decodes and layout/visual rebuilds
    private byte[]? _lastMiniThumbBytes;
    private BitmapSource? _cachedMiniArt;
    private byte[]? _lastCoverThumbBytes;
    private BitmapSource? _cachedCoverArt;
    private string? _lastHeaderSignature;
    private string? _lastCompactOsdIconKey;
    private bool? _lastPlayPausePlaying;
    private int _lastElapsedSecond = -1;
    private int _lastLyricIdx = int.MinValue;
    private LyricsDocument? _lastLyricDocRef;
    private int _lastFocusRingBucket = -1;
    private int _ambientColorGeneration;
    private (double W, double H, double R, double Expand, bool IsMac) _lastGeomTarget = (double.NaN, double.NaN, double.NaN, double.NaN, false);

    public DynamicIslandWindow(
        IMediaService media,
        IAudioMixerService audio,
        IPrivacyMonitorService privacy,
        IScreenCaptureService capture,
        IClipboardHistoryService clipboard,
        IOtpNotificationService otpService,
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
        _clipboard = clipboard;
        _otpService = otpService;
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
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Auto);
        AllowDrop = true;

        // Concave MacBook-style ears seamlessly blending the obsidian notch into the top screen edge
        _leftEar = new WpfPath
        {
            Width = 10,
            Height = 10,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Right,
            Fill = NotchEarBrush,
            Data = Geometry.Parse("M 10,0 L 10,10 A 10,10 0 0 0 0,0 Z"),
            IsHitTestVisible = false
        };
        _rightEar = new WpfPath
        {
            Width = 10,
            Height = 10,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Left,
            Fill = NotchEarBrush,
            Data = Geometry.Parse("M 0,0 L 0,10 A 10,10 0 0 1 10,0 Z"),
            IsHitTestVisible = false
        };

        // Dedicated zero-shader concentric shadow rings eliminate 120Hz DropShadowEffect blur re-rasterization
        _capsuleShadowFar = new Border
        {
            Background = CapsuleShadowFarFill,
            CornerRadius = new CornerRadius(19),
            Margin = new Thickness(-7.5, 3, -7.5, -10),
            IsHitTestVisible = false
        };
        _capsuleShadowMid = new Border
        {
            Background = CapsuleShadowMidFill,
            CornerRadius = new CornerRadius(16.5),
            Margin = new Thickness(-4, 2, -4, -6),
            IsHitTestVisible = false
        };
        _capsuleShadowNear = new Border
        {
            Background = CapsuleShadowNearFill,
            CornerRadius = new CornerRadius(14.5),
            Margin = new Thickness(-1.5, 1, -1.5, -3),
            IsHitTestVisible = false
        };
        _capsuleShadow = new Grid
        {
            Width = 84,
            Height = 26,
            IsHitTestVisible = false,
            ClipToBounds = false
        };
        _capsuleShadow.Children.Add(_capsuleShadowFar);
        _capsuleShadow.Children.Add(_capsuleShadowMid);
        _capsuleShadow.Children.Add(_capsuleShadowNear);

        // Subtle diagonal ambient wash driven by vibrant album artwork color
        _ambientWash = new Border
        {
            IsHitTestVisible = false,
            Opacity = 0.0
        };

        // Hairline top inner specular catch-light for physical Cove Indirect Glass hardware depth
        _topCatchLine = new Border
        {
            Height = 1,
            Margin = new Thickness(18, 0, 18, 0),
            VerticalAlignment = VerticalAlignment.Top,
            Background = InnerTopCatchBrush,
            IsHitTestVisible = false,
            Opacity = 0.85
        };

        // --- COMPACT STRIP (split-wing layout with concentric rounded art) ---
        _miniArt = new Image { Width = 18, Height = 18, Stretch = Stretch.UniformToFill };
        RenderOptions.SetBitmapScalingMode(_miniArt, BitmapScalingMode.HighQuality);
        _miniArtHost = new Border
        {
            Width = 18,
            Height = 18,
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(0.5),
            BorderBrush = ArtRimBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Child = _miniArt,
            Visibility = Visibility.Collapsed
        };
        CoveUiChrome.AttachRoundedClip(_miniArtHost, 5);

        _osdIconHost = new Border
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
            Visibility = Visibility.Collapsed
        };

        _compactLabel = new TextBlock
        {
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            MaxWidth = 168,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        _compactLabel.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _compactLabel.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextPrimary");
        Typography.SetNumeralAlignment(_compactLabel, FontNumeralAlignment.Tabular);

        _osdProgressFill = new Border
        {
            Height = 4,
            Width = 0,
            CornerRadius = new CornerRadius(2),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        _osdProgressFill.SetResourceReference(Border.BackgroundProperty, "NotchAccentBrush");

        _osdProgressTrack = new Border
        {
            Width = 64,
            Height = 4,
            CornerRadius = new CornerRadius(2),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _osdProgressFill,
            Visibility = Visibility.Collapsed
        };
        _osdProgressTrack.SetResourceReference(Border.BackgroundProperty, "NotchTrackFill");

        _osdValueText = new TextBlock
        {
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(6, 0, 0, 0),
            MinWidth = 26,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        _osdValueText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _osdValueText.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextSecondary");
        Typography.SetNumeralAlignment(_osdValueText, FontNumeralAlignment.Tabular);

        // 5-bar center-weighted smooth organic audio equalizer
        _eqBarsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
            Height = 12,
            Visibility = Visibility.Collapsed
        };
        for (int i = 0; i < _eqBars.Length; i++)
        {
            var scale = new ScaleTransform(1.0, Math.Clamp(_eqCurrentH[i] / 12.0, 0.2, 1.0));
            _eqScales[i] = scale;
            var bar = new Border
            {
                Width = 2,
                Height = 12,
                CornerRadius = new CornerRadius(1),
                Margin = new Thickness(i == 0 ? 0 : 1.75, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = scale
            };
            bar.SetResourceReference(Border.BackgroundProperty, "NotchAccentBrush");
            _eqBars[i] = bar;
            _eqBarsPanel.Children.Add(bar);
        }

        _privacyMicBadge = BuildPrivacyDot("PrivacyMicBrush", "Microphone active");
        _privacyCamBadge = BuildPrivacyDot("PrivacyCamBrush", "Camera active");

        _focusCompactText = new TextBlock
        {
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        _focusCompactText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _focusCompactText.SetResourceReference(TextBlock.ForegroundProperty, "NotchAccentBrush");
        Typography.SetNumeralAlignment(_focusCompactText, FontNumeralAlignment.Tabular);

        _focusCompactBadge = new Border
        {
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(6, 1.5, 6, 1.5),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _focusCompactText,
            Visibility = Visibility.Collapsed
        };
        _focusCompactBadge.SetResourceReference(Border.BackgroundProperty, "NotchAccentSoftFill");

        _idleNotchIndicator = new Border
        {
            Width = 24,
            Height = 3,
            CornerRadius = new CornerRadius(1.5),
            Background = IdleBarBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        _compactLeftWing = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        _compactLeftWing.Children.Add(_osdIconHost);
        _compactLeftWing.Children.Add(_miniArtHost);

        _compactRightWing = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        _compactRightWing.Children.Add(_osdProgressTrack);
        _compactRightWing.Children.Add(_osdValueText);
        _compactRightWing.Children.Add(_focusCompactBadge);
        _compactRightWing.Children.Add(_eqBarsPanel);
        _compactRightWing.Children.Add(_privacyMicBadge);
        _compactRightWing.Children.Add(_privacyCamBadge);

        _compactSplitGrid = new Grid
        {
            VerticalAlignment = VerticalAlignment.Center
        };
        _compactSplitGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _compactSplitGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _compactSplitGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_compactLeftWing, 0);
        Grid.SetColumn(_compactLabel, 1);
        Grid.SetColumn(_compactRightWing, 2);
        _compactSplitGrid.Children.Add(_compactLeftWing);
        _compactSplitGrid.Children.Add(_compactLabel);
        _compactSplitGrid.Children.Add(_compactRightWing);

        _compactStrip = new Grid
        {
            Height = 26,
            Margin = new Thickness(7, 0, 9, 0),
            VerticalAlignment = VerticalAlignment.Top
        };
        _compactStrip.Children.Add(_idleNotchIndicator);
        _compactStrip.Children.Add(_compactSplitGrid);

        // Interactive 2FA / OTP Copy Strip inside compact Center Cove
        _otpCompactStrip = BuildOtpCompactStrip(out _otpSourceText, out _otpCodeText);
        _compactStrip.Children.Add(_otpCompactStrip);

        // Interactive Screenshot Landing Strip (thumbnail drag-out + Draw markup + dismiss)
        _screenshotCompactStrip = BuildScreenshotCompactStrip(out _screenshotThumb, out _screenshotMetaText);
        _compactStrip.Children.Add(_screenshotCompactStrip);

        // --- EXPANDED UNIFIED CONTENT (fixed width prevents squish during morph!) ---
        var expandedTransformGroup = new TransformGroup();
        expandedTransformGroup.Children.Add(_expandedScale);
        expandedTransformGroup.Children.Add(_expandedSlide);

        _expandedContainer = new Grid
        {
            Width = ExpandedWidth,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Opacity = 0,
            IsHitTestVisible = false,
            Margin = new Thickness(0),
            RenderTransformOrigin = new Point(0.5, 0.0),
            RenderTransform = expandedTransformGroup
        };

        var expandedInner = new Grid
        {
            Margin = new Thickness(16, 12, 16, 14)
        };
        expandedInner.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        expandedInner.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var headerBar = new Grid { Height = 26, Margin = new Thickness(0, 0, 0, 10) };
        headerBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _headerStatusStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        headerBar.Children.Add(_headerStatusStack);

        // Segmented pill switcher with smooth spring-gliding active highlight
        var modeGrid = new Grid { Height = 22 };
        _modeActivePill = new Border
        {
            Width = 28,
            Height = 22,
            CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            BorderThickness = new Thickness(0.5),
            BorderBrush = SubtleTileBorderBrush,
            IsHitTestVisible = false,
            RenderTransform = _modeActivePillTransform
        };
        _modeActivePill.SetResourceReference(Border.BackgroundProperty, "NotchHoverFill");

        var modeStrip = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        modeStrip.Children.Add(MakeModeIconButton(IslandView.Media, CoveIcons.Music, "Now Playing"));
        modeStrip.Children.Add(MakeModeIconButton(IslandView.Tools, CoveIcons.Sparkles, "Quick Actions"));
        modeStrip.Children.Add(MakeModeIconButton(IslandView.Shelf, CoveIcons.Folder, "Drop Shelf"));
        modeStrip.Children.Add(MakeModeIconButton(IslandView.Focus, CoveIcons.Timer, "Focus Timer"));

        modeGrid.Children.Add(_modeActivePill);
        modeGrid.Children.Add(modeStrip);

        var modeTrack = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(2),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = modeGrid
        };
        modeTrack.SetResourceReference(Border.BackgroundProperty, "NotchSubtleFill");
        modeTrack.SetResourceReference(Border.BorderBrushProperty, "NotchBorderBrush");
        Grid.SetColumn(modeTrack, 1);
        headerBar.Children.Add(modeTrack);
        expandedInner.Children.Add(headerBar);

        _mediaView = BuildMediaView(
            out _coverImage, out _coverFallback, out _coverGlow, out _titleText, out _artistText,
            out _expandedEqPanel, out _sessionSwitcherRow, out _playPauseIconHost, out _seekSlider,
            out _elapsedText, out _durationText, out _lyricsContainer,
            out _lyricPrev, out _lyricCurrent, out _lyricNext);

        _toolsView = BuildToolsView(
            out _micToolTile, out _micToolLabel, out _micToolSub, out _micToolIconHost,
            out _focusToolLabel, out _focusToolSub);
        _shelfView = BuildShelfView(
            out _shelfList, out _shelfDropZone, out _shelfDropDash, out _shelfStatusText,
            out _shelfDragAllBtn, out _shelfZipBtn, out _shelfClearBtn);
        _focusView = BuildFocusView(
            out _focusRingArc, out _focusRingPercent, out _focusPhaseLabel, out _focusTimeLabel,
            out _focusPresetPill, out _focusStartPauseBtn, out _focusStartPauseLabel, out _focusSessionsLabel);

        var bodyHost = new Grid();
        bodyHost.Children.Add(_mediaView);
        bodyHost.Children.Add(_toolsView);
        bodyHost.Children.Add(_shelfView);
        bodyHost.Children.Add(_focusView);
        Grid.SetRow(bodyHost, 1);
        expandedInner.Children.Add(bodyHost);

        _expandedContainer.Children.Add(expandedInner);

        // Capsule inner composition
        var capsuleContent = new Grid { ClipToBounds = true };
        capsuleContent.Children.Add(_ambientWash);
        capsuleContent.Children.Add(_topCatchLine);
        capsuleContent.Children.Add(_compactStrip);
        capsuleContent.Children.Add(_expandedContainer);

        _capsuleBorder = new Border
        {
            Width = 84,
            Height = 26,
            Background = CapsuleSurfaceBrush,
            CornerRadius = new CornerRadius(13),
            BorderThickness = new Thickness(1),
            BorderBrush = IslandRimBrush,
            ClipToBounds = true,
            Cursor = Cursors.Hand,
            Child = capsuleContent
        };

        // Layer shadow cleanly behind the capsule border inside the center column
        var capsuleHost = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top
        };
        capsuleHost.Children.Add(_capsuleShadow);
        capsuleHost.Children.Add(_capsuleBorder);

        // Assemble [LeftEar][Capsule][RightEar] centered horizontally at top
        _capsuleAssembly = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(ShadowSideAllowance, 0, ShadowSideAllowance, ShadowBottomAllowance)
        };
        _capsuleAssembly.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _capsuleAssembly.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _capsuleAssembly.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        Grid.SetColumn(_leftEar, 0);
        Grid.SetColumn(capsuleHost, 1);
        Grid.SetColumn(_rightEar, 2);
        _capsuleAssembly.Children.Add(_leftEar);
        _capsuleAssembly.Children.Add(capsuleHost);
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

        _eqTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(45) };
        _eqTimer.Tick += (_, _) => AnimateEqualizerBars();

        IsVisibleChanged += (_, _) =>
        {
            UpdateEqTimerState();
            UpdateTickTimerState();
        };

        // Interactions on the obsidian capsule
        _capsuleBorder.MouseEnter += (_, _) =>
        {
            _hoverCloseTimer.Stop();
            if (!_isExpanded)
            {
                _idleNotchIndicator.Background = IdleBarHoverBrush;
                _idleNotchIndicator.Width = 32;
                // Do not auto-expand over an interactive OTP copy chip or landed screenshot
                if (_settingsStore.Current.Notch.ExpandOnHover && _activeOtp is null && _activeScreenshot is null)
                {
                    _hoverOpenTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(_settingsStore.Current.Notch.HoverExpandDelayMs, 60, 500));
                    _hoverOpenTimer.Start();
                }
            }
        };

        _capsuleBorder.MouseLeave += (_, _) =>
        {
            _hoverOpenTimer.Stop();
            _idleNotchIndicator.Background = IdleBarBrush;
            _idleNotchIndicator.Width = 24;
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
                SetDropZoneHighlight(true);
                SelectView(IslandView.Shelf, manual: true);
                if (!_isExpanded) Expand(autoSelectContext: false);
            }
        };
        DragOver += (_, e) =>
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
                e.Effects = DragDropEffects.Copy;
        };
        DragLeave += (_, _) => SetDropZoneHighlight(false);
        Drop += (_, e) =>
        {
            SetDropZoneHighlight(false);
            HandleFileDrop(e);
        };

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

        SelectView(IslandView.Tools, manual: false, animateTabSwitch: false);
    }

    public void RepositionAndStyle()
    {
        if (_isClosed) return;

        var mon = WindowEffectsBridge.Current?.GetPrimaryMonitor();
        double scale = mon is not null ? Math.Max(0.5, mon.DpiScale) : 1.0;
        double screenLeft = mon is not null ? mon.BoundsPx.Left / scale : 0;
        double screenTop = mon is not null ? mon.BoundsPx.Top / scale : 0;
        double screenWidth = mon is not null ? mon.BoundsPx.Width / scale : SystemParameters.PrimaryScreenWidth;

        var bar = _settingsStore.Current.TopBar;
        bool isMacNotch = _settingsStore.Current.Notch.Style == NotchVisualStyle.MacNotch;
        bool isFloatingBar = bar.Style == TopBarVisualStyle.FloatingIslands;
        double barH = Math.Clamp(bar.HeightPx, 26, 48);
        double compactH = ComputeCompactHeight();

        Left = Math.Round(screenLeft + ((screenWidth - HostWindowWidth) / 2.0));
        if (isMacNotch)
        {
            Top = screenTop;
        }
        else if (isFloatingBar)
        {
            // Match TopBarWindow's exact island vertical center!
            double topMargin = Math.Clamp(bar.TopMarginPx, 2, 12);
            Top = Math.Round(screenTop + topMargin + Math.Max(0, (barH - compactH) / 2.0));
        }
        else
        {
            Top = Math.Round(screenTop + Math.Max(2, (barH - compactH) / 2.0));
        }

        _leftEar.Visibility = isMacNotch ? Visibility.Visible : Visibility.Collapsed;
        _rightEar.Visibility = isMacNotch ? Visibility.Visible : Visibility.Collapsed;
        _capsuleBorder.Background = isMacNotch ? MacNotchSurfaceBrush : CapsuleSurfaceBrush;
        _capsuleBorder.BorderThickness = isMacNotch ? new Thickness(0, 0, 0, 1) : new Thickness(1);
        _topCatchLine.Visibility = isMacNotch ? Visibility.Collapsed : Visibility.Visible;
        _compactStrip.Height = compactH;

        _capsuleShadowNear.Margin = isMacNotch ? new Thickness(-2, 0, -2, -4) : new Thickness(-1.5, 1, -1.5, -3);
        _capsuleShadowMid.Margin = isMacNotch ? new Thickness(-5, 0, -5, -8) : new Thickness(-4, 2, -4, -6);
        _capsuleShadowFar.Margin = isMacNotch ? new Thickness(-9, 0, -9, -13) : new Thickness(-7.5, 3, -7.5, -10);

        RefreshVisualState(animate: false);
    }

    private double ComputeCompactHeight()
    {
        var bar = _settingsStore.Current.TopBar;
        bool isMacNotch = _settingsStore.Current.Notch.Style == NotchVisualStyle.MacNotch;
        double barH = Math.Clamp(bar.HeightPx, 26, 48);

        if (isMacNotch) return barH;
        // Match TopBarWindow FloatingIslands capsule height (barH - 2) for seamless optical alignment
        return bar.Style == TopBarVisualStyle.FloatingIslands
            ? Math.Max(24, barH - 2)
            : Math.Max(22, barH - 6);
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
            else if (!_isClosed && _settingsStore.Current.IsWidgetEnabled("media-notch"))
            {
                Show();
                RepositionAndStyle();
                UpdateEqTimerState();
                UpdateTickTimerState();
            }
        });
    }

    public void UpdateMedia(MediaSnapshot snap, LyricsDocument lyrics)
    {
        _mediaSnap = snap;
        _lyricsDoc = lyrics;
        UpdateMediaUi();
        UpdateEqTimerState();
        UpdateTickTimerState();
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

    public void SetActiveOtp(OtpNotification? otp)
    {
        _activeOtp = otp;
        if (otp is not null)
        {
            _otpSourceText.Text = otp.SourceApp;
            _otpCodeText.Text = otp.DisplayCode;
        }
        RefreshVisualState(animate: true);
    }

    public void SetActiveScreenshot(ScreenshotLandingItem? item)
    {
        _activeScreenshot = item;
        _activeScreenshotDragPath = null;
        if (item is not null && File.Exists(item.ImagePath))
        {
            _screenshotThumb.Source = LoadThumbBitmap(item.ImagePath, 96);
            _screenshotMetaText.Text = $"{item.WidthPx}×{item.HeightPx}";
            _activeScreenshotDragPath = PrepareFriendlyScreenshotDragFile(item);
        }
        else
        {
            _screenshotThumb.Source = null;
        }
        RefreshVisualState(animate: true);
    }

    public void SetUpcomingEvent(CalendarEventItem? ev)
    {
        if (Equals(_upcomingEvent, ev)) return;
        _upcomingEvent = ev;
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
            _ => "Ready to Focus"
        };

        int pct = (int)Math.Round(Math.Clamp(snap.Progress01, 0.0, 1.0) * 100);
        _focusRingPercent.Text = snap.Phase == FocusPhase.Idle ? $"{_activeFocusPreset}m" : $"{pct}%";
        if (_isExpanded && _activeView == IslandView.Focus)
            UpdateFocusRingGeometry(snap.Progress01);

        _focusStartPauseLabel.Text = snap.IsRunning
            ? "Pause"
            : snap.Phase == FocusPhase.Break ? "Start Break" : "Start Focus";
        _focusSessionsLabel.Text = snap.CompletedSessions == 0
            ? "No sessions yet today"
            : $"{snap.CompletedSessions} session{(snap.CompletedSessions == 1 ? "" : "s")} completed today";

        // Reflect active focus session right inside the Quick Actions Focus tile
        if (snap.Phase != FocusPhase.Idle)
        {
            _focusToolLabel.Text = snap.FormattedRemaining;
            _focusToolSub.Text = snap.Phase == FocusPhase.Break ? "Break" : snap.IsRunning ? "Focusing" : "Paused";
        }
        else
        {
            _focusToolLabel.Text = $"{_activeFocusPreset}m Focus";
            _focusToolSub.Text = "Timer";
        }

        RefreshVisualState(animate: true);
    }

    public void RefreshShelf()
    {
        int shelfGen = ++_shelfGen;
        _shelfList.Children.Clear();
        bool hasItems = _shelfFiles.Count > 0;
        if (!hasItems)
            _shelfMetaCache.Clear();
        _shelfDropZone.Visibility = hasItems ? Visibility.Collapsed : Visibility.Visible;
        _shelfStatusText.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
        _shelfStatusText.Text = $"{_shelfFiles.Count} item{(_shelfFiles.Count == 1 ? "" : "s")} ready · Drag any chip into another app";

        SetIslandPillEnabled(_shelfDragAllBtn, hasItems, isAccent: true);
        SetIslandPillEnabled(_shelfZipBtn, hasItems, isAccent: false);
        SetIslandPillEnabled(_shelfClearBtn, hasItems, isAccent: false);

        for (int i = 0; i < _shelfFiles.Count; i++)
            _shelfList.Children.Add(BuildShelfChip(_shelfFiles[i], shelfGen));

        RefreshVisualState(animate: true);
    }

    private static void SetIslandPillEnabled(Border pill, bool enabled, bool isAccent)
    {
        pill.IsHitTestVisible = enabled;
        pill.Opacity = enabled ? 1.0 : 0.38;
        if (isAccent)
        {
            pill.SetResourceReference(Border.BackgroundProperty, enabled ? "NotchAccentBrush" : "NotchSubtleFill");
            pill.BorderThickness = new Thickness(enabled ? 0 : 1);
            pill.BorderBrush = enabled ? Brushes.Transparent : SubtleTileBorderBrush;
            if (pill.Child is TextBlock tb)
                tb.SetResourceReference(TextBlock.ForegroundProperty, enabled ? "NotchAccentForegroundBrush" : "NotchTextPrimary");
        }
    }

    public void Expand(bool autoSelectContext)
    {
        if (_isClosed) return;

        if (autoSelectContext && !_manualTabSelected)
        {
            if (_mediaSnap.HasSession)
                SelectView(IslandView.Media, manual: false, animateTabSwitch: false);
            else if (_focus.Snapshot.Phase != FocusPhase.Idle)
                SelectView(IslandView.Focus, manual: false, animateTabSwitch: false);
            else if (_shelfFiles.Count > 0)
                SelectView(IslandView.Shelf, manual: false, animateTabSwitch: false);
            else
                SelectView(IslandView.Tools, manual: false, animateTabSwitch: false);
        }

        _isExpanded = true;
        RefreshHeaderStatus();
        RefreshSessionSwitcher();
        UpdateMediaUi();
        UpdatePrivacyUi();
        if (_activeView == IslandView.Focus)
            UpdateFocusRingGeometry(_focus.Snapshot.Progress01);
        UpdateTickTimerState();

        _expandedContainer.IsHitTestVisible = true;
        AnimateCapsuleGeometry(SpringConfig.NotchOpen);
    }

    public void Collapse()
    {
        if (!_isExpanded) return;
        _isExpanded = false;
        _manualTabSelected = false;
        UpdateTickTimerState();
        _expandedContainer.IsHitTestVisible = false;
        AnimateCapsuleGeometry(SpringConfig.NotchClose);
    }

    private void SelectView(IslandView view, bool manual, bool animateTabSwitch = true)
    {
        bool changed = _activeView != view;
        _activeView = view;
        if (manual) _manualTabSelected = true;

        _mediaView.Visibility = view == IslandView.Media ? Visibility.Visible : Visibility.Collapsed;
        _toolsView.Visibility = view == IslandView.Tools ? Visibility.Visible : Visibility.Collapsed;
        _shelfView.Visibility = view == IslandView.Shelf ? Visibility.Visible : Visibility.Collapsed;
        _focusView.Visibility = view == IslandView.Focus ? Visibility.Visible : Visibility.Collapsed;

        // Glide active segmented tab pill smoothly to selected slot
        int idx = Array.IndexOf(_modeOrder, view);
        double targetX = Math.Max(0, idx) * 28.0;
        if (animateTabSwitch && _isExpanded)
        {
            _springHost.Animate(_tabPillXSpring, targetX, x => _modeActivePillTransform.X = x, SpringConfig.SelectionGlide);
        }
        else
        {
            _tabPillXSpring.SnapTo(targetX);
            _modeActivePillTransform.X = targetX;
        }

        foreach (var kv in _modeButtons)
        {
            bool active = kv.Key == view;
            kv.Value.Opacity = active ? 1.0 : 0.52;
        }

        // Smooth ambient wash fade on Media tab
        double targetWash = (view == IslandView.Media && _mediaSnap.HasSession && _albumAccentColor.HasValue) ? 1.0 : 0.0;
        AnimateOpacity(_ambientWash, targetWash, animateTabSwitch && _isExpanded ? 220 : 0);

        // Gentle fade-in on tab switch inside expanded view
        if (changed && animateTabSwitch && _isExpanded)
        {
            UIElement activeEl = view switch
            {
                IslandView.Media => _mediaView,
                IslandView.Tools => _toolsView,
                IslandView.Shelf => _shelfView,
                _ => _focusView
            };
            activeEl.Opacity = 0.0;
            AnimateOpacity(activeEl, 1.0, 150);
        }

        if (view == IslandView.Focus && _isExpanded)
            UpdateFocusRingGeometry(_focus.Snapshot.Progress01);

        UpdateTickTimerState();

        if (_isExpanded)
            AnimateCapsuleGeometry(SpringConfig.OsdMorph);
    }

    private BitmapSource? GetCachedMiniArt(byte[]? bytes)
    {
        if (ReferenceEquals(bytes, _lastMiniThumbBytes))
            return _cachedMiniArt;

        _lastMiniThumbBytes = bytes;
        _cachedMiniArt = BitmapHelper.FromBytes(bytes, decodePixelWidth: 48);
        return _cachedMiniArt;
    }

    private BitmapSource? GetCachedCoverArt(byte[]? bytes)
    {
        if (ReferenceEquals(bytes, _lastCoverThumbBytes))
            return _cachedCoverArt;

        _lastCoverThumbBytes = bytes;
        _cachedCoverArt = BitmapHelper.FromBytes(bytes, decodePixelWidth: 128);
        return _cachedCoverArt;
    }

    private void SetCompactOsdIcon(string pathData, double size, string brushKey)
    {
        string key = $"{pathData}|{size:0.##}|{brushKey}";
        if (!string.Equals(key, _lastCompactOsdIconKey, StringComparison.Ordinal))
        {
            _lastCompactOsdIconKey = key;
            _osdIconHost.Child = CoveIcons.Create(pathData, size, brushKey);
        }
        _osdIconHost.Visibility = Visibility.Visible;
    }

    private void RefreshVisualState(bool animate)
    {
        if (_isClosed) return;

        bool showPrivacy = _settingsStore.Current.Notch.ShowPrivacyIndicators;
        _privacyMicBadge.Visibility = showPrivacy && _privacySnap.IsMicInUse ? Visibility.Visible : Visibility.Collapsed;
        _privacyCamBadge.Visibility = showPrivacy && _privacySnap.IsCameraInUse ? Visibility.Visible : Visibility.Collapsed;

        var focusSnap = _focus.Snapshot;
        bool focusActive = focusSnap.Phase != FocusPhase.Idle;

        if (_activeOsd is { } osd)
        {
            _otpCompactStrip.Visibility = Visibility.Collapsed;
            _screenshotCompactStrip.Visibility = Visibility.Collapsed;
            _idleNotchIndicator.Visibility = Visibility.Collapsed;
            _compactSplitGrid.Visibility = Visibility.Visible;
            _miniArtHost.Visibility = Visibility.Collapsed;
            _eqBarsPanel.Visibility = Visibility.Collapsed;
            _focusCompactBadge.Visibility = Visibility.Collapsed;

            SetCompactOsdIcon(ResolveOsdIconPath(osd), 13, "NotchTextPrimary");
            _compactLabel.Text = osd.Title;
            _compactLabel.HorizontalAlignment = HorizontalAlignment.Left;
            _compactLabel.Margin = new Thickness(0, 0, 4, 0);
            _compactLabel.Visibility = Visibility.Visible;

            if (osd.Progress01 is double prog)
            {
                double clamped = Math.Clamp(prog, 0.0, 1.0);
                _osdProgressTrack.Visibility = Visibility.Visible;
                _osdProgressFill.Width = clamped * 64.0;
                _osdValueText.Text = $"{(int)Math.Round(clamped * 100)}%";
                _osdValueText.Visibility = Visibility.Visible;
            }
            else
            {
                _osdProgressTrack.Visibility = Visibility.Collapsed;
                _osdValueText.Visibility = Visibility.Collapsed;
            }

            SetCapsuleOpacity(1.0);
        }
        else if (_activeOtp is not null)
        {
            _idleNotchIndicator.Visibility = Visibility.Collapsed;
            _compactSplitGrid.Visibility = Visibility.Collapsed;
            _screenshotCompactStrip.Visibility = Visibility.Collapsed;
            _otpCompactStrip.Visibility = Visibility.Visible;
            SetCapsuleOpacity(1.0);
        }
        else if (_activeScreenshot is not null)
        {
            _idleNotchIndicator.Visibility = Visibility.Collapsed;
            _compactSplitGrid.Visibility = Visibility.Collapsed;
            _otpCompactStrip.Visibility = Visibility.Collapsed;
            _screenshotCompactStrip.Visibility = Visibility.Visible;
            SetCapsuleOpacity(1.0);
        }
        else
        {
            _otpCompactStrip.Visibility = Visibility.Collapsed;
            _screenshotCompactStrip.Visibility = Visibility.Collapsed;
            _osdIconHost.Visibility = Visibility.Collapsed;
            _osdProgressTrack.Visibility = Visibility.Collapsed;
            _osdValueText.Visibility = Visibility.Collapsed;

            if (focusActive)
            {
                _focusCompactText.Text = focusSnap.Phase == FocusPhase.Break
                    ? $"Break {focusSnap.FormattedRemaining}"
                    : focusSnap.FormattedRemaining;
                _focusCompactBadge.Margin = _mediaSnap.HasSession ? new Thickness(6, 0, 0, 0) : new Thickness(0);
                _focusCompactBadge.Visibility = Visibility.Visible;
            }
            else
            {
                _focusCompactBadge.Visibility = Visibility.Collapsed;
            }

            if (_mediaSnap.HasSession)
            {
                _idleNotchIndicator.Visibility = Visibility.Collapsed;
                _compactSplitGrid.Visibility = Visibility.Visible;
                _compactLabel.Text = _mediaSnap.Title;
                _compactLabel.HorizontalAlignment = HorizontalAlignment.Center;
                _compactLabel.Margin = new Thickness(8, 0, 4, 0);
                _compactLabel.Visibility = Visibility.Visible;
                _eqBarsPanel.Visibility = _mediaSnap.IsPlaying ? Visibility.Visible : Visibility.Collapsed;

                var bmp = GetCachedMiniArt(_mediaSnap.ThumbnailBytes);
                if (bmp is not null)
                {
                    if (!ReferenceEquals(_miniArt.Source, bmp))
                        _miniArt.Source = bmp;
                    _miniArtHost.Visibility = Visibility.Visible;
                }
                else
                {
                    SetCompactOsdIcon(CoveIcons.Music, 12, "NotchAccentBrush");
                    _miniArtHost.Visibility = Visibility.Collapsed;
                }

                SetCapsuleOpacity(1.0);
            }
            else if (showPrivacy && (_privacySnap.IsMicInUse || _privacySnap.IsCameraInUse))
            {
                _idleNotchIndicator.Visibility = Visibility.Collapsed;
                _compactSplitGrid.Visibility = Visibility.Visible;
                _miniArtHost.Visibility = Visibility.Collapsed;
                _eqBarsPanel.Visibility = Visibility.Collapsed;
                string app = _privacySnap.CameraAppName ?? _privacySnap.MicAppName ?? "Live";
                _compactLabel.Text = _privacySnap.IsMicMuted ? $"{app} · Muted" : app;
                _compactLabel.HorizontalAlignment = HorizontalAlignment.Left;
                _compactLabel.Margin = new Thickness(4, 0, 6, 0);
                _compactLabel.Visibility = Visibility.Visible;
                SetCapsuleOpacity(1.0);
            }
            else if (focusActive)
            {
                _idleNotchIndicator.Visibility = Visibility.Collapsed;
                _compactSplitGrid.Visibility = Visibility.Visible;
                _miniArtHost.Visibility = Visibility.Collapsed;
                _eqBarsPanel.Visibility = Visibility.Collapsed;
                SetCompactOsdIcon(CoveIcons.Timer, 12, "NotchAccentBrush");
                _compactLabel.Visibility = Visibility.Collapsed;
                SetCapsuleOpacity(1.0);
            }
            else if (_shelfFiles.Count > 0)
            {
                _idleNotchIndicator.Visibility = Visibility.Collapsed;
                _compactSplitGrid.Visibility = Visibility.Visible;
                _miniArtHost.Visibility = Visibility.Collapsed;
                _eqBarsPanel.Visibility = Visibility.Collapsed;
                SetCompactOsdIcon(CoveIcons.Folder, 12.5, "NotchAccentBrush");
                _compactLabel.Text = $"{_shelfFiles.Count} on shelf";
                _compactLabel.HorizontalAlignment = HorizontalAlignment.Center;
                _compactLabel.Margin = new Thickness(2, 0, 4, 0);
                _compactLabel.Visibility = Visibility.Visible;
                SetCapsuleOpacity(1.0);
            }
            else if (_upcomingEvent is { } ev)
            {
                _idleNotchIndicator.Visibility = Visibility.Collapsed;
                _compactSplitGrid.Visibility = Visibility.Visible;
                _miniArtHost.Visibility = Visibility.Collapsed;
                _eqBarsPanel.Visibility = Visibility.Collapsed;
                SetCompactOsdIcon(CoveIcons.Calendar, 12, "NotchAccentBrush");
                int minsAway = (int)Math.Ceiling((ev.StartLocal - DateTimeOffset.Now).TotalMinutes);
                _compactLabel.Text = minsAway <= 0 ? $"Now · {ev.Title}" : $"In {minsAway}m · {ev.Title}";
                _compactLabel.HorizontalAlignment = HorizontalAlignment.Left;
                _compactLabel.Margin = new Thickness(2, 0, 4, 0);
                _compactLabel.Visibility = Visibility.Visible;
                SetCapsuleOpacity(1.0);
            }
            else
            {
                _miniArtHost.Visibility = Visibility.Collapsed;
                _eqBarsPanel.Visibility = Visibility.Collapsed;
                _compactLabel.Visibility = Visibility.Collapsed;
                _compactSplitGrid.Visibility = Visibility.Collapsed;
                _idleNotchIndicator.Visibility = Visibility.Visible;

                bool hiddenIdle = _settingsStore.Current.Notch.IdleMode == NotchIdleMode.HiddenUntilActive && !_isExpanded;
                SetCapsuleOpacity(hiddenIdle ? 0.08 : 1.0);
            }
        }

        // Balance compact strip padding depending on whether album art sits against left edge
        bool hasArt = _miniArtHost.Visibility == Visibility.Visible;
        _compactStrip.Margin = hasArt
            ? new Thickness(4, 0, 10, 0)
            : new Thickness(10, 0, 10, 0);

        if (_isExpanded)
            RefreshHeaderStatus();

        if (animate)
            AnimateCapsuleGeometry(_isExpanded ? SpringConfig.OsdMorph : SpringConfig.NotchClose);
        else
            SnapCapsuleGeometry();
    }

    private void SetCapsuleOpacity(double opacity)
    {
        _capsuleBorder.Opacity = opacity;
        _capsuleShadow.Opacity = opacity;
        _leftEar.Opacity = opacity;
        _rightEar.Opacity = opacity;
    }

    private (double Width, double Height, double Radius) ComputeTargetGeometry()
    {
        bool isMacNotch = _settingsStore.Current.Notch.Style == NotchVisualStyle.MacNotch;
        double compactH = ComputeCompactHeight();

        if (_isExpanded)
        {
            double expH = _activeView switch
            {
                IslandView.Media => HasActiveLyricsToShow() ? 248 : 186,
                IslandView.Tools => 198,
                IslandView.Shelf => _shelfFiles.Count == 0
                    ? 192
                    : Math.Min(288, 126 + (_shelfFiles.Count * 42)),
                IslandView.Focus => 186,
                _ => 188
            };
            return (ExpandedWidth, expH, 20);
        }

        double compactW;
        double targetCompactH = compactH;
        if (_activeOsd is { } osd)
        {
            double textW = MeasureTextWidth(osd.Title, 11.5, FontWeights.Medium, 150);
            compactW = osd.Progress01.HasValue
                ? Math.Clamp(textW + 148, 224, 300)
                : Math.Clamp(textW + 58, 152, 240);
        }
        else if (_activeOtp is { } otp)
        {
            double srcW = MeasureTextWidth(otp.SourceApp, 11, FontWeights.Medium, 100);
            double codeW = MeasureTextWidth(otp.DisplayCode, 12, FontWeights.SemiBold, 90);
            compactW = Math.Clamp(srcW + codeW + 114, 232, 344);
            targetCompactH = Math.Max(compactH, 34);
        }
        else if (_activeScreenshot is not null)
        {
            compactW = 296;
            targetCompactH = Math.Max(compactH, 48);
        }
        else if (_mediaSnap.HasSession)
        {
            double titleW = MeasureTextWidth(_mediaSnap.Title, 11.5, FontWeights.Medium, 152);
            double extra = (_mediaSnap.IsPlaying ? 28 : 10) +
                           (_focus.Snapshot.Phase != FocusPhase.Idle ? 68 : 0) +
                           (_privacySnap.IsMicInUse ? 12 : 0) +
                           (_privacySnap.IsCameraInUse ? 12 : 0);
            compactW = Math.Clamp(44 + titleW + extra, 184, 336);
        }
        else if (_settingsStore.Current.Notch.ShowPrivacyIndicators && (_privacySnap.IsMicInUse || _privacySnap.IsCameraInUse))
        {
            double textW = MeasureTextWidth(_compactLabel.Text, 11.5, FontWeights.Medium, 140);
            compactW = Math.Clamp(textW + 58, 148, 228);
        }
        else if (_focus.Snapshot.Phase != FocusPhase.Idle)
        {
            double badgeW = MeasureTextWidth(_focusCompactText.Text, 10.5, FontWeights.SemiBold, 110);
            compactW = Math.Clamp(badgeW + 58, 110, 168);
        }
        else if (_shelfFiles.Count > 0)
        {
            compactW = 148;
        }
        else if (_upcomingEvent is not null)
        {
            double evW = MeasureTextWidth(_compactLabel.Text, 11.5, FontWeights.Medium, 168);
            compactW = Math.Clamp(evW + 52, 144, 240);
        }
        else
        {
            compactW = isMacNotch ? 124 : 84;
        }

        _compactStrip.Height = targetCompactH;
        return (Math.Round(compactW), targetCompactH, isMacNotch ? Math.Min(16, targetCompactH * 0.45) : targetCompactH / 2.0);
    }

    private double MeasureTextWidth(string text, double fontSize, FontWeight weight, double maxWidth)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var typeface = weight == FontWeights.SemiBold
            ? UiTypefaceSemiBold
            : weight == FontWeights.Medium
                ? UiTypefaceMedium
                : UiTypefaceRegular;
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var ft = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            typeface,
            fontSize,
            Brushes.White,
            dpi);
        return Math.Min(maxWidth, Math.Ceiling(ft.Width));
    }

    private void AnimateCapsuleGeometry(SpringConfig config)
    {
        var (tw, th, tr) = ComputeTargetGeometry();
        bool isMacNotch = _settingsStore.Current.Notch.Style == NotchVisualStyle.MacNotch;
        double targetExpand = _isExpanded ? 1.0 : 0.0;

        if (_lastGeomTarget == (tw, th, tr, targetExpand, isMacNotch) &&
            _widthSpring.IsSettled && _heightSpring.IsSettled &&
            _radiusSpring.IsSettled && _expandSpring.IsSettled)
        {
            return;
        }
        _lastGeomTarget = (tw, th, tr, targetExpand, isMacNotch);

        _springHost.RespectReduceMotion = _settingsStore.Current.Theme.RespectReduceMotion;
        _springHost.Animate(_widthSpring, tw, w =>
        {
            double cw = Math.Max(68, w);
            _capsuleBorder.Width = cw;
            _capsuleShadow.Width = cw;
        }, config);
        _springHost.Animate(_heightSpring, th, h =>
        {
            double ch = Math.Max(22, h);
            _capsuleBorder.Height = ch;
            _capsuleShadow.Height = ch;
        }, config);
        _springHost.Animate(_radiusSpring, tr, r =>
        {
            double cr = Math.Max(4, r);
            var radius = isMacNotch
                ? new CornerRadius(0, 0, cr, cr)
                : new CornerRadius(cr);
            _capsuleBorder.CornerRadius = radius;
            SetCapsuleShadowCornerRadius(cr, isMacNotch);
            _ambientWash.CornerRadius = radius;
        }, config);

        _springHost.Animate(_expandSpring, targetExpand, p =>
        {
            double clamped = Math.Clamp(p, 0.0, 1.0);
            _compactStrip.Opacity = Math.Clamp(1.0 - (clamped * 2.4), 0.0, 1.0);
            _compactStrip.IsHitTestVisible = clamped < 0.2;

            double expOp = Math.Clamp((clamped - 0.20) / 0.80, 0.0, 1.0);
            _expandedContainer.Opacity = expOp;
            double scale = 0.965 + (0.035 * expOp);
            _expandedScale.ScaleX = scale;
            _expandedScale.ScaleY = scale;
            _expandedSlide.Y = -5.0 * (1.0 - expOp);
        }, config);
    }

    private void SetCapsuleShadowCornerRadius(double cr, bool isMacNotch)
    {
        if (isMacNotch)
        {
            _capsuleShadowNear.CornerRadius = new CornerRadius(0, 0, cr + 1.5, cr + 1.5);
            _capsuleShadowMid.CornerRadius = new CornerRadius(0, 0, cr + 3.5, cr + 3.5);
            _capsuleShadowFar.CornerRadius = new CornerRadius(0, 0, cr + 6.0, cr + 6.0);
        }
        else
        {
            _capsuleShadowNear.CornerRadius = new CornerRadius(cr + 1.5);
            _capsuleShadowMid.CornerRadius = new CornerRadius(cr + 3.5);
            _capsuleShadowFar.CornerRadius = new CornerRadius(cr + 6.0);
        }
    }

    private void SnapCapsuleGeometry()
    {
        var (tw, th, tr) = ComputeTargetGeometry();
        bool isMacNotch = _settingsStore.Current.Notch.Style == NotchVisualStyle.MacNotch;
        double exp = _isExpanded ? 1.0 : 0.0;
        _lastGeomTarget = (tw, th, tr, exp, isMacNotch);

        _widthSpring.SnapTo(tw);
        _heightSpring.SnapTo(th);
        _radiusSpring.SnapTo(tr);
        _expandSpring.SnapTo(exp);

        _capsuleBorder.Width = tw;
        _capsuleShadow.Width = tw;
        _capsuleBorder.Height = th;
        _capsuleShadow.Height = th;

        var snapRadius = isMacNotch ? new CornerRadius(0, 0, tr, tr) : new CornerRadius(tr);
        _capsuleBorder.CornerRadius = snapRadius;
        SetCapsuleShadowCornerRadius(tr, isMacNotch);
        _ambientWash.CornerRadius = snapRadius;

        _compactStrip.Opacity = _isExpanded ? 0.0 : 1.0;
        _expandedContainer.Opacity = _isExpanded ? 1.0 : 0.0;
        _expandedScale.ScaleX = 1.0;
        _expandedScale.ScaleY = 1.0;
        _expandedSlide.Y = 0.0;
    }

    private void RefreshHeaderStatus()
    {
        bool showPrivacy = _settingsStore.Current.Notch.ShowPrivacyIndicators && (_privacySnap.IsMicInUse || _privacySnap.IsCameraInUse);
        bool isLive = (_activeView == IslandView.Media && _mediaSnap.HasSession && _mediaSnap.IsPlaying) ||
                      (_activeView == IslandView.Focus && _focus.IsRunning);

        string sig = showPrivacy
            ? $"P|{_privacySnap.IsCameraInUse}|{_privacySnap.CameraAppName}|{_privacySnap.IsMicInUse}|{_privacySnap.MicAppName}|{_privacySnap.IsMicMuted}"
            : $"V|{(int)_activeView}|{_mediaSnap.HasSession}|{isLive}";

        if (string.Equals(sig, _lastHeaderSignature, StringComparison.Ordinal))
            return;
        _lastHeaderSignature = sig;

        _headerStatusStack.Children.Clear();

        if (showPrivacy)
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
            var lbl = new TextBlock
            {
                Text = text,
                FontSize = 11.5,
                FontWeight = FontWeights.Medium,
                VerticalAlignment = VerticalAlignment.Center
            };
            lbl.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
            lbl.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextPrimary");

            _headerStatusStack.Children.Add(dot);
            _headerStatusStack.Children.Add(lbl);

            if (_privacySnap.IsMicInUse)
            {
                var muteTxt = new TextBlock
                {
                    Text = _privacySnap.IsMicMuted ? "Unmute" : "Mute",
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold
                };
                muteTxt.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextPrimary");

                var muteChip = new Border
                {
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(7, 2, 7, 2),
                    Margin = new Thickness(8, 0, 0, 0),
                    Cursor = Cursors.Hand,
                    BorderThickness = new Thickness(0.5),
                    BorderBrush = _privacySnap.IsMicMuted ? DangerTileBorderBrush : SubtleTileBorderBrush,
                    Background = _privacySnap.IsMicMuted ? DangerTileFillBrush : Brushes.Transparent,
                    Child = muteTxt
                };
                if (!_privacySnap.IsMicMuted)
                    muteChip.SetResourceReference(Border.BackgroundProperty, "NotchSubtleFill");
                muteChip.MouseLeftButtonUp += (_, e) => { e.Handled = true; _privacy.ToggleMicMute(); };
                _headerStatusStack.Children.Add(muteChip);
            }
            return;
        }

        // Clean status indicator dot on active media/focus
        if (isLive)
        {
            var liveDot = new Ellipse
            {
                Width = 6,
                Height = 6,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            liveDot.SetResourceReference(Shape.FillProperty, "NotchAccentBrush");
            _headerStatusStack.Children.Add(liveDot);
        }

        var modeLabel = _activeView switch
        {
            IslandView.Media => _mediaSnap.HasSession ? "Now Playing" : "Media",
            IslandView.Tools => "Quick Actions",
            IslandView.Shelf => "Drop Shelf",
            IslandView.Focus => "Focus Timer",
            _ => "Cove"
        };
        var titleBlock = new TextBlock
        {
            Text = modeLabel,
            FontSize = 11.5,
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
            Width = 28,
            Height = 22,
            CornerRadius = new CornerRadius(6),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            Child = CoveIcons.Create(iconPath, 12.5, "NotchTextPrimary")
        };
        pill.MouseEnter += (_, _) =>
        {
            if (_activeView != view) pill.Opacity = 0.88;
        };
        pill.MouseLeave += (_, _) =>
        {
            if (_activeView != view) pill.Opacity = 0.52;
        };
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
        out Border coverGlow,
        out TextBlock titleText,
        out TextBlock artistText,
        out StackPanel expandedEqPanel,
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

        // Row 1: Generous 56x56 art with ambient backing glow + wide track metadata + live mini EQ
        var topRow = new Grid();
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        coverGlow = new Border
        {
            Width = 74,
            Height = 74,
            Margin = new Thickness(-9),
            CornerRadius = new CornerRadius(37),
            IsHitTestVisible = false,
            Opacity = 0.0
        };

        coverImage = new Image { Width = 56, Height = 56, Stretch = Stretch.UniformToFill };
        RenderOptions.SetBitmapScalingMode(coverImage, BitmapScalingMode.HighQuality);

        coverFallback = new Border
        {
            Child = CoveIcons.Create(CoveIcons.Music, 22, "NotchTextMuted"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var artGrid = new Grid();
        artGrid.Children.Add(coverFallback);
        artGrid.Children.Add(coverImage);

        var artBorder = new Border
        {
            Width = 56,
            Height = 56,
            CornerRadius = new CornerRadius(11),
            BorderThickness = new Thickness(1),
            BorderBrush = ArtRimBrush,
            Cursor = Cursors.Hand,
            ToolTip = "Click to focus media app",
            Child = artGrid
        };
        artBorder.SetResourceReference(Border.BackgroundProperty, "NotchSubtleFill");
        CoveUiChrome.AttachRoundedClip(artBorder, 11);
        artBorder.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            _media.FocusActiveMediaApp();
            Collapse();
        };

        var artSlot = new Grid();
        artSlot.Children.Add(coverGlow);
        artSlot.Children.Add(artBorder);
        topRow.Children.Add(artSlot);

        var metaStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 10, 0)
        };
        titleText = new TextBlock
        {
            Text = "Nothing playing",
            FontSize = 14,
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
        artistText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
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

        expandedEqPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Height = 16,
            Margin = new Thickness(4, 0, 2, 0),
            Visibility = Visibility.Collapsed
        };
        for (int i = 0; i < _expandedEqBars.Length; i++)
        {
            var scale = new ScaleTransform(1.0, 0.375);
            _expandedEqScales[i] = scale;
            var bar = new Border
            {
                Width = 2.5,
                Height = 16,
                CornerRadius = new CornerRadius(1.25),
                Margin = new Thickness(i == 0 ? 0 : 2, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = scale
            };
            bar.SetResourceReference(Border.BackgroundProperty, "NotchAccentBrush");
            _expandedEqBars[i] = bar;
            expandedEqPanel.Children.Add(bar);
        }
        Grid.SetColumn(expandedEqPanel, 2);
        topRow.Children.Add(expandedEqPanel);
        panel.Children.Add(topRow);

        // Row 2: Clean full-width scrub slider with tabular timestamps
        var seekGrid = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        seekGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
        seekGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        seekGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });

        elapsedText = MakeTimeLabel("0:00", HorizontalAlignment.Left);
        durationText = MakeTimeLabel("0:00", HorizontalAlignment.Right);

        seekSlider = new Slider { Minimum = 0, Maximum = 100, Value = 0, Margin = new Thickness(4, 0, 4, 0) };
        seekSlider.SetResourceReference(FrameworkElement.StyleProperty, "NotchSliderStyle");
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

        // Row 3: Clean balanced transport strip
        var transportRow = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        transportRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        transportRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        transportRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var openAppBtn = MakeTransportIconBtn(CoveIcons.ExternalWindow, "Focus media app", () =>
        {
            _media.FocusActiveMediaApp();
            Collapse();
        }, 28, 12, "NotchTextMuted");
        openAppBtn.HorizontalAlignment = HorizontalAlignment.Left;
        transportRow.Children.Add(openAppBtn);

        var transport = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        transport.Children.Add(MakeMediaButton(CoveIcons.PrevFilled, "Previous", () => _ = _media.PreviousAsync(), primary: false, out _));
        transport.Children.Add(MakeMediaButton(CoveIcons.PlayFilled, "Play / Pause", () => _ = _media.TogglePlayPauseAsync(), primary: true, out playPauseIconHost));
        transport.Children.Add(MakeMediaButton(CoveIcons.NextFilled, "Next", () => _ = _media.NextAsync(), primary: false, out _));
        Grid.SetColumn(transport, 1);
        transportRow.Children.Add(transport);

        panel.Children.Add(transportRow);

        // Collapsible synced lyrics drawer (hidden completely when no lyrics found)
        var divider = new Border { Height = 1, Margin = new Thickness(0, 10, 0, 8) };
        divider.SetResourceReference(Border.BackgroundProperty, "NotchBorderBrush");

        lyricPrev = new TextBlock { FontSize = 10.5, TextTrimming = TextTrimming.CharacterEllipsis, TextAlignment = TextAlignment.Center, Opacity = 0.44 };
        lyricPrev.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        lyricPrev.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextSecondary");

        lyricCurrent = new TextBlock { FontSize = 12.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 2, 0, 2) };
        lyricCurrent.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
        lyricCurrent.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextPrimary");

        lyricNext = new TextBlock { FontSize = 10.5, TextTrimming = TextTrimming.CharacterEllipsis, TextAlignment = TextAlignment.Center, Opacity = 0.56 };
        lyricNext.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        lyricNext.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextSecondary");

        var lyricsStack = new StackPanel();
        lyricsStack.Children.Add(divider);
        lyricsStack.Children.Add(lyricPrev);
        lyricsStack.Children.Add(lyricCurrent);
        lyricsStack.Children.Add(lyricNext);

        lyricsContainer = new Border { Child = lyricsStack, Visibility = Visibility.Collapsed };
        panel.Children.Add(lyricsContainer);

        return panel;
    }

    private UIElement BuildToolsView(
        out Border micTile,
        out TextBlock micLabel,
        out TextBlock micSub,
        out Border micIconHost,
        out TextBlock focusLabel,
        out TextBlock focusSub)
    {
        var grid = new Grid();
        for (int c = 0; c < 4; c++)
        {
            if (c > 0) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(8) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        void Place(UIElement el, int row, int col)
        {
            Grid.SetRow(el, row * 2);
            Grid.SetColumn(el, col * 2);
            grid.Children.Add(el);
        }

        Place(MakeToolTile(CoveIcons.Search, "Spotlight", "Alt+Space", "Search apps & files", () => { Collapse(); _actions.OpenSpotlight(); }, out _, out _, out _), 0, 0);
        Place(MakeToolTile(CoveIcons.Clipboard, "Clipboard", "Alt+V", "Clipboard history", () => { Collapse(); _actions.OpenClipboard(); }, out _, out _, out _), 0, 1);
        Place(MakeToolTile(CoveIcons.Note, "Scratchpad", "Alt+N", "Quick notes", () => { Collapse(); _actions.OpenScratchpad(); }, out _, out _, out _), 0, 2);
        micTile = MakeToolTile(CoveIcons.Mic, "Mic Live", "Toggle", "Toggle microphone mute", () => _privacy.ToggleMicMute(), out micLabel, out micSub, out micIconHost);
        Place(micTile, 0, 3);

        Place(MakeToolTile(CoveIcons.ScanText, "Screen OCR", "Alt+⇧+O", "Extract text from screen", () => { Collapse(); _actions.StartOcrCapture(); }, out _, out _, out _), 1, 0);
        Place(MakeToolTile(CoveIcons.Pipette, "Color Pick", "Alt+⇧+C", "Sample pixel color", () => { Collapse(); _actions.StartColorPicker(); }, out _, out _, out _), 1, 1);
        Place(MakeToolTile(CoveIcons.Crop, "Pin Region", "Alt+⇧+S", "Capture & pin region", () => { Collapse(); _actions.StartRegionCapture(); }, out _, out _, out _), 1, 2);
        Place(MakeToolTile(CoveIcons.Timer, "Focus", "Timer", "Open Focus Timer", () =>
        {
            if (_focus.Snapshot.Phase == FocusPhase.Idle)
            {
                _focus.SetPreset(25, 5);
                HighlightFocusPreset(25, animate: false);
                _focus.TogglePause();
            }
            SelectView(IslandView.Focus, manual: true);
            RefreshFocus();
        }, out focusLabel, out focusSub, out _), 1, 3);

        return grid;
    }

    private Border MakeToolTile(
        string iconPath,
        string title,
        string subText,
        string tooltip,
        Action onClick,
        out TextBlock titleBlock,
        out TextBlock subBlock,
        out Border iconHost)
    {
        iconHost = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = CoveIcons.Create(iconPath, 16, "NotchTextPrimary")
        };

        titleBlock = new TextBlock
        {
            Text = title,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 6, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        titleBlock.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        titleBlock.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextPrimary");
        Typography.SetNumeralAlignment(titleBlock, FontNumeralAlignment.Tabular);

        subBlock = new TextBlock
        {
            Text = subText,
            FontSize = 9.5,
            Margin = new Thickness(0, 1.5, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            Opacity = 0.72,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        subBlock.SetResourceReference(TextBlock.FontFamilyProperty, "FontMono");
        subBlock.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextMuted");

        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(iconHost);
        stack.Children.Add(titleBlock);
        stack.Children.Add(subBlock);

        var tile = new Border
        {
            Height = 64,
            CornerRadius = new CornerRadius(11),
            BorderThickness = new Thickness(1),
            BorderBrush = SubtleTileBorderBrush,
            Padding = new Thickness(6, 7, 6, 6),
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            Child = stack
        };
        tile.SetResourceReference(Border.BackgroundProperty, "NotchSubtleFill");

        tile.MouseEnter += (_, _) =>
        {
            if (tile == _micToolTile && _privacySnap.IsMicMuted)
            {
                tile.BorderBrush = DangerTileBorderBrush;
                return;
            }
            tile.SetResourceReference(Border.BackgroundProperty, "NotchHoverFill");
            tile.BorderBrush = SubtleHoverBorderBrush;
        };
        tile.MouseLeave += (_, _) =>
        {
            if (tile == _micToolTile && _privacySnap.IsMicMuted)
            {
                tile.Background = DangerTileFillBrush;
                tile.BorderBrush = DangerTileBorderBrush;
            }
            else
            {
                tile.SetResourceReference(Border.BackgroundProperty, "NotchSubtleFill");
                tile.BorderBrush = SubtleTileBorderBrush;
            }
        };
        tile.MouseLeftButtonUp += (_, e) => { e.Handled = true; onClick(); };
        return tile;
    }

    private UIElement BuildShelfView(
        out StackPanel shelfList,
        out Border dropZone,
        out Rectangle dropDash,
        out TextBlock statusText,
        out Border dragAllBtn,
        out Border zipBtn,
        out Border clearBtn)
    {
        var panel = new StackPanel();

        statusText = new TextBlock
        {
            Text = string.Empty,
            FontSize = 11,
            Margin = new Thickness(2, 0, 2, 6),
            Visibility = Visibility.Collapsed
        };
        statusText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        statusText.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextSecondary");
        panel.Children.Add(statusText);

        var iconBadge = new Border
        {
            Width = 30,
            Height = 30,
            CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 6),
            Child = CoveIcons.Create(CoveIcons.Folder, 15, "NotchTextSecondary")
        };
        iconBadge.SetResourceReference(Border.BackgroundProperty, "NotchSubtleFill");

        var dropTitle = new TextBlock
        {
            Text = "Drop files here",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        dropTitle.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        dropTitle.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextPrimary");

        var dropHint = new TextBlock
        {
            Text = "Carry files across workspaces · Drop images for OCR",
            FontSize = 10.5,
            Margin = new Thickness(0, 2, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        dropHint.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        dropHint.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextMuted");

        var dropStack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        dropStack.Children.Add(iconBadge);
        dropStack.Children.Add(dropTitle);
        dropStack.Children.Add(dropHint);

        dropDash = new Rectangle
        {
            RadiusX = 11,
            RadiusY = 11,
            StrokeThickness = 1,
            StrokeDashArray = new DoubleCollection { 4, 4 },
            IsHitTestVisible = false
        };
        dropDash.SetResourceReference(Shape.StrokeProperty, "NotchBorderBrush");

        var dropGrid = new Grid { Height = 86 };
        dropGrid.Children.Add(dropDash);
        dropGrid.Children.Add(dropStack);

        dropZone = new Border
        {
            CornerRadius = new CornerRadius(11),
            Margin = new Thickness(0, 0, 0, 2),
            Child = dropGrid
        };
        dropZone.SetResourceReference(Border.BackgroundProperty, "NotchSubtleFill");
        panel.Children.Add(dropZone);

        shelfList = new StackPanel();
        var scroller = new ScrollViewer { MaxHeight = 148, Content = shelfList };
        scroller.SetResourceReference(FrameworkElement.StyleProperty, "LiquidThinScrollViewer");
        panel.Children.Add(scroller);

        var actionsRow = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        actionsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actionsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        actionsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actionsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        actionsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actionsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        actionsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        dragAllBtn = MakeIslandActionPill("Drag All Out", accent: true, () => { }, out _);
        var capturedDrag = dragAllBtn;
        dragAllBtn.MouseMove += (_, e) =>
        {
            if (e.LeftButton == MouseButtonState.Pressed && _shelfFiles.Count > 0)
            {
                _isDraggingOut = true;
                try
                {
                    var data = new DataObject(DataFormats.FileDrop, _shelfFiles.ToArray());
                    DragDrop.DoDragDrop(capturedDrag, data, DragDropEffects.Copy | DragDropEffects.Move);
                }
                finally { _isDraggingOut = false; }
            }
        };

        var stashClip = MakeIslandActionPill("+ Clipboard", accent: false, StashFromClipboard, out _);
        zipBtn = MakeIslandActionPill("Zip", accent: false, ZipShelfItems, out _);
        clearBtn = MakeIslandActionPill("Clear", accent: false, () =>
        {
            _shelfFiles.Clear();
            RefreshShelf();
        }, out _);

        SetIslandPillEnabled(dragAllBtn, false, isAccent: true);
        SetIslandPillEnabled(zipBtn, false, isAccent: false);
        SetIslandPillEnabled(clearBtn, false, isAccent: false);

        Grid.SetColumn(dragAllBtn, 0);
        Grid.SetColumn(stashClip, 2);
        Grid.SetColumn(zipBtn, 4);
        Grid.SetColumn(clearBtn, 6);
        actionsRow.Children.Add(dragAllBtn);
        actionsRow.Children.Add(stashClip);
        actionsRow.Children.Add(zipBtn);
        actionsRow.Children.Add(clearBtn);
        panel.Children.Add(actionsRow);

        return panel;
    }

    private void SetDropZoneHighlight(bool active)
    {
        if (active)
        {
            _shelfDropDash.SetResourceReference(Shape.StrokeProperty, "NotchAccentBrush");
            _shelfDropZone.SetResourceReference(Border.BackgroundProperty, "NotchAccentSoftFill");
        }
        else
        {
            _shelfDropDash.SetResourceReference(Shape.StrokeProperty, "NotchBorderBrush");
            _shelfDropZone.SetResourceReference(Border.BackgroundProperty, "NotchSubtleFill");
        }
    }

    private Border BuildShelfChip(string path, int shelfGen)
    {
        bool isImg = IsImageFile(path);
        bool hasCached = _shelfMetaCache.TryGetValue(path, out var cachedMeta);

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        Image? thumbImg = null;
        Border? nonImgBadge = null;
        UIElement thumb;
        if (isImg)
        {
            thumbImg = new Image
            {
                Width = 24,
                Height = 24,
                Stretch = Stretch.UniformToFill,
                Source = hasCached ? cachedMeta.Thumb : null
            };
            var thumbBorder = new Border
            {
                Width = 24,
                Height = 24,
                CornerRadius = new CornerRadius(5),
                BorderThickness = new Thickness(0.5),
                BorderBrush = ArtRimBrush,
                HorizontalAlignment = HorizontalAlignment.Left,
                Child = thumbImg
            };
            thumbBorder.SetResourceReference(Border.BackgroundProperty, "NotchSubtleFill");
            CoveUiChrome.AttachRoundedClip(thumbBorder, 5);
            thumb = thumbBorder;
        }
        else
        {
            nonImgBadge = new Border
            {
                Width = 24,
                Height = 24,
                CornerRadius = new CornerRadius(5),
                HorizontalAlignment = HorizontalAlignment.Left,
                Child = CoveIcons.Create(
                    hasCached && cachedMeta.IsDir ? CoveIcons.Folder : CoveIcons.FileDoc,
                    13,
                    "NotchTextSecondary")
            };
            nonImgBadge.SetResourceReference(Border.BackgroundProperty, "NotchSubtleFill");
            thumb = nonImgBadge;
        }

        var meta = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var name = new TextBlock
        {
            Text = System.IO.Path.GetFileName(path),
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = path
        };
        name.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        name.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextPrimary");
        meta.Children.Add(name);

        var sub = new TextBlock
        {
            Text = hasCached ? cachedMeta.SizeLabel : string.Empty,
            FontSize = 9.5,
            Visibility = hasCached && !string.IsNullOrEmpty(cachedMeta.SizeLabel) ? Visibility.Visible : Visibility.Collapsed
        };
        sub.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        sub.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextMuted");
        meta.Children.Add(sub);
        Grid.SetColumn(meta, 1);

        if (!hasCached)
        {
            _ = Task.Run(() => LoadShelfEntryMetadata(path, isImg)).ContinueWith(t =>
            {
                if (_isClosed || t.IsFaulted || t.IsCanceled)
                    return;
                var loaded = t.Result;
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (_isClosed) return;
                    if (_shelfMetaCache.Count >= MaxShelfMetaCache && !_shelfMetaCache.ContainsKey(path))
                        _shelfMetaCache.Clear();
                    _shelfMetaCache[path] = loaded;

                    if (shelfGen != _shelfGen)
                        return;

                    if (thumbImg is not null && loaded.Thumb is not null)
                        thumbImg.Source = loaded.Thumb;
                    else if (nonImgBadge is not null && loaded.IsDir)
                        nonImgBadge.Child = CoveIcons.Create(CoveIcons.Folder, 13, "NotchTextSecondary");

                    if (!string.IsNullOrEmpty(loaded.SizeLabel))
                    {
                        sub.Text = loaded.SizeLabel;
                        sub.Visibility = Visibility.Visible;
                    }
                });
            }, TaskScheduler.Default);
        }

        var btns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (isImg)
            btns.Children.Add(MakeMiniShelfIcon(CoveIcons.ScanText, "Extract text (OCR)", () => _ = RunOcrOnShelfImageAsync(path)));

        btns.Children.Add(MakeMiniShelfIcon(CoveIcons.Clipboard, "Copy path", () =>
        {
            try { WpfClipboard.SetText(path); } catch { }
            _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE8C8", "Path Copied", DurationMs: 900));
        }));
        btns.Children.Add(MakeMiniShelfIcon(CoveIcons.Close, "Remove", () =>
        {
            _shelfFiles.Remove(path);
            _shelfMetaCache.Remove(path);
            RefreshShelf();
        }));
        Grid.SetColumn(btns, 2);

        row.Children.Add(thumb);
        row.Children.Add(meta);
        row.Children.Add(btns);

        var chip = new Border
        {
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1),
            BorderBrush = SubtleTileBorderBrush,
            Padding = new Thickness(7, 5, 5, 5),
            Margin = new Thickness(0, 2, 0, 2),
            Cursor = Cursors.Hand,
            Child = row
        };
        chip.SetResourceReference(Border.BackgroundProperty, "NotchSubtleFill");
        chip.MouseEnter += (_, _) =>
        {
            chip.SetResourceReference(Border.BackgroundProperty, "NotchHoverFill");
            chip.BorderBrush = SubtleHoverBorderBrush;
        };
        chip.MouseLeave += (_, _) =>
        {
            chip.SetResourceReference(Border.BackgroundProperty, "NotchSubtleFill");
            chip.BorderBrush = SubtleTileBorderBrush;
        };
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

    private static (BitmapSource? Thumb, string SizeLabel, bool IsDir) LoadShelfEntryMetadata(string path, bool isImg)
    {
        bool isDir = false;
        try { isDir = Directory.Exists(path); } catch { }

        string sizeLabel = isDir ? "Folder" : FormatFileSize(path);
        BitmapSource? thumb = null;
        if (isImg && !isDir)
        {
            try
            {
                if (File.Exists(path))
                {
                    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    var bi = new BitmapImage();
                    bi.BeginInit();
                    bi.CacheOption = BitmapCacheOption.OnLoad;
                    bi.DecodePixelWidth = 48;
                    bi.StreamSource = fs;
                    bi.EndInit();
                    bi.Freeze();
                    thumb = bi;
                }
            }
            catch { }
        }

        return (thumb, sizeLabel, isDir);
    }

    private Border MakeMiniShelfIcon(string iconPath, string tooltip, Action onClick)
    {
        var b = new Border
        {
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(3, 0, 0, 0),
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            Background = Brushes.Transparent,
            Child = CoveIcons.Create(iconPath, 12, "NotchTextSecondary")
        };
        b.MouseEnter += (_, _) => b.SetResourceReference(Border.BackgroundProperty, "NotchHoverFill");
        b.MouseLeave += (_, _) => b.Background = Brushes.Transparent;
        b.MouseLeftButtonUp += (_, e) => { e.Handled = true; onClick(); };
        return b;
    }

    private UIElement BuildFocusView(
        out WpfPath ringArc,
        out TextBlock ringPercent,
        out TextBlock phaseLabel,
        out TextBlock timeLabel,
        out Border presetPill,
        out Border startPauseBtn,
        out TextBlock startPauseLabel,
        out TextBlock sessionsLabel)
    {
        // Balanced horizontal hero layout: Circular progress ring (left) + Countdown & controls (right)
        var grid = new Grid { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 2, 0, 2) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(116) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Left: Crisp 96x96 circular progress ring
        var ringBg = new Ellipse
        {
            Width = 92,
            Height = 92,
            StrokeThickness = 5,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        ringBg.SetResourceReference(Shape.StrokeProperty, "NotchTrackFill");

        ringArc = new WpfPath
        {
            Width = 92,
            Height = 92,
            StrokeThickness = 5,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        ringArc.SetResourceReference(Shape.StrokeProperty, "NotchAccentBrush");

        ringPercent = new TextBlock
        {
            Text = "25m",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        ringPercent.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
        ringPercent.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextPrimary");
        Typography.SetNumeralAlignment(ringPercent, FontNumeralAlignment.Tabular);

        var ringHost = new Grid { Width = 92, Height = 92, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        ringHost.Children.Add(ringBg);
        ringHost.Children.Add(ringArc);
        ringHost.Children.Add(ringPercent);
        grid.Children.Add(ringHost);

        // Right: Phase, crisp 32px tabular countdown, preset switcher, Start/Pause + Reset
        var right = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

        var topMeta = new Grid();
        topMeta.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topMeta.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        phaseLabel = new TextBlock
        {
            Text = "Ready to Focus",
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center
        };
        phaseLabel.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        phaseLabel.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextSecondary");

        sessionsLabel = new TextBlock
        {
            Text = "No sessions yet today",
            FontSize = 10,
            VerticalAlignment = VerticalAlignment.Center
        };
        sessionsLabel.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        sessionsLabel.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextMuted");
        Grid.SetColumn(sessionsLabel, 1);

        topMeta.Children.Add(phaseLabel);
        topMeta.Children.Add(sessionsLabel);

        timeLabel = new TextBlock
        {
            Text = "25:00",
            FontSize = 32,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, -1, 0, 8)
        };
        timeLabel.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
        timeLabel.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextPrimary");
        Typography.SetNumeralAlignment(timeLabel, FontNumeralAlignment.Tabular);

        var controlsBar = new Grid();
        controlsBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        controlsBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        controlsBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Preset segmented control with gliding pill
        var presetGrid = new Grid { Height = 24 };
        presetPill = new Border
        {
            Width = 36,
            Height = 24,
            CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            BorderThickness = new Thickness(0.5),
            BorderBrush = SubtleTileBorderBrush,
            IsHitTestVisible = false,
            RenderTransform = _focusPresetPillTransform
        };
        presetPill.SetResourceReference(Border.BackgroundProperty, "NotchHoverFill");

        var presetStrip = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (int mins in _focusPresets)
        {
            int m = mins;
            var chipTxt = new TextBlock
            {
                Text = $"{m}m",
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            chipTxt.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextSecondary");

            var chip = new Border
            {
                Width = 36,
                Height = 24,
                CornerRadius = new CornerRadius(6),
                Cursor = Cursors.Hand,
                Background = Brushes.Transparent,
                Child = chipTxt
            };
            chip.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                _focus.SetPreset(m, Math.Max(3, m / 5));
                HighlightFocusPreset(m, animate: true);
                RefreshFocus();
            };
            _focusPresetChips[m] = chip;
            presetStrip.Children.Add(chip);
        }

        presetGrid.Children.Add(presetPill);
        presetGrid.Children.Add(presetStrip);

        var presetTrack = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(2),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = presetGrid
        };
        presetTrack.SetResourceReference(Border.BackgroundProperty, "NotchSubtleFill");
        presetTrack.SetResourceReference(Border.BorderBrushProperty, "NotchBorderBrush");

        var primaryRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        startPauseBtn = MakeIslandActionPill("Start Focus", accent: true, () => { _focus.TogglePause(); RefreshFocus(); }, out startPauseLabel);
        startPauseBtn.MinWidth = 86;
        var resetBtn = MakeMiniShelfIcon(CoveIcons.Refresh, "Reset timer", () => { _focus.Reset(); RefreshFocus(); });
        resetBtn.Width = 28;
        resetBtn.Height = 28;
        resetBtn.CornerRadius = new CornerRadius(7);
        resetBtn.Margin = new Thickness(6, 0, 0, 0);
        resetBtn.SetResourceReference(Border.BackgroundProperty, "NotchSubtleFill");
        resetBtn.BorderThickness = new Thickness(1);
        resetBtn.BorderBrush = SubtleTileBorderBrush;
        resetBtn.MouseLeave += (_, _) => resetBtn.SetResourceReference(Border.BackgroundProperty, "NotchSubtleFill");

        primaryRow.Children.Add(startPauseBtn);
        primaryRow.Children.Add(resetBtn);
        Grid.SetColumn(primaryRow, 2);

        controlsBar.Children.Add(presetTrack);
        controlsBar.Children.Add(primaryRow);

        right.Children.Add(topMeta);
        right.Children.Add(timeLabel);
        right.Children.Add(controlsBar);
        Grid.SetColumn(right, 1);
        grid.Children.Add(right);

        HighlightFocusPreset(25, animate: false);
        UpdateFocusRingGeometry(0);
        return grid;
    }

    private void UpdateFocusRingGeometry(double progress01)
    {
        double clamped = Math.Clamp(progress01, 0.0, 1.0);
        int bucket = clamped <= 0.002 ? 0 : (int)Math.Round(clamped * 200.0);
        if (bucket == _lastFocusRingBucket)
            return;
        _lastFocusRingBucket = bucket;

        if (bucket == 0)
        {
            _focusRingArc.Data = null;
            return;
        }

        // Match Ellipse(92x92, StrokeThickness=5) centerline radius: (92 - 5) / 2 = 43.5
        double angleDeg = Math.Min(359.5, clamped * 360.0);
        double rad = (angleDeg - 90.0) * Math.PI / 180.0;
        const double cx = 46.0, cy = 46.0, r = 43.5;
        var start = new Point(cx, cy - r);
        var end = new Point(cx + r * Math.Cos(rad), cy + r * Math.Sin(rad));

        var fig = new PathFigure { StartPoint = start, IsClosed = false };
        fig.Segments.Add(new ArcSegment(end, new Size(r, r), 0, angleDeg > 180.0, SweepDirection.Clockwise, true));
        var geom = new PathGeometry([fig]);
        geom.Freeze();
        _focusRingArc.Data = geom;
    }

    private void HighlightFocusPreset(int activeMinutes, bool animate)
    {
        _activeFocusPreset = activeMinutes;
        int idx = Array.IndexOf(_focusPresets, activeMinutes);
        double targetX = Math.Max(0, idx) * 36.0;

        if (animate && _isExpanded)
            _springHost.Animate(_focusPillXSpring, targetX, x => _focusPresetPillTransform.X = x, SpringConfig.SelectionGlide);
        else
        {
            _focusPillXSpring.SnapTo(targetX);
            _focusPresetPillTransform.X = targetX;
        }

        foreach (var kv in _focusPresetChips)
        {
            bool active = kv.Key == activeMinutes;
            if (kv.Value.Child is TextBlock tb)
                tb.SetResourceReference(TextBlock.ForegroundProperty, active ? "NotchTextPrimary" : "NotchTextSecondary");
        }
    }

    private void UpdatePlayPauseIcon(bool isPlaying)
    {
        if (_lastPlayPausePlaying == isPlaying)
            return;
        _lastPlayPausePlaying = isPlaying;
        _playPauseIconHost.Child = CoveIcons.Create(
            isPlaying ? CoveIcons.PauseFilled : CoveIcons.PlayFilled,
            14,
            "NotchTextPrimary",
            filled: true,
            opticalOffsetX: isPlaying ? 0 : 1.5);
    }

    private void UpdateMediaUi()
    {
        if (!_mediaSnap.HasSession)
        {
            _titleText.Text = "Nothing playing";
            _artistText.Text = "Start audio in Spotify, Chrome, or VLC";
            _coverImage.Source = null;
            _coverFallback.Visibility = Visibility.Visible;
            _coverGlow.Opacity = 0.0;
            _expandedEqPanel.Visibility = Visibility.Collapsed;
            UpdatePlayPauseIcon(isPlaying: false);
            _seekSlider.IsEnabled = false;
            _seekSlider.Value = 0;
            _elapsedText.Text = "0:00";
            _durationText.Text = "0:00";
            _lastElapsedSecond = -1;
            _lastLyricIdx = int.MinValue;
            _lastArtColorKey = string.Empty;
            _ambientColorGeneration++;
            _lyricsContainer.Visibility = Visibility.Collapsed;
            _albumAccentColor = null;
            UpdateEqBarTint(null);
            AnimateOpacity(_ambientWash, 0.0, 200);
            return;
        }

        _titleText.Text = _mediaSnap.Title;
        _artistText.Text = string.IsNullOrWhiteSpace(_mediaSnap.Artist) ? _mediaSnap.Album : _mediaSnap.Artist;
        _expandedEqPanel.Visibility = _mediaSnap.IsPlaying ? Visibility.Visible : Visibility.Collapsed;
        UpdatePlayPauseIcon(_mediaSnap.IsPlaying);

        var bmp = GetCachedCoverArt(_mediaSnap.ThumbnailBytes);
        if (!ReferenceEquals(_coverImage.Source, bmp))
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
        int gen = ++_ambientColorGeneration;

        if (bmp is null)
        {
            _albumAccentColor = null;
            _ambientWash.Background = null;
            AnimateOpacity(_ambientWash, 0.0, 0);
            _coverGlow.Opacity = 0;
            UpdateEqBarTint(null);
            return;
        }

        // Offload pixel scanning to background thread (bmp is frozen by BitmapHelper.FromBytes)
        _ = Task.Run(() =>
        {
            Color color;
            try { color = SampleVibrantColor(bmp); }
            catch { color = Color.FromRgb(91, 164, 255); }

            // Build & freeze brushes on background thread to avoid UI allocations
            var grad = new LinearGradientBrush
            {
                StartPoint = new Point(0.0, 0.0),
                EndPoint = new Point(0.9, 1.0),
                GradientStops = new GradientStopCollection
                {
                    new(Color.FromArgb(72, color.R, color.G, color.B), 0.0),
                    new(Color.FromArgb(26, color.R, color.G, color.B), 0.42),
                    new(Color.FromArgb(0, color.R, color.G, color.B), 1.0)
                }
            };
            grad.Freeze();

            // Soft radial halo replaces BlurEffect (zero GPU/SW blur shader pass)
            var glowBrush = new RadialGradientBrush
            {
                Center = new Point(0.5, 0.5),
                GradientOrigin = new Point(0.5, 0.5),
                RadiusX = 0.5,
                RadiusY = 0.5,
                GradientStops = new GradientStopCollection
                {
                    new(Color.FromArgb(140, color.R, color.G, color.B), 0.0),
                    new(Color.FromArgb(64, color.R, color.G, color.B), 0.55),
                    new(Color.FromArgb(0, color.R, color.G, color.B), 1.0)
                }
            };
            glowBrush.Freeze();

            Color lifted = LiftForDarkSurface(color);

            if (_isClosed || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
                return;

            Dispatcher.BeginInvoke(() =>
            {
                if (_isClosed || gen != _ambientColorGeneration)
                    return;

                _albumAccentColor = color;
                _ambientWash.Background = grad;
                _coverGlow.Background = glowBrush;
                _coverGlow.Opacity = 0.55;
                UpdateEqBarTint(lifted);
                AnimateOpacity(_ambientWash, _activeView == IslandView.Media ? 1.0 : 0.0, 220);
            });
        });
    }

    private void UpdateEqBarTint(Color? liftedColor)
    {
        if (liftedColor is Color c)
        {
            var brush = new SolidColorBrush(c);
            brush.Freeze();
            foreach (var b in _eqBars) b.Background = brush;
            foreach (var b in _expandedEqBars) b.Background = brush;
        }
        else
        {
            foreach (var b in _eqBars) b.SetResourceReference(Border.BackgroundProperty, "NotchAccentBrush");
            foreach (var b in _expandedEqBars) b.SetResourceReference(Border.BackgroundProperty, "NotchAccentBrush");
        }
    }

    /// <summary>
    /// Picks a vibrant dominant hue weighted by saturation and mid-luminance so ambient glows
    /// look rich and intentional instead of muddy brown/gray averages.
    /// </summary>
    private static Color SampleVibrantColor(BitmapSource source)
    {
        var converted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        int w = converted.PixelWidth;
        int h = converted.PixelHeight;
        int stride = w * 4;
        byte[] pixels = new byte[stride * h];
        converted.CopyPixels(pixels, stride, 0);

        double rSum = 0, gSum = 0, bSum = 0, weightSum = 0;
        int stepY = Math.Max(1, h / 14);
        int stepX = Math.Max(1, w / 14);
        for (int y = 0; y < h; y += stepY)
        {
            for (int x = 0; x < w; x += stepX)
            {
                int idx = (y * stride) + (x * 4);
                byte b = pixels[idx];
                byte g = pixels[idx + 1];
                byte r = pixels[idx + 2];

                int max = Math.Max(r, Math.Max(g, b));
                int min = Math.Min(r, Math.Min(g, b));
                double lum = (max + min) / 510.0;
                double sat = max == 0 ? 0.0 : (max - min) / (double)max;

                if (lum < 0.14 || lum > 0.92) continue; // skip near-black borders and clipped whites
                double wgt = 0.15 + (sat * sat * 3.2);
                rSum += r * wgt;
                gSum += g * wgt;
                bSum += b * wgt;
                weightSum += wgt;
            }
        }

        if (weightSum <= 0.01) return Color.FromRgb(91, 164, 255);
        return Color.FromRgb(
            (byte)Math.Clamp(rSum / weightSum, 0, 255),
            (byte)Math.Clamp(gSum / weightSum, 0, 255),
            (byte)Math.Clamp(bSum / weightSum, 0, 255));
    }

    private static Color LiftForDarkSurface(Color c)
    {
        // Gently mix toward crisp white so EQ bars always read sharply on obsidian #07080B
        double l = (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0;
        double lift = l < 0.45 ? 0.36 : 0.16;
        return Color.FromRgb(
            (byte)Math.Clamp(c.R + (255 - c.R) * lift, 0, 255),
            (byte)Math.Clamp(c.G + (255 - c.G) * lift, 0, 255),
            (byte)Math.Clamp(c.B + (255 - c.B) * lift, 0, 255));
    }

    private void RefreshSessionSwitcher()
    {
        if (_isClosed) return;
        int gen = Interlocked.Increment(ref _sessionSwitcherGen);
        _ = Task.Run(async () =>
        {
            IReadOnlyList<MediaSessionSummary> sessions;
            try
            {
                sessions = await _media.GetSessionsAsync().ConfigureAwait(false);
            }
            catch
            {
                return;
            }

            if (_isClosed || gen != Volatile.Read(ref _sessionSwitcherGen))
                return;

            _ = Dispatcher.BeginInvoke(() =>
            {
                if (_isClosed || gen != Volatile.Read(ref _sessionSwitcherGen))
                    return;

                _sessionSwitcherRow.Children.Clear();
                if (sessions.Count <= 1)
                {
                    _sessionSwitcherRow.Visibility = Visibility.Collapsed;
                    return;
                }

                _sessionSwitcherRow.Visibility = Visibility.Visible;
                int limit = Math.Min(3, sessions.Count);
                for (int i = 0; i < limit; i++)
                {
                    var s = sessions[i];
                    string sid = s.Id;
                    var chipLbl = new TextBlock
                    {
                        Text = s.AppName,
                        FontSize = 10,
                        FontWeight = s.IsActive ? FontWeights.SemiBold : FontWeights.Normal
                    };
                    chipLbl.SetResourceReference(TextBlock.ForegroundProperty, s.IsActive ? "NotchTextPrimary" : "NotchTextSecondary");

                    var chip = new Border
                    {
                        CornerRadius = new CornerRadius(6),
                        Padding = new Thickness(6, 2, 6, 2),
                        Margin = new Thickness(0, 0, 4, 0),
                        BorderThickness = new Thickness(0.5),
                        BorderBrush = SubtleTileBorderBrush,
                        Cursor = Cursors.Hand,
                        Child = chipLbl
                    };
                    chip.SetResourceReference(Border.BackgroundProperty, s.IsActive ? "NotchAccentSoftFill" : "NotchSubtleFill");
                    chip.MouseLeftButtonUp += (_, e) =>
                    {
                        e.Handled = true;
                        _ = _media.SelectSessionAsync(sid);
                    };
                    _sessionSwitcherRow.Children.Add(chip);
                }
            });
        });
    }

    private void UpdatePrivacyUi()
    {
        bool muted = _privacySnap.IsMicMuted;
        _micToolLabel.Text = muted ? "Mic Muted" : _privacySnap.IsMicInUse ? "Mic Active" : "Mic Live";
        _micToolSub.Text = muted ? "Tap to unmute" : _privacySnap.IsMicInUse ? (_privacySnap.MicAppName ?? "In use") : "Toggle";
        _micToolIconHost.Child = CoveIcons.Create(
            muted ? CoveIcons.MicOff : CoveIcons.Mic,
            16,
            muted ? "StateDangerBrush" : _privacySnap.IsMicInUse ? "PrivacyMicBrush" : "NotchTextPrimary");
        if (muted)
        {
            _micToolTile.Background = DangerTileFillBrush;
            _micToolTile.BorderBrush = DangerTileBorderBrush;
        }
        else
        {
            _micToolTile.SetResourceReference(Border.BackgroundProperty, "NotchSubtleFill");
            _micToolTile.BorderBrush = SubtleTileBorderBrush;
        }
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

        int wholeSec = (int)pos.TotalSeconds;
        if (wholeSec != _lastElapsedSecond)
        {
            _lastElapsedSecond = wholeSec;
            _elapsedText.Text = FormatTime(pos);
        }

        bool showLyrics = HasActiveLyricsToShow();
        bool wasVisible = _lyricsContainer.Visibility == Visibility.Visible;
        if (wasVisible != showLyrics)
            _lyricsContainer.Visibility = showLyrics ? Visibility.Visible : Visibility.Collapsed;

        if (showLyrics)
        {
            int idx = _lyricsDoc.FindActiveLineIndex(pos);
            if (idx != _lastLyricIdx || !ReferenceEquals(_lyricsDoc, _lastLyricDocRef))
            {
                _lastLyricIdx = idx;
                _lastLyricDocRef = _lyricsDoc;
                _lyricPrev.Text = idx > 0 ? _lyricsDoc.SyncedLines[idx - 1].Text : string.Empty;
                _lyricCurrent.Text = idx >= 0 ? _lyricsDoc.SyncedLines[idx].Text : _lyricsDoc.SyncedLines[0].Text;
                _lyricNext.Text = idx + 1 < _lyricsDoc.SyncedLines.Count ? _lyricsDoc.SyncedLines[idx + 1].Text : string.Empty;
            }
        }

        if (wasVisible != showLyrics && _isExpanded && _activeView == IslandView.Media)
            AnimateCapsuleGeometry(SpringConfig.OsdMorph);
    }

    private void UpdateTickTimerState()
    {
        bool shouldTick = IsVisible &&
                          _isExpanded &&
                          _activeView == IslandView.Media &&
                          _mediaSnap.HasSession &&
                          _mediaSnap.IsPlaying &&
                          !_isFullscreenHidden &&
                          !_isClosed;
        if (shouldTick && !_tickTimer.IsEnabled) _tickTimer.Start();
        else if (!shouldTick && _tickTimer.IsEnabled) _tickTimer.Stop();
    }

    private void UpdateEqTimerState()
    {
        bool reducedMotion = _settingsStore.Current.Theme.RespectReduceMotion && !SystemParameters.ClientAreaAnimation;
        bool shouldTick = IsVisible &&
                          !_isFullscreenHidden &&
                          !reducedMotion &&
                          _mediaSnap.HasSession &&
                          _mediaSnap.IsPlaying &&
                          !_isClosed;
        if (shouldTick && !_eqTimer.IsEnabled) _eqTimer.Start();
        else if (!shouldTick && _eqTimer.IsEnabled) _eqTimer.Stop();
    }

    private void AnimateEqualizerBars()
    {
        if (!_mediaSnap.IsPlaying || !IsVisible)
        {
            _eqTimer.Stop();
            return;
        }

        for (int i = 0; i < _eqBars.Length; i++)
        {
            _eqPhase[i] += _eqSpeed[i];
            double wave = 0.5 + 0.5 * Math.Sin(_eqPhase[i]) * Math.Cos(_eqPhase[i] * 0.43 + i);
            double target = 2.5 + (wave * 9.5 * _eqEnvelope[i]);
            _eqCurrentH[i] += (target - _eqCurrentH[i]) * 0.40;
            _eqScales[i].ScaleY = Math.Clamp(_eqCurrentH[i] / 12.0, 2.5 / 12.0, 1.0);
        }

        if (_isExpanded && _activeView == IslandView.Media)
        {
            for (int i = 0; i < _expandedEqBars.Length; i++)
            {
                double h = 3.5 + ((_eqCurrentH[i] / 12.0) * 12.5);
                _expandedEqScales[i].ScaleY = Math.Clamp(h / 16.0, 3.0 / 16.0, 1.0);
            }
        }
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
                if (img is not null && img.PixelWidth > 0 && img.PixelHeight > 0)
                {
                    int width = img.PixelWidth;
                    int height = img.PixelHeight;
                    PixelFormat format = img.Format == PixelFormats.Bgr32 ? PixelFormats.Bgr32 : PixelFormats.Bgra32;
                    BitmapSource source = img.Format == format
                        ? img
                        : new FormatConvertedBitmap(img, format, null, 0);
                    int stride = checked(width * 4);
                    byte[] pixels = new byte[checked(stride * height)];
                    source.CopyPixels(pixels, stride, 0);

                    _ = Task.Run(() =>
                    {
                        try
                        {
                            string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "CoveShelf");
                            Directory.CreateDirectory(dir);
                            string path = System.IO.Path.Combine(dir, $"Clipboard-{DateTime.Now:HHmmss}-{Environment.TickCount64 & 0xFFFF:x4}.png");

                            var bmp = BitmapSource.Create(width, height, 96, 96, format, null, pixels, stride);
                            bmp.Freeze();

                            var enc = new PngBitmapEncoder();
                            enc.Frames.Add(BitmapFrame.Create(bmp));
                            using (var fs = File.Create(path))
                                enc.Save(fs);

                            if (_isClosed) return;
                            _ = Dispatcher.BeginInvoke(() =>
                            {
                                if (_isClosed) return;
                                if (!_shelfFiles.Contains(path, StringComparer.OrdinalIgnoreCase))
                                    _shelfFiles.Add(path);
                                RefreshShelf();
                            });
                        }
                        catch { }
                    });
                    return;
                }
            }

            _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE77F", "No file or image in clipboard", DurationMs: 1100));
        }
        catch { }
    }

    private void ZipShelfItems()
    {
        if (_shelfFiles.Count == 0 || Interlocked.CompareExchange(ref _zippingInFlight, 1, 0) != 0)
            return;

        string[] snapshot = _shelfFiles.ToArray();
        _ = Task.Run(() =>
        {
            try
            {
                string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "CoveShelf");
                Directory.CreateDirectory(dir);
                string zipPath = System.IO.Path.Combine(dir, $"Cove-Bundle-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
                using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
                {
                    foreach (string item in snapshot)
                    {
                        if (File.Exists(item))
                            zip.CreateEntryFromFile(item, System.IO.Path.GetFileName(item), CompressionLevel.Fastest);
                    }
                }

                if (_isClosed) return;
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (_isClosed) return;
                    _shelfFiles.Clear();
                    _shelfMetaCache.Clear();
                    _shelfFiles.Add(zipPath);
                    RefreshShelf();
                    _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE8B7", "Bundled to ZIP", DurationMs: 1100));
                });
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _zippingInFlight, 0);
            }
        });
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

    private void AnimateOpacity(UIElement element, double target, int durationMs)
    {
        if (durationMs <= 0 || (_settingsStore.Current.Theme.RespectReduceMotion && !SystemParameters.ClientAreaAnimation))
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = target;
            return;
        }

        double from = element.Opacity;
        element.Opacity = target;
        var anim = new DoubleAnimation(from, target, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        element.BeginAnimation(UIElement.OpacityProperty, anim);
    }

    private static Border BuildPrivacyDot(string brushKey, string tooltip)
    {
        var core = new Ellipse
        {
            Width = 5.5,
            Height = 5.5,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        core.SetResourceReference(Shape.FillProperty, brushKey);

        var halo = new Border
        {
            Width = 10,
            Height = 10,
            CornerRadius = new CornerRadius(5),
            Margin = new Thickness(5, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Background = PrivacyHaloFill,
            ToolTip = tooltip,
            Visibility = Visibility.Collapsed,
            Child = core
        };
        return halo;
    }

    private static bool IsImageFile(string path)
    {
        string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        return ext is ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp" or ".gif";
    }

    private static string FormatFileSize(string path)
    {
        try
        {
            if (Directory.Exists(path)) return "Folder";
            if (!File.Exists(path)) return string.Empty;
            long len = new FileInfo(path).Length;
            if (len < 1024) return $"{len} B";
            if (len < 1024 * 1024) return $"{len / 1024.0:0.#} KB";
            return $"{len / (1024.0 * 1024.0):0.#} MB";
        }
        catch { return string.Empty; }
    }

    private static string ResolveOsdIconPath(OsdNotification osd) => osd.Kind switch
    {
        OsdKind.Volume => osd.Title.Contains("Mute", StringComparison.OrdinalIgnoreCase) ? CoveIcons.SpeakerMute : CoveIcons.SpeakerHigh,
        OsdKind.Brightness => CoveIcons.Sun,
        OsdKind.Caffeine => CoveIcons.Coffee,
        OsdKind.Workspace or OsdKind.AutoTile => CoveIcons.SnapLeft,
        _ => osd.Title.Contains("Mic", StringComparison.OrdinalIgnoreCase)
            ? (osd.Title.Contains("Muted", StringComparison.OrdinalIgnoreCase) ? CoveIcons.MicOff : CoveIcons.Mic)
            : CoveIcons.Sparkles
    };

    private static Border MakeMediaButton(string iconPath, string tooltip, Action onClick, bool primary, out Border iconHost)
    {
        bool isPlay = string.Equals(iconPath, CoveIcons.PlayFilled, StringComparison.Ordinal);
        iconHost = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = CoveIcons.Create(iconPath, primary ? 14 : 11.5, "NotchTextPrimary", filled: true, opticalOffsetX: isPlay ? 1.5 : 0)
        };

        var btn = new Border
        {
            Width = primary ? 36 : 30,
            Height = primary ? 36 : 30,
            CornerRadius = new CornerRadius(primary ? 18 : 15),
            Margin = new Thickness(6, 0, 6, 0),
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            BorderThickness = primary ? new Thickness(1) : new Thickness(0),
            BorderBrush = primary ? SubtleHoverBorderBrush : Brushes.Transparent,
            Child = iconHost
        };
        if (primary)
            btn.SetResourceReference(Border.BackgroundProperty, "NotchHoverFill");
        else
            btn.Background = Brushes.Transparent;

        btn.MouseEnter += (_, _) => btn.SetResourceReference(Border.BackgroundProperty, primary ? "NotchAccentSoftFill" : "NotchSubtleFill");
        btn.MouseLeave += (_, _) =>
        {
            if (primary) btn.SetResourceReference(Border.BackgroundProperty, "NotchHoverFill");
            else btn.Background = Brushes.Transparent;
        };
        btn.MouseLeftButtonUp += (_, e) => { e.Handled = true; onClick(); };
        return btn;
    }

    private static Border MakeTransportIconBtn(string iconPath, string tooltip, Action onClick, double boxSize, double iconSize, string brushKey)
    {
        var b = new Border
        {
            Width = boxSize,
            Height = boxSize,
            CornerRadius = new CornerRadius(boxSize / 2.0),
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            Background = Brushes.Transparent,
            Child = CoveIcons.Create(iconPath, iconSize, brushKey)
        };
        b.MouseEnter += (_, _) => b.SetResourceReference(Border.BackgroundProperty, "NotchSubtleFill");
        b.MouseLeave += (_, _) => b.Background = Brushes.Transparent;
        b.MouseLeftButtonUp += (_, e) => { e.Handled = true; onClick(); };
        return b;
    }

    private static Border MakeIslandActionPill(string text, bool accent, Action onClick, out TextBlock label)
    {
        label = new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = accent ? FontWeights.SemiBold : FontWeights.Medium,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        label.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        label.SetResourceReference(TextBlock.ForegroundProperty, accent ? "NotchAccentForegroundBrush" : "NotchTextPrimary");

        var pill = new Border
        {
            Height = 28,
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(11, 0, 11, 0),
            BorderThickness = new Thickness(accent ? 0 : 1),
            BorderBrush = accent ? Brushes.Transparent : SubtleTileBorderBrush,
            Cursor = Cursors.Hand,
            Child = label
        };
        pill.SetResourceReference(Border.BackgroundProperty, accent ? "NotchAccentBrush" : "NotchSubtleFill");

        var capturedAccent = accent;
        pill.MouseEnter += (_, _) =>
        {
            if (capturedAccent)
                pill.Opacity = 0.88;
            else
            {
                pill.SetResourceReference(Border.BackgroundProperty, "NotchHoverFill");
                pill.BorderBrush = SubtleHoverBorderBrush;
            }
        };
        pill.MouseLeave += (_, _) =>
        {
            if (capturedAccent)
                pill.Opacity = 1.0;
            else
            {
                pill.SetResourceReference(Border.BackgroundProperty, "NotchSubtleFill");
                pill.BorderBrush = SubtleTileBorderBrush;
            }
        };
        pill.MouseLeftButtonUp += (_, e) => { e.Handled = true; onClick(); };
        return pill;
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
        tb.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        tb.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextSecondary");
        Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);
        return tb;
    }

    private static string FormatTime(TimeSpan ts) =>
        ts.TotalHours >= 1 ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}" : $"{ts.Minutes}:{ts.Seconds:D2}";

    private static SolidColorBrush FreezeBrush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }

    private static LinearGradientBrush FreezeLinearGradient(Color top, Color bottom)
    {
        var g = new LinearGradientBrush(top, bottom, new Point(0, 0), new Point(0, 1));
        g.Freeze();
        return g;
    }

    private static LinearGradientBrush FreezeLinearGradient(Color top, Color mid, Color bottom)
    {
        var g = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops =
            [
                new GradientStop(top, 0.0),
                new GradientStop(mid, 0.48),
                new GradientStop(bottom, 1.0)
            ]
        };
        g.Freeze();
        return g;
    }

    private static LinearGradientBrush FreezeHorizontalCatch(Color peak)
    {
        var edge = Color.FromArgb(0, peak.R, peak.G, peak.B);
        var g = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 0),
            GradientStops =
            [
                new GradientStop(edge, 0.0),
                new GradientStop(peak, 0.5),
                new GradientStop(edge, 1.0)
            ]
        };
        g.Freeze();
        return g;
    }

    private Grid BuildOtpCompactStrip(out TextBlock sourceText, out TextBlock codeText)
    {
        var grid = new Grid
        {
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var keyIcon = CoveIcons.Create(CoveIcons.Key, 12.5, "NotchAccentBrush", strokeThickness: 1.75);
        if (keyIcon is FrameworkElement kfe)
        {
            kfe.Margin = new Thickness(0, 0, 7, 0);
            kfe.VerticalAlignment = VerticalAlignment.Center;
        }
        grid.Children.Add(keyIcon);

        var center = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        sourceText = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeights.Medium,
            MaxWidth = 96,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0)
        };
        sourceText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        sourceText.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextSecondary");

        codeText = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        codeText.SetResourceReference(TextBlock.FontFamilyProperty, "FontMono");
        codeText.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextPrimary");
        Typography.SetNumeralAlignment(codeText, FontNumeralAlignment.Tabular);

        center.Children.Add(sourceText);
        center.Children.Add(codeText);
        Grid.SetColumn(center, 1);
        grid.Children.Add(center);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };

        var copyLbl = new TextBlock
        {
            Text = "Copy",
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        copyLbl.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        copyLbl.SetResourceReference(TextBlock.ForegroundProperty, "NotchAccentForegroundBrush");

        var copyBtn = new Border
        {
            Height = 20,
            Padding = new Thickness(8, 0, 8, 0),
            CornerRadius = new CornerRadius(10),
            Cursor = Cursors.Hand,
            ToolTip = "Copy verification code",
            Child = copyLbl
        };
        copyBtn.SetResourceReference(Border.BackgroundProperty, "NotchAccentBrush");
        copyBtn.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            CopyActiveOtp();
        };

        var dismissBtn = new Border
        {
            Width = 18,
            Height = 18,
            Margin = new Thickness(5, 0, 0, 0),
            CornerRadius = new CornerRadius(9),
            Cursor = Cursors.Hand,
            ToolTip = "Dismiss",
            Child = CoveIcons.Create(CoveIcons.Close, 9.5, "NotchTextSecondary", strokeThickness: 1.8)
        };
        dismissBtn.SetResourceReference(Border.BackgroundProperty, "NotchSubtleFill");
        dismissBtn.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            _otpService.DismissActive();
            SetActiveOtp(null);
        };

        actions.Children.Add(copyBtn);
        actions.Children.Add(dismissBtn);
        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);

        grid.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            CopyActiveOtp();
        };

        return grid;
    }

    private void CopyActiveOtp()
    {
        if (_activeOtp is not { } otp) return;
        _clipboard.CopyText(otp.Code);
        _otpService.DismissActive();
        SetActiveOtp(null);
        _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE8C8", $"Copied {otp.DisplayCode}", DurationMs: 1300));
    }

    private Grid BuildScreenshotCompactStrip(out Image thumbImg, out TextBlock metaText)
    {
        var grid = new Grid
        {
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        thumbImg = new Image
        {
            Width = 44,
            Height = 32,
            Stretch = Stretch.UniformToFill
        };
        RenderOptions.SetBitmapScalingMode(thumbImg, BitmapScalingMode.HighQuality);

        var thumbFrame = new Border
        {
            Width = 44,
            Height = 32,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            BorderBrush = ArtRimBrush,
            Cursor = Cursors.Hand,
            ToolTip = "Drag into any app or folder · Click to mark up",
            Child = thumbImg
        };
        thumbFrame.SetResourceReference(Border.BackgroundProperty, "NotchSubtleFill");
        CoveUiChrome.AttachRoundedClip(thumbFrame, 6);

        thumbFrame.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            _screenshotMouseDown = true;
            _screenshotDragStart = e.GetPosition(thumbFrame);
        };
        thumbFrame.MouseMove += (_, e) =>
        {
            if (!_screenshotMouseDown || e.LeftButton != MouseButtonState.Pressed) return;
            Point cur = e.GetPosition(thumbFrame);
            if (Math.Abs(cur.X - _screenshotDragStart.X) < 5 && Math.Abs(cur.Y - _screenshotDragStart.Y) < 5)
                return;

            _screenshotMouseDown = false;
            StartScreenshotDragOut(thumbFrame);
        };
        thumbFrame.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            bool wasClick = _screenshotMouseDown;
            _screenshotMouseDown = false;
            if (wasClick)
                OpenActiveScreenshotMarkup();
        };
        grid.Children.Add(thumbFrame);

        var textStack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(9, 0, 6, 0)
        };
        var titleLbl = new TextBlock
        {
            Text = "Screenshot",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold
        };
        titleLbl.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        titleLbl.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextPrimary");

        metaText = new TextBlock
        {
            Text = "Drag out or Draw",
            FontSize = 10,
            FontWeight = FontWeights.Medium
        };
        metaText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        metaText.SetResourceReference(TextBlock.ForegroundProperty, "NotchTextSecondary");
        Typography.SetNumeralAlignment(metaText, FontNumeralAlignment.Tabular);

        textStack.Children.Add(titleLbl);
        textStack.Children.Add(metaText);
        Grid.SetColumn(textStack, 1);
        grid.Children.Add(textStack);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        var drawInner = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var penIcon = CoveIcons.Create(CoveIcons.Pen, 11, "NotchAccentForegroundBrush", strokeThickness: 1.75);
        if (penIcon is FrameworkElement pfe) pfe.Margin = new Thickness(0, 0, 4, 0);
        var drawLbl = new TextBlock
        {
            Text = "Draw",
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        drawLbl.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        drawLbl.SetResourceReference(TextBlock.ForegroundProperty, "NotchAccentForegroundBrush");
        drawInner.Children.Add(penIcon);
        drawInner.Children.Add(drawLbl);

        var drawBtn = new Border
        {
            Height = 22,
            Padding = new Thickness(8, 0, 9, 0),
            CornerRadius = new CornerRadius(11),
            Cursor = Cursors.Hand,
            ToolTip = "Annotate screenshot",
            Child = drawInner
        };
        drawBtn.SetResourceReference(Border.BackgroundProperty, "NotchAccentBrush");
        drawBtn.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            OpenActiveScreenshotMarkup();
        };

        var dismissBtn = new Border
        {
            Width = 20,
            Height = 20,
            Margin = new Thickness(5, 0, 0, 0),
            CornerRadius = new CornerRadius(10),
            Cursor = Cursors.Hand,
            ToolTip = "Dismiss (kept in Clipboard History)",
            Child = CoveIcons.Create(CoveIcons.Close, 9.5, "NotchTextSecondary", strokeThickness: 1.8)
        };
        dismissBtn.SetResourceReference(Border.BackgroundProperty, "NotchSubtleFill");
        dismissBtn.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            SetActiveScreenshot(null);
        };

        actions.Children.Add(drawBtn);
        actions.Children.Add(dismissBtn);
        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);

        return grid;
    }

    private void StartScreenshotDragOut(DependencyObject source)
    {
        if (_activeScreenshot is null) return;
        string path = !string.IsNullOrEmpty(_activeScreenshotDragPath) && File.Exists(_activeScreenshotDragPath)
            ? _activeScreenshotDragPath
            : _activeScreenshot.ImagePath;
        if (!File.Exists(path)) return;

        _isDraggingOut = true;
        try
        {
            var data = new DataObject(DataFormats.FileDrop, new[] { path });
            DragDrop.DoDragDrop(source, data, DragDropEffects.Copy);
        }
        catch { }
        finally
        {
            _isDraggingOut = false;
        }
    }

    private void OpenActiveScreenshotMarkup()
    {
        if (_activeScreenshot is not { } item || !File.Exists(item.ImagePath))
            return;

        if (_markupWindow is { IsVisible: true })
            _markupWindow.Close();

        var win = new ScreenshotMarkupWindow(item.ImagePath, _clipboard, _osd, exportedPath =>
        {
            if (!File.Exists(exportedPath)) return;
            _activeScreenshotDragPath = exportedPath;
            _screenshotThumb.Source = LoadThumbBitmap(exportedPath, 96);
        });
        win.Closed += (_, _) => { if (ReferenceEquals(_markupWindow, win)) _markupWindow = null; };
        _markupWindow = win;
        SetActiveScreenshot(null);
        win.Show();
        win.Activate();
    }

    private static string? PrepareFriendlyScreenshotDragFile(ScreenshotLandingItem item)
    {
        try
        {
            if (!File.Exists(item.ImagePath)) return null;
            string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Cove", "Screenshots");
            Directory.CreateDirectory(dir);
            string dest = System.IO.Path.Combine(dir, ScreenshotDetector.BuildFriendlyFileName(item.CapturedAtUtc.ToLocalTime()));
            File.Copy(item.ImagePath, dest, overwrite: true);
            return dest;
        }
        catch
        {
            return item.ImagePath;
        }
    }

    private static BitmapSource? LoadThumbBitmap(string path, int decodeWidth)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = decodeWidth;
            bmp.StreamSource = fs;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        _hoverOpenTimer.Stop();
        _hoverCloseTimer.Stop();
        _tickTimer.Stop();
        _eqTimer.Stop();
        try { _markupWindow?.Close(); } catch { }
        _markupWindow = null;
        _shelfMetaCache.Clear();
        _springHost.Dispose();
        base.OnClosed(e);
    }
}
