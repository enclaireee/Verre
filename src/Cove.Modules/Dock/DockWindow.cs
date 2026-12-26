using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.Core.Dock;
using Cove.Core.Physics;
using Cove.DesignSystem.Controls;

namespace Cove.Modules.Dock;

/// <summary>
/// Buttery-smooth 120Hz macOS-grade GPU-composited Bottom Dock for Cove.
/// Features:
/// - C1 raised-cosine magnification wave with continuous outward neighbor displacement (zero overlap)
/// - Live symmetric liquid glass capsule expansion/contraction with zero-shader multi-layer elevation
/// - Unified single-frame VSync render loop (0% CPU when settled, zero WPF Measure/Arrange thrashing)
/// - Persistent animated tile diffing (smooth enter/exit/reflow when apps open or close)
/// - Continuous hit-test overlay (zero dead zones on separators, margins, or magnified icon tops)
/// - Direct drag-to-reorder for pinned apps + authentic parabolic macOS launch bounce
/// - Cove Acrylic glass context menu &amp; multi-window picker + scroll-wheel window cycling
/// - Geometry-aware Smart Dodge with adaptive 28ms edge response and generous keep-alive hysteresis
/// </summary>
public sealed class DockWindow : Window, IShellModule
{
    private const double SideRoom = 44.0;          // Room for elevation shadow & tooltip overhang
    private const double TopOverlayRoom = 104.0;   // Headroom for 1.45x magnification + bounce + tooltip
    private const double SeparatorWidth = 15.0;    // Clean hairline section divider width
    private const double DragThresholdPx = 7.0;    // Horizontal movement before drag-to-reorder begins

    private static readonly Brush HitTestInvisibleBrush = CreateFrozenBrush(Color.FromArgb(1, 0, 0, 0));
    private static readonly Brush ShadowAmbientDark = CreateFrozenBrush(Color.FromArgb(28, 0, 0, 0));
    private static readonly Brush ShadowContactDark = CreateFrozenBrush(Color.FromArgb(50, 0, 0, 0));
    private static readonly Brush ShadowAmbientLight = CreateFrozenBrush(Color.FromArgb(16, 0, 0, 0));
    private static readonly Brush ShadowContactLight = CreateFrozenBrush(Color.FromArgb(30, 0, 0, 0));
    private static readonly Brush IconContactShadowBrush = CreateFrozenBrush(Color.FromArgb(62, 0, 0, 0));
    private static readonly Brush TooltipOuterShadowBrush = CreateFrozenBrush(Color.FromArgb(48, 0, 0, 0));

    private static readonly SpringConfig CursorFollowSpring = new(Stiffness: 920, Damping: 54, Precision: 0.15);
    private static readonly SpringConfig HoverEngageSpring = new(Stiffness: 360, Damping: 32, Precision: 0.001);
    private static readonly SpringConfig HoverReleaseSpring = new(Stiffness: 280, Damping: 30, Precision: 0.001);
    private static readonly SpringConfig PresenceSpringConfig = new(Stiffness: 360, Damping: 30, Precision: 0.002);
    private static readonly SpringConfig PressDownSpring = new(Stiffness: 760, Damping: 40, Precision: 0.001);
    private static readonly SpringConfig PressUpSpring = new(Stiffness: 420, Damping: 26, Precision: 0.001);

    private readonly ISettingsStore _settingsStore;
    private readonly IRunningAppsService _runningApps;
    private readonly IWindowEffectsService _effects;
    private readonly IMediaService _media;
    private readonly IBitmapIconCache _iconCache;
    private readonly IShellLogger _logger;

    // Unified VSync loop state (zero CPU when settled)
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private TimeSpan _lastRenderTime = TimeSpan.Zero;
    private double _lastWallSeconds;
    private bool _isRenderAttached;

    // Dock-level physics springs
    private readonly DampedSpring _visibilitySpring = new(1.0, SpringConfig.DockSlide);
    private readonly DampedSpring _hoverStrengthSpring = new(0.0, HoverEngageSpring);
    private readonly DampedSpring _cursorXSpring = new(0.0, CursorFollowSpring);
    private readonly DampedSpring _capsuleWidthSpring = new(160.0, SpringConfig.DockReflow);
    private readonly DampedSpring _haloXSpring = new(0.0, SpringConfig.DockGlide);
    private readonly DampedSpring _haloWidthSpring = new(44.0, SpringConfig.DockGlide);
    private readonly DampedSpring _haloOpacitySpring = new(0.0, SpringConfig.FlyoutOpen);
    private readonly DampedSpring _tooltipXSpring = new(0.0, SpringConfig.DockGlide);
    private readonly DampedSpring _tooltipYSpring = new(0.0, SpringConfig.DockGlide);
    private readonly DampedSpring _tooltipOpacitySpring = new(0.0, SpringConfig.FlyoutOpen);

    // Scene graph layers
    private readonly Grid _rootHost;
    private readonly Grid _dockAssembly;
    private readonly TranslateTransform _assemblySlide = new(0, 0);

    // Capsule visual layers (sibling behind icons -> zero icon reflow & zero software DropShadowEffect!)
    private readonly Grid _capsuleChrome;
    private readonly Border _shadowAmbient;
    private readonly Border _shadowContact;
    private readonly Border _capsuleFill;
    private readonly Border _glassGrain;
    private readonly Border _topCatchLine;
    private readonly Border _rimBorder;

    // Liquid gliding hover halo layer (pure GPU ScaleTransform + TranslateTransform)
    private readonly Canvas _haloCanvas;
    private readonly Border _hoverHalo;
    private readonly ScaleTransform _haloScale = new(1, 1);
    private readonly TranslateTransform _haloTranslate = new(0, 0);
    private double _hoverHaloBaseWidth = 48.0;

    // GPU-positioned items canvas (icons + separators)
    private readonly Canvas _itemsCanvas;

    // Continuous unified hit-test overlay (zero dead zones!)
    private readonly Border _interactionOverlay;
    private readonly TranslateTransform _overlayTranslate = new(0, 0);

    // Zero-shader gliding Cove Indirect Glass tooltip pill + downward caret
    private readonly Grid _tooltipRoot;
    private readonly Border _tooltipShadow;
    private readonly Border _tooltipBody;
    private readonly Polygon _tooltipCaret;
    private readonly TextBlock _tooltipName;
    private readonly Border _tooltipBadge;
    private readonly TextBlock _tooltipBadgeText;
    private readonly TranslateTransform _tooltipTranslate = new(0, 0);
    private readonly ScaleTransform _tooltipScale = new(0.94, 0.94);

    // Live dock slots (persistent across updates for smooth diffing & animations)
    private readonly List<DockTileVisual> _tiles = new();
    private readonly List<DockSeparatorVisual> _separators = new();
    private readonly List<DockSlotEntry> _orderedSlots = new();
    private DockSlotInput[] _slotInputsBuffer = new DockSlotInput[32];
    private DockSlotLayout[] _slotOutputsBuffer = new DockSlotLayout[32];
    private readonly List<DockTileVisual> _dragPinnedScratch = new(16);
    private readonly List<double> _dragCentersScratch = new(16);

    private readonly DispatcherTimer _dodgeTimer;
    private readonly DispatcherTimer _previewOpenTimer;
    private readonly DispatcherTimer _previewCloseTimer;
    private DockContextMenuWindow? _activeContextMenu;
    private DockWindowPreviewPopup? _previewPopup;
    private DockTileVisual? _pendingPreviewTile;
    private bool _isPointerOverPreview;
    private DisplayMonitorInfo? _cachedPrimaryMonitor;

    private Action? _openSpotlightAction;
    private bool _isFullscreenHidden;
    private bool _isDodgedHidden;
    private bool _isPointerOverDock;
    private bool _isTooltipShown;
    private bool _hasCursorSample;
    private bool _respectReduceMotion = true;
    private volatile bool _disposed;

    private double _rawCursorXFromCenter = double.NaN;
    private long _lastPointerActiveTickMs;
    private long _lastRevealTriggerTickMs;
    private long _iconLoadGeneration;

    private int _hoveredSlotIndex = -1;
    private int _currentIconSize = 38;
    private int _currentItemSpacing = 8;
    private int _currentBottomMargin = 8;
    private double _horizontalPadding = 12;
    private double _topPadding = 8;
    private double _bottomPadding = 7;
    private double _capsuleHeight = 64;
    private double _restingCapsuleWidth = 180;
    private double _hostCenterX = 200;
    private double _hiddenSlideDistance = 90;
    private double _lastCapsuleWidth = -1;
    private double _lastOverlayWidth = -1;
    private double _lastOverlayHeight = -1;
    private string _lastVisualStyleSig = string.Empty;

    // Press & drag-to-reorder state
    private DockTileVisual? _pressedTile;
    private DockTileVisual? _draggedTile;
    private Point _pressDownOverlayPt;
    private double _dragCurrentXFromCenter;
    private bool _dragMovedOrder;

    public string Id => "bottom-dock";
    public string DisplayName => "Fluid Floating Dock";

    private bool IsReducedMotionActive =>
        _respectReduceMotion && !SystemParameters.ClientAreaAnimation;

    public DockWindow(
        ISettingsStore settingsStore,
        IRunningAppsService runningApps,
        IWindowEffectsService effects,
        IMediaService media,
        IBitmapIconCache iconCache,
        IShellLogger logger)
    {
        _settingsStore = settingsStore;
        _runningApps = runningApps;
        _effects = effects;
        _media = media;
        _iconCache = iconCache;
        _logger = logger;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        UseLayoutRounding = false;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Auto);

        // 1. Zero-shader concentric elevation shadows + single glass fill (zero per-frame DropShadowEffect rasterization)
        _shadowAmbient = new Border
        {
            IsHitTestVisible = false,
            Background = AdaptiveThemeManager.IsCurrentlyLight ? ShadowAmbientLight : ShadowAmbientDark
        };

        _shadowContact = new Border
        {
            IsHitTestVisible = false,
            Background = AdaptiveThemeManager.IsCurrentlyLight ? ShadowContactLight : ShadowContactDark
        };

        _capsuleFill = new Border
        {
            IsHitTestVisible = false
        };
        _capsuleFill.SetResourceReference(Border.BackgroundProperty, "GlassCapsuleFill");

        // 2. Optical grain + subtle top catch + 1px directional rim
        _glassGrain = new Border
        {
            IsHitTestVisible = false,
            Opacity = 0.55,
            Background = GlassNoiseBrush.GetForTheme(AdaptiveThemeManager.IsCurrentlyLight)
        };

        _topCatchLine = new Border
        {
            Height = 1,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(16, 0.5, 16, 0),
            IsHitTestVisible = false
        };
        _topCatchLine.SetResourceReference(Border.BackgroundProperty, "SpecularTopCatchBrush");

        _rimBorder = new Border
        {
            BorderThickness = new Thickness(1),
            SnapsToDevicePixels = true,
            IsHitTestVisible = false
        };
        _rimBorder.SetResourceReference(Border.BorderBrushProperty, "SpecularRimBrush");

        _capsuleChrome = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            IsHitTestVisible = false,
            ClipToBounds = false
        };
        _capsuleChrome.Children.Add(_shadowAmbient);
        _capsuleChrome.Children.Add(_shadowContact);
        _capsuleChrome.Children.Add(_capsuleFill);
        _capsuleChrome.Children.Add(_glassGrain);
        _capsuleChrome.Children.Add(_topCatchLine);
        _capsuleChrome.Children.Add(_rimBorder);

        // 3. Liquid gliding hover halo behind hovered icon (pure GPU ScaleTransform + TranslateTransform)
        var haloTransform = new TransformGroup();
        haloTransform.Children.Add(_haloScale);
        haloTransform.Children.Add(_haloTranslate);
        _hoverHalo = new Border
        {
            Width = _hoverHaloBaseWidth,
            Opacity = 0,
            IsHitTestVisible = false,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = haloTransform
        };
        _hoverHalo.SetResourceReference(Border.BackgroundProperty, "HoverPillFill");

        _haloCanvas = new Canvas
        {
            IsHitTestVisible = false,
            ClipToBounds = false
        };
        _haloCanvas.Children.Add(_hoverHalo);

        // 4. GPU-composited items canvas (icons & dividers positioned purely by TranslateTransform + ScaleTransform)
        _itemsCanvas = new Canvas
        {
            IsHitTestVisible = false,
            ClipToBounds = false
        };

        // 5. Continuous invisible hit-test overlay covering the full capsule + magnified headroom (ZERO dead zones!)
        _interactionOverlay = new Border
        {
            Background = HitTestInvisibleBrush,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Cursor = Cursors.Hand,
            RenderTransform = _overlayTranslate
        };
        WireInteractionHandlers();

        // 6. Zero-shader Cove Indirect Glass tooltip pill + pointer caret
        _tooltipName = new TextBlock
        {
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center
        };
        _tooltipName.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _tooltipName.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        _tooltipBadgeText = new TextBlock
        {
            FontSize = 9.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        _tooltipBadgeText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _tooltipBadgeText.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");

        _tooltipBadge = new Border
        {
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(4.5, 1, 4.5, 1),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _tooltipBadgeText,
            Visibility = Visibility.Collapsed
        };
        _tooltipBadge.SetResourceReference(Border.BackgroundProperty, "AccentSoftFill");

        var tooltipContent = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        tooltipContent.Children.Add(_tooltipName);
        tooltipContent.Children.Add(_tooltipBadge);

        _tooltipShadow = new Border
        {
            CornerRadius = new CornerRadius(9),
            Background = TooltipOuterShadowBrush,
            Margin = new Thickness(-2, 2, -2, -4),
            IsHitTestVisible = false
        };

        _tooltipBody = new Border
        {
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 5, 10, 5),
            SnapsToDevicePixels = true,
            Child = tooltipContent
        };
        _tooltipBody.SetResourceReference(Border.BackgroundProperty, "TooltipFill");
        _tooltipBody.SetResourceReference(Border.BorderBrushProperty, "SpecularRimBrush");

        // Seamless pointer caret bridging over the 1px bottom border so no seam slices across its base
        _tooltipCaret = new Polygon
        {
            Points = new PointCollection { new Point(0, 0), new Point(10, 0), new Point(5, 5) },
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, -4),
            IsHitTestVisible = false
        };
        _tooltipCaret.SetResourceReference(Shape.FillProperty, "TooltipFill");

        var tooltipTg = new TransformGroup();
        tooltipTg.Children.Add(_tooltipScale);
        tooltipTg.Children.Add(_tooltipTranslate);

        _tooltipRoot = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Opacity = 0,
            IsHitTestVisible = false,
            RenderTransform = tooltipTg,
            RenderTransformOrigin = new Point(0.5, 1.0)
        };
        _tooltipRoot.Children.Add(_tooltipShadow);
        _tooltipRoot.Children.Add(_tooltipBody);
        _tooltipRoot.Children.Add(_tooltipCaret);

        // Assemble dock hierarchy (moves vertically via GPU TranslateTransform for Smart Dodge)
        _dockAssembly = new Grid
        {
            Background = null,
            RenderTransform = _assemblySlide,
            ClipToBounds = false
        };
        _dockAssembly.Children.Add(_capsuleChrome);
        _dockAssembly.Children.Add(_haloCanvas);
        _dockAssembly.Children.Add(_itemsCanvas);
        _dockAssembly.Children.Add(_interactionOverlay);
        _dockAssembly.Children.Add(_tooltipRoot);

        _rootHost = new Grid
        {
            Background = null, // Transparent margins stay 100% click-through!
            ClipToBounds = false
        };
        _rootHost.Children.Add(_dockAssembly);

        Content = _rootHost;

        SourceInitialized += (_, _) =>
        {
            nint hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != 0)
                WindowEffectsBridge.Current?.ApplyToolWindowStyle(hwnd, noActivate: true, clickThrough: false);
        };

        _dodgeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _dodgeTimer.Tick += (_, _) => EvaluateVisibility();

        _previewOpenTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(240) };
        _previewOpenTimer.Tick += (_, _) =>
        {
            _previewOpenTimer.Stop();
            if (_disposed || !_isPointerOverDock || _activeContextMenu is not null || _draggedTile is not null)
                return;
            if (_pendingPreviewTile is { IsExiting: false } tile)
                OpenPreviewForTile(tile);
        };

        _previewCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _previewCloseTimer.Tick += (_, _) =>
        {
            _previewCloseTimer.Stop();
            if (_isPointerOverPreview || (_previewPopup?.IsHauling == true))
                return;
            DismissPreviewPopup();
        };

        _runningApps.AppsChanged += OnAppsChanged;
        _settingsStore.SettingsChanged += OnSettingsChanged;
        AdaptiveThemeManager.ThemeApplied += OnThemeApplied;
    }

    private void OnThemeApplied(object? sender, EventArgs e)
    {
        if (_disposed) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (!_disposed)
                ApplyDockVisualStyle(_settingsStore.Current.Dock);
        });
    }

    public void SetLauncherAction(Action? openSpotlight)
    {
        _openSpotlightAction = openSpotlight;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Dispatcher.Invoke(() =>
        {
            _respectReduceMotion = _settingsStore.Current.Theme.RespectReduceMotion;
            SyncDockItems(animateDiff: false);

            if (_settingsStore.Current.Dock.Enabled && HasVisibleTiles())
            {
                _visibilitySpring.SnapTo(1.0);
                ApplySlideProgress(1.0);
                Show();
                RepositionCentered();
                SyncDodgeTimerState();
            }
        });
        return Task.CompletedTask;
    }

    public void SetFullscreenHidden(bool hidden)
    {
        _isFullscreenHidden = hidden;
        Dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;

            if (!_settingsStore.Current.Dock.Enabled || !HasVisibleTiles())
            {
                _dodgeTimer.Stop();
                DismissPreviewPopup();
                DismissContextMenu();
                HideTooltipImmediate();
                Hide();
                return;
            }

            if (hidden)
            {
                _dodgeTimer.Stop();
                DismissPreviewPopup();
                DismissContextMenu();
                HideTooltipImmediate();
                Hide();
            }
            else
            {
                if (!IsVisible) Show();
                RepositionCentered();
                if (!_isDodgedHidden)
                {
                    _visibilitySpring.SnapTo(1.0);
                    ApplySlideProgress(1.0);
                }
                SyncDodgeTimerState();
                EvaluateVisibility();
            }
        });
    }

    private void WireInteractionHandlers()
    {
        _interactionOverlay.MouseEnter += (_, e) =>
        {
            _isPointerOverDock = true;
            _lastPointerActiveTickMs = Environment.TickCount64;
            UpdateCursorFromOverlay(e.GetPosition(_dockAssembly));
            UpdateDockSlide(show: true);
            SyncDodgeTimerState();
            EngageHover();
        };

        _interactionOverlay.MouseMove += (_, e) =>
        {
            _isPointerOverDock = true;
            _lastPointerActiveTickMs = Environment.TickCount64;
            Point pt = e.GetPosition(_dockAssembly);
            UpdateCursorFromOverlay(pt);

            if (_pressedTile is not null && e.LeftButton == MouseButtonState.Pressed)
            {
                HandlePotentialDrag(pt);
            }
            else if (_draggedTile is not null && e.LeftButton != MouseButtonState.Pressed)
            {
                FinishDragReorder();
            }
        };

        _interactionOverlay.MouseLeave += (_, _) =>
        {
            if (_draggedTile is not null)
                return;

            _isPointerOverDock = false;
            _lastPointerActiveTickMs = Environment.TickCount64;
            ReleasePressedTile();
            RelaxHover();
            SetDodgeTimerFast(true);
            SyncDodgeTimerState();
        };

        _interactionOverlay.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;
            DismissContextMenu();
            DismissPreviewPopup();

            Point pt = e.GetPosition(_dockAssembly);
            UpdateCursorFromOverlay(pt);
            var hit = FindTileAtPointerX(pt.X - _hostCenterX);
            if (hit is null) return;

            _pressedTile = hit;
            _pressDownOverlayPt = pt;
            _dragMovedOrder = false;
            hit.PressSpring.SetTarget(0.86, PressDownSpring);
            EnsureRenderLoop();
        };

        _interactionOverlay.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (_draggedTile is not null)
            {
                FinishDragReorder();
                return;
            }

            var pressed = _pressedTile;
            ReleasePressedTile();
            if (pressed is null) return;

            Point pt = e.GetPosition(_dockAssembly);
            var releasedOver = FindTileAtPointerX(pt.X - _hostCenterX);
            if (releasedOver is not null && !ReferenceEquals(releasedOver, pressed))
                return; // User dragged off the tile before releasing

            ActivateTile(pressed);
        };

        _interactionOverlay.LostMouseCapture += (_, _) =>
        {
            if (_draggedTile is not null)
                FinishDragReorder();
            ReleasePressedTile();
        };

        _interactionOverlay.MouseDown += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Middle)
            {
                e.Handled = true;
                Point pt = e.GetPosition(_dockAssembly);
                var hit = FindTileAtPointerX(pt.X - _hostCenterX);
                if (hit is not null && !hit.IsLauncher)
                {
                    if (_settingsStore.Current.Dock.MiddleClickAction == DockMiddleClickAction.CloseApp && hit.App.IsRunning)
                        _runningApps.CloseAllWindows(hit.App);
                    else
                        _runningApps.LaunchNewInstance(hit.App);
                }
            }
        };

        _interactionOverlay.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            Point pt = e.GetPosition(_dockAssembly);
            var hit = FindTileAtPointerX(pt.X - _hostCenterX);
            if (hit is null || hit.IsLauncher)
                return;

            OpenContextMenuForTile(hit);
        };

        _interactionOverlay.MouseWheel += (_, e) =>
        {
            Point pt = e.GetPosition(_dockAssembly);
            var hit = FindTileAtPointerX(pt.X - _hostCenterX);
            if (hit is null || hit.IsLauncher || !hit.App.IsRunning)
                return;

            e.Handled = true;
            int dir = e.Delta > 0 ? -1 : 1;
            _runningApps.CycleAppWindow(hit.App, dir);
        };
    }

    private void UpdateCursorFromOverlay(Point assemblyPt)
    {
        double xFromCenter = assemblyPt.X - _hostCenterX;
        _rawCursorXFromCenter = xFromCenter;

        if (!_hasCursorSample)
        {
            _hasCursorSample = true;
            _cursorXSpring.SnapTo(xFromCenter);
        }
        else
        {
            _cursorXSpring.SetTarget(xFromCenter, CursorFollowSpring);
        }

        EnsureRenderLoop();
    }

    private void EngageHover()
    {
        _hoverStrengthSpring.SetTarget(1.0, HoverEngageSpring);
        EnsureRenderLoop();
    }

    private void RelaxHover()
    {
        _hoveredSlotIndex = -1;
        _hasCursorSample = false;
        _pendingPreviewTile = null;
        _previewOpenTimer.Stop();
        if (_previewPopup is { IsVisible: true } && !_isPointerOverPreview && !_previewPopup.IsHauling)
        {
            _previewCloseTimer.Stop();
            _previewCloseTimer.Start();
        }
        _hoverStrengthSpring.SetTarget(0.0, HoverReleaseSpring);
        _haloOpacitySpring.SetTarget(0.0, SpringConfig.FlyoutClose);
        HideTooltipSmoothly();
        EnsureRenderLoop();
    }

    private void ReleasePressedTile()
    {
        if (_pressedTile is not null)
        {
            _pressedTile.PressSpring.SetTarget(1.0, PressUpSpring);
            _pressedTile = null;
            EnsureRenderLoop();
        }
    }

    private void ActivateTile(DockTileVisual tile)
    {
        if (tile.IsLauncher)
        {
            _openSpotlightAction?.Invoke();
            return;
        }

        var currentApp = tile.App;
        if (!currentApp.IsRunning && !currentApp.IsRunningOnOtherWorkspace)
        {
            // Authentic macOS vertical gravity hop while launching!
            tile.StartLaunchBounce(_clock.Elapsed.TotalSeconds);
            EnsureRenderLoop();
        }

        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
            _runningApps.LaunchNewInstance(currentApp);
        else
            _runningApps.ActivateOrLaunch(currentApp);
    }

    private void HandlePotentialDrag(Point assemblyPt)
    {
        var tile = _pressedTile;
        if (tile is null || tile.IsLauncher || !tile.App.IsPinned)
            return;

        if (_draggedTile is null)
        {
            if (Math.Abs(assemblyPt.X - _pressDownOverlayPt.X) < DragThresholdPx)
                return;

            // Enter live drag-to-reorder mode!
            _draggedTile = tile;
            _dragCurrentXFromCenter = assemblyPt.X - _hostCenterX;
            _interactionOverlay.CaptureMouse();
            Panel.SetZIndex(tile.Root, 200);
            tile.PressSpring.SetTarget(1.12, SpringConfig.DockLift);
            _haloOpacitySpring.SetTarget(0.0, SpringConfig.FlyoutClose);
            HideTooltipSmoothly();
            EnsureRenderLoop();
        }

        if (_draggedTile is not null)
        {
            _dragCurrentXFromCenter = assemblyPt.X - _hostCenterX;

            // Compute resting centers of all live pinned tiles using reusable scratch buffers (0 heap allocations)
            _dragPinnedScratch.Clear();
            _dragCentersScratch.Clear();
            int currentIdx = -1;
            for (int i = 0; i < _tiles.Count; i++)
            {
                var t = _tiles[i];
                if (t.IsLauncher || t.IsExiting || !t.App.IsPinned) continue;
                if (ReferenceEquals(t, _draggedTile))
                    currentIdx = _dragPinnedScratch.Count;
                _dragPinnedScratch.Add(t);
                _dragCentersScratch.Add(t.LastRestCenterX);
            }

            if (_dragPinnedScratch.Count > 1 && currentIdx >= 0)
            {
                int targetIdx = DockPhysicsEngine.ComputeReorderIndex(
                    _dragCurrentXFromCenter,
                    System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_dragCentersScratch),
                    currentIdx);
                if (targetIdx != currentIdx)
                {
                    var otherTile = _dragPinnedScratch[targetIdx];
                    int listIdxA = _tiles.IndexOf(_draggedTile);
                    int listIdxB = _tiles.IndexOf(otherTile);
                    if (listIdxA >= 0 && listIdxB >= 0)
                    {
                        _tiles.RemoveAt(listIdxA);
                        _tiles.Insert(listIdxB, _draggedTile);
                        _dragMovedOrder = true;
                        RebuildOrderedSlotList();
                    }
                }
            }

            EnsureRenderLoop();
        }
    }

    private void FinishDragReorder()
    {
        var dragged = _draggedTile;
        _draggedTile = null;
        _pressedTile = null;

        if (_interactionOverlay.IsMouseCaptured)
            _interactionOverlay.ReleaseMouseCapture();

        if (dragged is not null)
        {
            Panel.SetZIndex(dragged.Root, 10);
            dragged.PressSpring.SetTarget(1.0, PressUpSpring);

            if (_dragMovedOrder)
                PersistCurrentPinnedOrder();
        }

        _dragMovedOrder = false;
        _isPointerOverDock = _interactionOverlay.IsMouseOver;
        SyncDodgeTimerState();
        EnsureRenderLoop();
    }

    private int GetPinnedTileIndex(DockTileVisual tile)
    {
        if (tile.IsLauncher || !tile.App.IsPinned) return -1;
        int idx = 0;
        for (int i = 0; i < _tiles.Count; i++)
        {
            var t = _tiles[i];
            if (t.IsLauncher || t.IsExiting || !t.App.IsPinned) continue;
            if (ReferenceEquals(t, tile)) return idx;
            idx++;
        }
        return -1;
    }

    private void PersistCurrentPinnedOrder()
    {
        var settings = _settingsStore.Current;
        var byId = settings.Dock.PinnedApps.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        var reordered = new List<PinnedAppEntry>(settings.Dock.PinnedApps.Count);

        foreach (var t in _tiles)
        {
            if (t.IsLauncher || t.IsExiting || !t.App.IsPinned) continue;
            if (byId.TryGetValue(t.App.Id, out var entry))
                reordered.Add(entry);
        }

        // Preserve any entries not currently matched (safety net)
        foreach (var p in settings.Dock.PinnedApps)
        {
            if (!reordered.Any(r => string.Equals(r.Id, p.Id, StringComparison.OrdinalIgnoreCase)))
                reordered.Add(p);
        }

        settings.Dock.PinnedApps = reordered;
        _settingsStore.Save(settings);
    }

    private void OpenContextMenuForTile(DockTileVisual tile)
    {
        DismissContextMenu();
        DismissPreviewPopup();
        HideTooltipSmoothly();

        var app = tile.App;
        int pinnedIdx = GetPinnedTileIndex(tile);
        int pinnedCount = _tiles.Count(t => !t.IsLauncher && !t.IsExiting && t.App.IsPinned);

        var mon = _cachedPrimaryMonitor ??= WindowEffectsBridge.Current?.GetPrimaryMonitor();
        double scale = mon is not null ? Math.Max(0.5, mon.DpiScale) : 1.0;
        double screenBottom = mon is not null ? mon.BoundsPx.Bottom / scale : SystemParameters.PrimaryScreenHeight;

        double anchorCenterX = Left + _hostCenterX + tile.CenterXSpring.Value;
        double dockTopDip = screenBottom - _currentBottomMargin - _capsuleHeight;

        nint primaryHwnd = app.WindowHandles.Count > 0 ? app.WindowHandles[0] : 0;
        _iconCache.TryGet(app.ExecutablePath, primaryHwnd, DockIconDecodePx, out var cachedBmp);

        DockContextMenuWindow? menu = null;
        menu = new DockContextMenuWindow(
            app: app,
            iconBitmap: cachedBmp,
            canMoveLeft: pinnedIdx > 0,
            canMoveRight: pinnedIdx >= 0 && pinnedIdx < pinnedCount - 1,
            onActivateWindow: hwnd => _runningApps.ActivateWindow(hwnd),
            onCloseWindow: hwnd => _runningApps.CloseWindow(hwnd),
            onLaunchNew: () => _runningApps.LaunchNewInstance(app),
            onTogglePin: () => TogglePin(app),
            onReorderPinned: delta => ReorderPinnedByDelta(app.Id, delta),
            onCloseAll: () => _runningApps.CloseAllWindows(app),
            onDismissed: () =>
            {
                if (ReferenceEquals(_activeContextMenu, menu))
                {
                    _activeContextMenu = null;
                    _lastPointerActiveTickMs = Environment.TickCount64;
                    SyncDodgeTimerState();
                }
            },
            respectReduceMotion: _respectReduceMotion);

        _activeContextMenu = menu;
        SyncDodgeTimerState();
        menu.ShowAnchoredAbove(anchorCenterX, dockTopDip);
    }

    private void OpenPreviewForTile(DockTileVisual tile)
    {
        var dock = _settingsStore.Current.Dock;
        if (!dock.ShowHoverWindowPreviews || tile.IsLauncher || tile.IsExiting)
            return;

        var app = tile.App;
        if ((!app.IsRunning && !app.IsRunningOnOtherWorkspace) || app.WindowHandles.Count == 0)
            return;

        HideTooltipSmoothly();
        _previewCloseTimer.Stop();

        var mon = _cachedPrimaryMonitor ??= WindowEffectsBridge.Current?.GetPrimaryMonitor();
        double scale = mon is not null ? Math.Max(0.5, mon.DpiScale) : 1.0;
        double screenBottom = mon is not null ? mon.BoundsPx.Bottom / scale : SystemParameters.PrimaryScreenHeight;
        double anchorCenterX = Left + _hostCenterX + tile.CenterXSpring.Value;
        double dockTopDip = screenBottom - _currentBottomMargin - _capsuleHeight;

        _previewPopup ??= new DockWindowPreviewPopup(
            _effects,
            _runningApps,
            _media,
            _iconCache,
            onPointerEntered: () =>
            {
                _isPointerOverPreview = true;
                _previewCloseTimer.Stop();
                _lastPointerActiveTickMs = Environment.TickCount64;
                SyncDodgeTimerState();
            },
            onPointerLeft: () =>
            {
                _isPointerOverPreview = false;
                _lastPointerActiveTickMs = Environment.TickCount64;
                if (!_isPointerOverDock)
                {
                    _previewCloseTimer.Stop();
                    _previewCloseTimer.Start();
                }
                SyncDodgeTimerState();
            },
            onDismissed: () =>
            {
                _isPointerOverPreview = false;
                _lastPointerActiveTickMs = Environment.TickCount64;
                SyncDodgeTimerState();
            },
            respectReduceMotion: _respectReduceMotion);

        _previewPopup.ShowForApp(app, anchorCenterX, dockTopDip, dock.EnableDockMediaControls);
        SyncDodgeTimerState();
    }

    private void DismissPreviewPopup()
    {
        _previewOpenTimer.Stop();
        _previewCloseTimer.Stop();
        _pendingPreviewTile = null;
        _isPointerOverPreview = false;
        _previewPopup?.AnimateClose();
        SyncDodgeTimerState();
    }

    private void DismissContextMenu()
    {
        if (_activeContextMenu is { } menu)
        {
            _activeContextMenu = null;
            menu.AnimateDismiss();
            SyncDodgeTimerState();
        }
    }

    private void ReorderPinnedByDelta(string appId, int delta)
    {
        var settings = _settingsStore.Current;
        int idx = settings.Dock.PinnedApps.FindIndex(p => string.Equals(p.Id, appId, StringComparison.OrdinalIgnoreCase));
        int target = idx + delta;
        if (idx < 0 || target < 0 || target >= settings.Dock.PinnedApps.Count)
            return;

        (settings.Dock.PinnedApps[idx], settings.Dock.PinnedApps[target]) =
            (settings.Dock.PinnedApps[target], settings.Dock.PinnedApps[idx]);
        _settingsStore.Save(settings);
    }

    private void TogglePin(DockAppInfo app)
    {
        var settings = _settingsStore.Current;
        if (app.IsPinned)
            settings.Dock.PinnedApps.RemoveAll(p => string.Equals(p.Id, app.Id, StringComparison.OrdinalIgnoreCase));
        else
            settings.Dock.PinnedApps.Add(new PinnedAppEntry(app.Id, app.Name, app.ExecutablePath, app.Arguments));

        _settingsStore.Save(settings);
    }

    private void OnAppsChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (!_disposed && _draggedTile is null)
                SyncDockItems(animateDiff: true);
        });
    }

    private void OnSettingsChanged(object? sender, ShellSettings settings)
    {
        if (_disposed) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            _respectReduceMotion = settings.Theme.RespectReduceMotion;

            if (!settings.Dock.Enabled || _isFullscreenHidden)
            {
                _dodgeTimer.Stop();
                DismissContextMenu();
                HideTooltipImmediate();
                Hide();
                return;
            }

            SyncDockItems(animateDiff: true);

            if (!HasVisibleTiles())
            {
                _dodgeTimer.Stop();
                Hide();
                return;
            }

            if (!IsVisible)
                Show();

            SyncDodgeTimerState();
            RepositionCentered();
            EvaluateVisibility();
        });
    }

    private void SyncDodgeTimerState()
    {
        var dock = _settingsStore.Current.Dock;
        bool interacting = _isPointerOverDock ||
                           _isPointerOverPreview ||
                           _draggedTile is not null ||
                           _activeContextMenu is not null ||
                           (_previewPopup is { IsVisible: true });
        bool shouldPoll = !_disposed &&
                          !_isFullscreenHidden &&
                          dock.Enabled &&
                          HasVisibleTiles() &&
                          dock.VisibilityMode != DockVisibilityMode.AlwaysVisible &&
                          !interacting;

        if (shouldPoll)
        {
            if (!_dodgeTimer.IsEnabled)
                _dodgeTimer.Start();
        }
        else
        {
            if (_dodgeTimer.IsEnabled)
                _dodgeTimer.Stop();
            if (!_disposed && !_isFullscreenHidden && dock.Enabled && HasVisibleTiles())
                UpdateDockSlide(show: true);
        }
    }

    private bool HasVisibleTiles() => _tiles.Any(t => !t.IsExiting);

    private void ApplyDockVisualStyle(DockSettings dock)
    {
        bool light = AdaptiveThemeManager.IsCurrentlyLight;
        double cr = Math.Clamp(dock.CornerRadiusPx, 6, 28);
        bool showBorder = dock.ShowBorder;

        _glassGrain.Background = GlassNoiseBrush.GetForTheme(light);
        _shadowAmbient.Background = light ? ShadowAmbientLight : ShadowAmbientDark;
        _shadowContact.Background = light ? ShadowContactLight : ShadowContactDark;

        switch (dock.Style)
        {
            case DockVisualStyle.DockedGlass:
                double dockedTop = Math.Min(cr, 18);
                var dockedCr = new CornerRadius(dockedTop, dockedTop, 0, 0);
                _shadowAmbient.Visibility = Visibility.Visible;
                _shadowAmbient.CornerRadius = new CornerRadius(dockedTop + 5, dockedTop + 5, 0, 0);
                _shadowAmbient.Margin = new Thickness(-7, -5, -7, 0);
                _shadowContact.Visibility = Visibility.Visible;
                _shadowContact.CornerRadius = new CornerRadius(dockedTop + 2, dockedTop + 2, 0, 0);
                _shadowContact.Margin = new Thickness(-3, -2, -3, 0);
                _capsuleFill.Visibility = Visibility.Visible;
                _capsuleFill.CornerRadius = dockedCr;
                _glassGrain.Visibility = Visibility.Visible;
                _glassGrain.CornerRadius = dockedCr;
                _topCatchLine.Visibility = showBorder ? Visibility.Visible : Visibility.Collapsed;
                _rimBorder.Visibility = showBorder ? Visibility.Visible : Visibility.Collapsed;
                _rimBorder.CornerRadius = dockedCr;
                _rimBorder.BorderThickness = new Thickness(1, 1, 1, 0);
                break;

            case DockVisualStyle.MinimalIcons:
                _shadowAmbient.Visibility = Visibility.Collapsed;
                _shadowContact.Visibility = Visibility.Collapsed;
                _capsuleFill.Visibility = Visibility.Collapsed;
                _glassGrain.Visibility = Visibility.Collapsed;
                _topCatchLine.Visibility = Visibility.Collapsed;
                _rimBorder.Visibility = Visibility.Collapsed;
                break;

            default: // FloatingCapsule
                var pillCr = new CornerRadius(cr);
                _shadowAmbient.Visibility = Visibility.Visible;
                _shadowAmbient.CornerRadius = new CornerRadius(cr + 5);
                _shadowAmbient.Margin = new Thickness(-7, -2, -7, -9);
                _shadowContact.Visibility = Visibility.Visible;
                _shadowContact.CornerRadius = new CornerRadius(cr + 2);
                _shadowContact.Margin = new Thickness(-2.5, 0.5, -2.5, -4);
                _capsuleFill.Visibility = Visibility.Visible;
                _capsuleFill.CornerRadius = pillCr;
                _glassGrain.Visibility = Visibility.Visible;
                _glassGrain.CornerRadius = pillCr;
                _topCatchLine.Visibility = showBorder ? Visibility.Visible : Visibility.Collapsed;
                _topCatchLine.Margin = new Thickness(Math.Max(14, cr * 0.9), 0.5, Math.Max(14, cr * 0.9), 0);
                _rimBorder.Visibility = showBorder ? Visibility.Visible : Visibility.Collapsed;
                _rimBorder.CornerRadius = pillCr;
                _rimBorder.BorderThickness = new Thickness(1);
                break;
        }
    }

    /// <summary>
    /// Diffs live dock items against existing visuals so opening/closing/focusing apps NEVER
    /// causes jarring full rebuilds or interrupts hover animations.
    /// </summary>
    private void SyncDockItems(bool animateDiff)
    {
        var dockSettings = _settingsStore.Current.Dock;
        var items = _runningApps.GetDockItems(dockSettings.PinnedApps);

        var mon = _cachedPrimaryMonitor ??= WindowEffectsBridge.Current?.GetPrimaryMonitor();
        double scale = mon is not null ? Math.Max(0.5, mon.DpiScale) : 1.0;
        double screenWidthDip = mon is not null ? mon.BoundsPx.Width / scale : SystemParameters.PrimaryScreenWidth;

        int rawIconSize = Math.Clamp(dockSettings.IconSizePx, 28, 56);
        int rawSpacing = Math.Clamp(dockSettings.ItemSpacingPx, 4, 18);
        bool showLauncher = dockSettings.ShowLauncherButton && _openSpotlightAction is not null;

        int slotCount = items.Count + (showLauncher ? 1 : 0);
        double maxUsable = Math.Max(320, screenWidthDip - 96);
        int iconSize = rawIconSize;
        int spacing = rawSpacing;
        if (slotCount > 0 && slotCount * (iconSize + spacing) + 48 > maxUsable)
        {
            double targetPitch = (maxUsable - 48) / slotCount;
            spacing = Math.Clamp((int)Math.Floor(targetPitch * 0.16), 3, rawSpacing);
            iconSize = Math.Clamp((int)Math.Floor(targetPitch - spacing), 26, rawIconSize);
        }

        int bottomMargin = dockSettings.Style == DockVisualStyle.DockedGlass
            ? 0
            : Math.Clamp(dockSettings.BottomMarginPx, 0, 28);

        string visualSig = $"{dockSettings.Style}|{dockSettings.CornerRadiusPx}|{bottomMargin}|{dockSettings.ShowBorder}|{iconSize}|{spacing}|{AdaptiveThemeManager.IsCurrentlyLight}";
        bool geometryChanged = iconSize != _currentIconSize ||
                               spacing != _currentItemSpacing ||
                               bottomMargin != _currentBottomMargin ||
                               !string.Equals(visualSig, _lastVisualStyleSig, StringComparison.Ordinal);

        _currentIconSize = iconSize;
        _currentItemSpacing = spacing;
        _currentBottomMargin = bottomMargin;
        _horizontalPadding = dockSettings.Style == DockVisualStyle.MinimalIcons ? 6 : 12;
        _topPadding = dockSettings.Style == DockVisualStyle.MinimalIcons ? 4 : 8;
        _bottomPadding = dockSettings.Style == DockVisualStyle.DockedGlass ? 9 : 7;

        double tilePitch = iconSize + spacing;
        double tileHeight = iconSize + 10;
        _capsuleHeight = Math.Ceiling(tileHeight + _topPadding + _bottomPadding);

        if (geometryChanged)
        {
            _lastVisualStyleSig = visualSig;
            ApplyDockVisualStyle(dockSettings);

            // Update existing tiles' dimensions & baseline cleanly in place when sliders move!
            foreach (var existing in _tiles)
            {
                existing.ApplySizing(iconSize, tilePitch, tileHeight);
                Canvas.SetBottom(existing.Root, _bottomPadding);
            }

            foreach (var sep in _separators)
                sep.ApplySizing(iconSize, _capsuleHeight, _bottomPadding);

            _hoverHaloBaseWidth = iconSize + 10;
            _hoverHalo.Width = _hoverHaloBaseWidth;
            _hoverHalo.Height = iconSize + 8;
            // Concentric inner halo curvature: OuterRadius - 6px
            _hoverHalo.CornerRadius = new CornerRadius(Math.Clamp(dockSettings.CornerRadiusPx - 6, 6, 14));
            Canvas.SetBottom(_hoverHalo, _bottomPadding + 5);
        }

        // Build desired tile sequence (Launcher + Pinned + Unpinned Running)
        var desiredKeys = new List<string>(items.Count + 1);
        var desiredApps = new Dictionary<string, DockAppInfo>(StringComparer.OrdinalIgnoreCase);

        if (showLauncher)
        {
            const string launcherKey = "__launcher__";
            desiredKeys.Add(launcherKey);
            desiredApps[launcherKey] = new DockAppInfo(launcherKey, "Search", string.Empty, null, true, false, false, Array.Empty<nint>());
        }

        foreach (var app in items)
        {
            string key = BuildTileKey(app);
            if (!desiredApps.ContainsKey(key))
            {
                desiredKeys.Add(key);
                desiredApps[key] = app;
            }
        }

        // Map existing live tiles by key
        var existingByKey = new Dictionary<string, DockTileVisual>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in _tiles)
        {
            if (!existingByKey.ContainsKey(t.TileKey))
                existingByKey[t.TileKey] = t;
        }

        var nextTiles = new List<DockTileVisual>(desiredKeys.Count + 2);
        var desiredKeySet = new HashSet<string>(desiredKeys, StringComparer.OrdinalIgnoreCase);

        // 1. Keep/update existing tiles and spawn newly added tiles with smooth entry spring!
        foreach (string key in desiredKeys)
        {
            var app = desiredApps[key];
            if (existingByKey.TryGetValue(key, out var existing))
            {
                bool wasRunning = existing.App.IsRunning;
                existing.IsExiting = false;
                existing.App = app;
                string? nextBadge = key == "__launcher__" ? "Alt+Space" : FormatTileBadge(app);
                if (!string.Equals(existing.Label, app.Name, StringComparison.Ordinal) ||
                    !string.Equals(existing.Badge, nextBadge, StringComparison.Ordinal))
                {
                    existing.Label = app.Name;
                    existing.Badge = nextBadge;
                    existing.CachedTooltipWidth = EstimateTooltipWidth(existing.Label, existing.Badge);
                }
                existing.PresenceSpring.SetTarget(1.0, PresenceSpringConfig);

                // Stop launch bounce once the newly launched app actually appears!
                if (!wasRunning && app.IsRunning)
                    existing.StopLaunchBounceSoon();

                UpdateTileIndicator(existing, app, dockSettings.ShowRunningIndicators, animate: animateDiff);

                // Refresh icon if app just started and previously showed fallback glyph
                if (!existing.HasResolvedIcon && !existing.IsLauncher)
                    LoadTileIconAsync(existing, app, iconSize);

                nextTiles.Add(existing);
            }
            else
            {
                bool isLauncher = key == "__launcher__";
                var created = isLauncher
                    ? CreateLauncherVisual(key, iconSize, tilePitch, tileHeight)
                    : CreateAppVisual(key, app, iconSize, tilePitch, tileHeight, dockSettings.ShowRunningIndicators);

                created.CachedTooltipWidth = EstimateTooltipWidth(created.Label, created.Badge);

                if (animateDiff && !IsReducedMotionActive)
                {
                    created.PresenceSpring.SnapTo(0.01);
                    created.PresenceSpring.SetTarget(1.0, PresenceSpringConfig);
                    created.Root.Opacity = 0.0;
                }
                else
                {
                    created.PresenceSpring.SnapTo(1.0);
                    created.Root.Opacity = 1.0;
                }

                _itemsCanvas.Children.Add(created.Root);
                nextTiles.Add(created);
            }
        }

        // 2. Smoothly animate out removed tiles instead of jarring pop-out!
        foreach (var oldTile in _tiles)
        {
            if (desiredKeySet.Contains(oldTile.TileKey))
                continue;

            if (!animateDiff || IsReducedMotionActive)
            {
                _itemsCanvas.Children.Remove(oldTile.Root);
            }
            else
            {
                oldTile.IsExiting = true;
                oldTile.PresenceSpring.SetTarget(0.0, SpringConfig.FlyoutClose);
                nextTiles.Add(oldTile);
            }
        }

        _tiles.Clear();
        _tiles.AddRange(nextTiles);

        if (!HasVisibleTiles())
        {
            HideTooltipImmediate();
            Hide();
            return;
        }

        RebuildOrderedSlotList();

        // Compute resting layout so we know host window bounds (never resize host during hover!)
        var restFrame = ComputeCurrentLayoutFrame(cursorX: double.NaN, hoverStrength: 0.0);
        _restingCapsuleWidth = Math.Ceiling(restFrame.CapsuleWidth);

        double maxGain = dockSettings.EnableHoverMagnification
            ? Math.Clamp(dockSettings.MagnificationStrength - 1.0, 0.0, 0.58)
            : 0.0;
        double maxExpansionAllowance = Math.Ceiling((iconSize * maxGain * 4.4) + 56.0);
        double desiredHostWidth = Math.Min(
            screenWidthDip,
            Math.Max(380.0, Math.Ceiling(_restingCapsuleWidth + maxExpansionAllowance + (SideRoom * 2.0))));
        double desiredHostHeight = Math.Ceiling(_capsuleHeight + TopOverlayRoom + bottomMargin);

        // Only update HWND size when strictly needed (not during hover sweeps!)
        bool hostResized = Math.Abs(Width - desiredHostWidth) > 28.0 ||
                           Width < _restingCapsuleWidth + maxExpansionAllowance + (SideRoom * 1.4) ||
                           Math.Abs(Height - desiredHostHeight) > 0.5 ||
                           double.IsNaN(Width) || Width <= 0;

        if (hostResized)
        {
            Width = desiredHostWidth;
            Height = desiredHostHeight;
            _hostCenterX = Width / 2.0;
            RepositionCentered();
        }

        _capsuleChrome.Height = _capsuleHeight;
        _capsuleChrome.Margin = new Thickness(0, 0, 0, bottomMargin);
        _itemsCanvas.Height = _capsuleHeight + TopOverlayRoom;
        _itemsCanvas.Margin = new Thickness(0, 0, 0, bottomMargin);
        _haloCanvas.Height = _capsuleHeight + TopOverlayRoom;
        _haloCanvas.Margin = new Thickness(0, 0, 0, bottomMargin);
        _interactionOverlay.Margin = new Thickness(0, 0, 0, bottomMargin);
        _tooltipRoot.Margin = new Thickness(0, 0, 0, bottomMargin);

        _hiddenSlideDistance = _capsuleHeight + bottomMargin + 20.0;

        // Snap initial positions on first build so tiles don't fly in from X=0
        if (!animateDiff)
        {
            _capsuleWidthSpring.SnapTo(restFrame.CapsuleWidth);
            for (int i = 0; i < _orderedSlots.Count && i < restFrame.SlotCount; i++)
            {
                var slot = _orderedSlots[i];
                var target = _slotOutputsBuffer[i];
                slot.CenterXSpring.SnapTo(target.CenterX);
                if (slot.Tile is { } tile)
                {
                    tile.LastRestCenterX = target.RestCenterX;
                    tile.ScaleSpring.SnapTo(1.0);
                    tile.LiftYSpring.SnapTo(0.0);
                }
            }
            ApplyFrameToVisuals(restFrame, dt: 0.0, snapOnly: true);
        }
        else
        {
            // Initialize brand-new tiles at their computed resting X so they bloom cleanly in place!
            for (int i = 0; i < _orderedSlots.Count && i < restFrame.SlotCount; i++)
            {
                var slot = _orderedSlots[i];
                var target = _slotOutputsBuffer[i];
                if (!slot.HasInitialPosition)
                {
                    slot.HasInitialPosition = true;
                    slot.CenterXSpring.SnapTo(target.CenterX);
                }
                if (slot.Tile is { } tile)
                    tile.LastRestCenterX = target.RestCenterX;
            }
            EnsureRenderLoop();
        }

        if (!_isFullscreenHidden && dockSettings.Enabled)
        {
            if (!IsVisible)
            {
                Show();
                RepositionCentered();
            }
        }
    }

    private void RebuildOrderedSlotList()
    {
        _orderedSlots.Clear();

        var activeTiles = _tiles;
        bool hasLauncher = activeTiles.Any(t => t.IsLauncher && !t.IsExiting);
        bool hasPinned = activeTiles.Any(t => !t.IsLauncher && t.App.IsPinned && !t.IsExiting);
        bool hasUnpinned = activeTiles.Any(t => !t.IsLauncher && !t.App.IsPinned && !t.IsExiting);

        bool addedLauncherSep = false;
        bool addedPinnedSep = false;
        int usedSepCount = 0;

        DockSeparatorVisual AcquireSeparator()
        {
            if (usedSepCount < _separators.Count)
            {
                var reused = _separators[usedSepCount++];
                reused.ApplySizing(_currentIconSize, _capsuleHeight, _bottomPadding);
                return reused;
            }

            var created = CreateSeparatorVisual(_currentIconSize);
            _separators.Add(created);
            _itemsCanvas.Children.Add(created.Root);
            usedSepCount++;
            return created;
        }

        for (int i = 0; i < activeTiles.Count; i++)
        {
            var tile = activeTiles[i];

            if (!tile.IsLauncher && hasLauncher && !addedLauncherSep && (hasPinned || hasUnpinned))
            {
                addedLauncherSep = true;
                _orderedSlots.Add(new DockSlotEntry(AcquireSeparator()));
            }

            if (!tile.IsLauncher && !tile.App.IsPinned && !tile.IsExiting && hasPinned && !addedPinnedSep)
            {
                addedPinnedSep = true;
                _orderedSlots.Add(new DockSlotEntry(AcquireSeparator()));
            }

            _orderedSlots.Add(new DockSlotEntry(tile));
        }

        // Remove any excess separators cleanly
        for (int i = _separators.Count - 1; i >= usedSepCount; i--)
        {
            _itemsCanvas.Children.Remove(_separators[i].Root);
            _separators.RemoveAt(i);
        }
    }

    private DockLayoutSummary ComputeCurrentLayoutFrame(double cursorX, double hoverStrength)
    {
        int count = _orderedSlots.Count;
        if (_slotInputsBuffer.Length < count)
        {
            int newCap = Math.Max(32, count * 2);
            _slotInputsBuffer = new DockSlotInput[newCap];
            _slotOutputsBuffer = new DockSlotLayout[newCap];
        }

        int draggedSlotIdx = -1;
        double tilePitch = _currentIconSize + _currentItemSpacing;

        for (int i = 0; i < count; i++)
        {
            var entry = _orderedSlots[i];
            if (entry.Tile is { } tile)
            {
                if (ReferenceEquals(tile, _draggedTile))
                    draggedSlotIdx = i;
                _slotInputsBuffer[i] = new DockSlotInput(tilePitch, IsInteractive: !tile.IsExiting, Presence01: tile.PresenceSpring.Value);
            }
            else
            {
                _slotInputsBuffer[i] = new DockSlotInput(SeparatorWidth, IsInteractive: false, Presence01: 1.0);
            }
        }

        var dock = _settingsStore.Current.Dock;
        double mag = dock.EnableHoverMagnification ? dock.MagnificationStrength : 1.0;

        return DockPhysicsEngine.ComputeLayout(
            slots: _slotInputsBuffer.AsSpan(0, count),
            outputSlots: _slotOutputsBuffer.AsSpan(0, count),
            iconSize: _currentIconSize,
            itemSpacing: _currentItemSpacing,
            horizontalPadding: _horizontalPadding,
            cursorXFromCenter: cursorX,
            hoverStrength01: hoverStrength,
            magnificationStrength: mag,
            draggedSlotIndex: draggedSlotIdx);
    }

    private void EnsureRenderLoop()
    {
        if (_disposed || _isRenderAttached)
            return;

        _lastRenderTime = TimeSpan.Zero;
        _lastWallSeconds = _clock.Elapsed.TotalSeconds;
        CompositionTarget.Rendering += OnRenderTick;
        _isRenderAttached = true;
    }

    private void DetachRenderLoop()
    {
        if (!_isRenderAttached)
            return;

        CompositionTarget.Rendering -= OnRenderTick;
        _isRenderAttached = false;
    }

    private void OnRenderTick(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            DetachRenderLoop();
            return;
        }

        double dt;
        if (e is RenderingEventArgs re && re.RenderingTime > TimeSpan.Zero)
        {
            if (_lastRenderTime > TimeSpan.Zero && re.RenderingTime <= _lastRenderTime)
                return;

            dt = _lastRenderTime > TimeSpan.Zero
                ? (re.RenderingTime - _lastRenderTime).TotalSeconds
                : (_clock.Elapsed.TotalSeconds - _lastWallSeconds);
            _lastRenderTime = re.RenderingTime;
            _lastWallSeconds = _clock.Elapsed.TotalSeconds;
        }
        else
        {
            double now = _clock.Elapsed.TotalSeconds;
            dt = now - _lastWallSeconds;
            _lastWallSeconds = now;
        }

        if (dt <= 0.0004) return;
        if (dt > 0.04) dt = 1.0 / 60.0;

        bool reduced = IsReducedMotionActive;

        // 1. Step dock visibility slide
        double slideVal = StepOrSnap(_visibilitySpring, dt, reduced);
        ApplySlideProgress(slideVal);

        // 2. Step hover engagement & cursor tracking
        double hoverStrength = StepOrSnap(_hoverStrengthSpring, dt, reduced);
        double cursorX = _hasCursorSample
            ? StepOrSnap(_cursorXSpring, dt, reduced)
            : _rawCursorXFromCenter;

        // 3. Step tile presence springs FIRST so layout reflects live entering/exiting widths
        bool anyAnimating = !_visibilitySpring.IsSettled ||
                            !_hoverStrengthSpring.IsSettled ||
                            (_hasCursorSample && !_cursorXSpring.IsSettled);

        bool needsExitingCleanup = false;
        for (int i = 0; i < _tiles.Count; i++)
        {
            var tile = _tiles[i];
            double p = StepOrSnap(tile.PresenceSpring, dt, reduced);
            if (!tile.PresenceSpring.IsSettled)
                anyAnimating = true;
            if (tile.IsExiting && p <= 0.008)
                needsExitingCleanup = true;
        }

        // 4. Compute analytical wave layout (zero oscillation, zero heap allocations per frame!)
        double effectiveCursor = (_draggedTile is not null || !_isPointerOverDock && hoverStrength < 0.01)
            ? double.NaN
            : cursorX;
        var frame = ComputeCurrentLayoutFrame(effectiveCursor, _draggedTile is not null ? 0.0 : hoverStrength);

        // 5. Update hovered tile + gliding halo + tooltip targets
        UpdateHoverTargets(frame, hoverStrength);

        // 6. Step all slot & visual springs and push GPU transforms
        bool slotsActive = ApplyFrameToVisuals(frame, dt, snapOnly: reduced);
        if (slotsActive)
            anyAnimating = true;

        // 7. Cleanup fully exited tiles once invisible
        if (needsExitingCleanup)
        {
            bool removedAny = false;
            for (int i = _tiles.Count - 1; i >= 0; i--)
            {
                if (_tiles[i].IsExiting && _tiles[i].PresenceSpring.Value <= 0.008)
                {
                    _itemsCanvas.Children.Remove(_tiles[i].Root);
                    _tiles.RemoveAt(i);
                    removedAny = true;
                }
            }
            if (removedAny)
            {
                RebuildOrderedSlotList();
                anyAnimating = true;
            }
        }

        if (!anyAnimating && _draggedTile is null)
            DetachRenderLoop();
    }

    private void UpdateHoverTargets(DockLayoutSummary frame, double hoverStrength)
    {
        var dock = _settingsStore.Current.Dock;
        int newHoverSlot = (_isPointerOverDock && _draggedTile is null && hoverStrength > 0.02)
            ? frame.HoveredSlotIndex
            : -1;

        DockTileVisual? hoveredTile = (newHoverSlot >= 0 && newHoverSlot < _orderedSlots.Count)
            ? _orderedSlots[newHoverSlot].Tile
            : null;

        if (hoveredTile is not null && hoveredTile.IsExiting)
        {
            hoveredTile = null;
            newHoverSlot = -1;
        }

        if (newHoverSlot != _hoveredSlotIndex)
        {
            _hoveredSlotIndex = newHoverSlot;

            if (hoveredTile is not null)
            {
                double targetHaloW = (_currentIconSize + 10) * (1.0 + (hoveredTile.ScaleSpring.Target - 1.0) * 0.45);
                double haloCenterX = _hostCenterX + hoveredTile.CenterXSpring.Value;

                if (_hoverHalo.Opacity < 0.05)
                {
                    _haloXSpring.SnapTo(haloCenterX);
                    _haloWidthSpring.SnapTo(targetHaloW);
                }
                else
                {
                    _haloXSpring.SetTarget(haloCenterX, SpringConfig.DockGlide);
                    _haloWidthSpring.SetTarget(targetHaloW, SpringConfig.DockGlide);
                }

                double targetHaloOpacity = dock.Style == DockVisualStyle.MinimalIcons ? 0.92 : 0.76;
                _haloOpacitySpring.SetTarget(targetHaloOpacity, SpringConfig.FlyoutOpen);

                bool canShowPreview = dock.ShowHoverWindowPreviews &&
                                      _activeContextMenu is null &&
                                      !hoveredTile.IsLauncher &&
                                      (hoveredTile.App.IsRunning || hoveredTile.App.IsRunningOnOtherWorkspace) &&
                                      hoveredTile.App.WindowHandles.Count > 0;

                if (canShowPreview)
                {
                    _previewCloseTimer.Stop();
                    _pendingPreviewTile = hoveredTile;
                    if (_previewPopup is { IsVisible: true })
                    {
                        // Instantly glide preview popup to the newly hovered running app
                        _previewOpenTimer.Stop();
                        OpenPreviewForTile(hoveredTile);
                    }
                    else
                    {
                        _previewOpenTimer.Stop();
                        _previewOpenTimer.Start();
                        if (dock.ShowTooltips && _activeContextMenu is null)
                            ShowOrGlideTooltip(hoveredTile);
                    }
                }
                else
                {
                    _pendingPreviewTile = null;
                    _previewOpenTimer.Stop();
                    if (_previewPopup is { IsVisible: true } && !_isPointerOverPreview)
                    {
                        _previewCloseTimer.Stop();
                        _previewCloseTimer.Start();
                    }

                    if (dock.ShowTooltips && _activeContextMenu is null)
                        ShowOrGlideTooltip(hoveredTile);
                    else
                        HideTooltipSmoothly();
                }
            }
            else
            {
                _pendingPreviewTile = null;
                _previewOpenTimer.Stop();
                if (_previewPopup is { IsVisible: true } && !_isPointerOverPreview)
                {
                    _previewCloseTimer.Stop();
                    _previewCloseTimer.Start();
                }
                _haloOpacitySpring.SetTarget(0.0, SpringConfig.FlyoutClose);
                HideTooltipSmoothly();
            }
        }
        else if (hoveredTile is not null)
        {
            // Continuously track the hovered tile's displaced center & magnified width smoothly!
            double targetHaloW = (_currentIconSize + 10) * (1.0 + (hoveredTile.ScaleSpring.Value - 1.0) * 0.35);
            double haloCenterX = _hostCenterX + hoveredTile.CenterXSpring.Value;
            _haloXSpring.SetTarget(haloCenterX, SpringConfig.DockGlide);
            _haloWidthSpring.SetTarget(targetHaloW, SpringConfig.DockGlide);

            if (dock.ShowTooltips && _isTooltipShown && _activeContextMenu is null)
            {
                double tipX = ComputeTooltipX(hoveredTile.CenterXSpring.Value, hoveredTile.CachedTooltipWidth);
                double tipY = ComputeTooltipY(hoveredTile);
                _tooltipXSpring.SetTarget(tipX, SpringConfig.DockGlide);
                _tooltipYSpring.SetTarget(tipY, SpringConfig.DockGlide);
            }
        }
    }

    private bool ApplyFrameToVisuals(DockLayoutSummary frame, double dt, bool snapOnly)
    {
        bool anyActive = false;
        double nowSec = _clock.Elapsed.TotalSeconds;
        double tilePitch = _currentIconSize + _currentItemSpacing;
        double maxLiveTopLift = 0.0;

        // 1. Capsule width breathes symmetrically with the wave (epsilon-guarded against no-op layout churn)
        _capsuleWidthSpring.SetTarget(frame.CapsuleWidth, SpringConfig.DockReflow);
        double capsuleW = Math.Max(48.0, StepOrSnap(_capsuleWidthSpring, dt, snapOnly));
        if (!_capsuleWidthSpring.IsSettled) anyActive = true;

        if (Math.Abs(_lastCapsuleWidth - capsuleW) > 0.05)
        {
            _lastCapsuleWidth = capsuleW;
            _capsuleChrome.Width = capsuleW;
        }

        // 2. Position every tile & separator purely via GPU RenderTransforms!
        int slotCount = Math.Min(_orderedSlots.Count, frame.SlotCount);
        for (int i = 0; i < slotCount; i++)
        {
            var entry = _orderedSlots[i];
            var target = _slotOutputsBuffer[i];

            if (entry.Tile is { } tile)
            {
                tile.LastRestCenterX = target.RestCenterX;

                bool isDragged = ReferenceEquals(tile, _draggedTile);
                double desiredX = isDragged ? _dragCurrentXFromCenter : target.CenterX;
                double desiredScale = isDragged ? 1.0 : target.Scale;
                double desiredLift = isDragged ? -9.0 : target.LiftY;

                if (isDragged)
                {
                    tile.CenterXSpring.SnapTo(desiredX);
                }
                else
                {
                    tile.CenterXSpring.SetTarget(desiredX, SpringConfig.DockReflow);
                }

                tile.ScaleSpring.SetTarget(desiredScale, SpringConfig.DockWave);
                tile.LiftYSpring.SetTarget(desiredLift, SpringConfig.DockWave);

                double curX = StepOrSnap(tile.CenterXSpring, dt, snapOnly);
                double curScale = StepOrSnap(tile.ScaleSpring, dt, snapOnly);
                double curLift = StepOrSnap(tile.LiftYSpring, dt, snapOnly);
                double curPress = StepOrSnap(tile.PressSpring, dt, snapOnly);
                double curIndW = StepOrSnap(tile.IndicatorWidthSpring, dt, snapOnly);
                double curPresence = Math.Clamp(tile.PresenceSpring.Value, 0.0, 1.0);

                // Authentic macOS parabolic gravity bounce on app launch
                double bounceY = 0.0;
                double bounceSX = 1.0;
                double bounceSY = 1.0;
                if (tile.IsBouncing)
                {
                    if (snapOnly)
                    {
                        tile.IsBouncing = false;
                    }
                    else
                    {
                        var (offY, sx, sy, done) = DockPhysicsEngine.EvaluateLaunchBounce(nowSec - tile.BounceStartSec, peakHeightDip: Math.Max(14.0, _currentIconSize * 0.46));
                        bounceY = offY;
                        bounceSX = sx;
                        bounceSY = sy;
                        if (done)
                            tile.IsBouncing = false;
                        else
                            anyActive = true;
                    }
                }

                if (!tile.CenterXSpring.IsSettled ||
                    !tile.ScaleSpring.IsSettled ||
                    !tile.LiftYSpring.IsSettled ||
                    !tile.PressSpring.IsSettled ||
                    !tile.IndicatorWidthSpring.IsSettled)
                {
                    anyActive = true;
                }

                // Presence entry/exit ease (bloom up gently from the dock floor)
                double presenceScale = 0.35 + (0.65 * curPresence);
                double presenceDropY = 12.0 * (1.0 - curPresence);

                tile.SlotTranslate.X = _hostCenterX + curX - (tilePitch / 2.0);
                tile.SlotTranslate.Y = presenceDropY;
                if (Math.Abs(tile.Root.Opacity - curPresence) > 0.002)
                    tile.Root.Opacity = curPresence;

                double finalScaleX = curScale * curPress * bounceSX * presenceScale;
                double finalScaleY = curScale * curPress * bounceSY * presenceScale;
                tile.IconScale.ScaleX = finalScaleX;
                tile.IconScale.ScaleY = finalScaleY;
                tile.IconTranslate.Y = curLift + bounceY;

                // Subtle grounding contact shadow softens as icon lifts higher
                double liftFactor = Math.Clamp((-curLift - bounceY) / 22.0, 0.0, 1.0);
                tile.ContactShadow.Opacity = 0.55 * (1.0 - liftFactor * 0.55) * curPresence;
                tile.ContactShadowScale.ScaleX = Math.Max(0.65, curScale * (1.0 - liftFactor * 0.2));

                if (!tile.IsLauncher)
                {
                    double clampedIndW = Math.Max(3.0, curIndW);
                    if (Math.Abs(tile.LastAppliedIndWidth - clampedIndW) > 0.05)
                    {
                        tile.LastAppliedIndWidth = clampedIndW;
                        tile.IndicatorPrimary.Width = clampedIndW;
                    }
                }

                double extraUp = Math.Max(0.0, (_currentIconSize * (curScale - 1.0)) + (-curLift));
                if (extraUp > maxLiveTopLift)
                    maxLiveTopLift = extraUp;
            }
            else if (entry.Separator is { } sep)
            {
                sep.CenterXSpring.SetTarget(target.CenterX, SpringConfig.DockReflow);
                double curX = StepOrSnap(sep.CenterXSpring, dt, snapOnly);
                if (!sep.CenterXSpring.IsSettled) anyActive = true;
                sep.Translate.X = _hostCenterX + curX - (SeparatorWidth / 2.0);
            }
        }

        // 3. Keep the unified interaction overlay seamlessly aligned to the live capsule + magnified top!
        double overlayHeight = _capsuleHeight + (_isPointerOverDock ? Math.Ceiling(maxLiveTopLift + 12.0) : 0.0);
        if (Math.Abs(_lastOverlayWidth - capsuleW) > 0.05)
        {
            _lastOverlayWidth = capsuleW;
            _interactionOverlay.Width = capsuleW;
        }
        if (Math.Abs(_lastOverlayHeight - overlayHeight) > 0.5)
        {
            _lastOverlayHeight = overlayHeight;
            _interactionOverlay.Height = overlayHeight;
        }
        _overlayTranslate.X = _hostCenterX - (capsuleW / 2.0);

        // 4. Step hover halo purely via GPU ScaleTransform + TranslateTransform (zero layout pass!)
        double haloCenterX = StepOrSnap(_haloXSpring, dt, snapOnly);
        double haloW = Math.Max(24.0, StepOrSnap(_haloWidthSpring, dt, snapOnly));
        double haloOp = Math.Clamp(StepOrSnap(_haloOpacitySpring, dt, snapOnly), 0.0, 1.0);
        double baseW = Math.Max(24.0, _hoverHaloBaseWidth);
        _haloTranslate.X = haloCenterX - (baseW / 2.0);
        _haloScale.ScaleX = haloW / baseW;
        if (Math.Abs(_hoverHalo.Opacity - haloOp) > 0.002)
            _hoverHalo.Opacity = haloOp;
        if (!_haloXSpring.IsSettled || !_haloWidthSpring.IsSettled || !_haloOpacitySpring.IsSettled)
            anyActive = true;

        // 5. Step gliding tooltip pill
        double tipX = StepOrSnap(_tooltipXSpring, dt, snapOnly);
        double tipY = StepOrSnap(_tooltipYSpring, dt, snapOnly);
        double tipOp = Math.Clamp(StepOrSnap(_tooltipOpacitySpring, dt, snapOnly), 0.0, 1.0);
        _tooltipTranslate.X = tipX;
        _tooltipTranslate.Y = tipY + (6.0 * (1.0 - tipOp));
        double tipScale = 0.93 + (0.07 * tipOp);
        _tooltipScale.ScaleX = tipScale;
        _tooltipScale.ScaleY = tipScale;
        if (Math.Abs(_tooltipRoot.Opacity - tipOp) > 0.002)
            _tooltipRoot.Opacity = tipOp;
        if (!_tooltipXSpring.IsSettled || !_tooltipYSpring.IsSettled || !_tooltipOpacitySpring.IsSettled)
            anyActive = true;

        return anyActive;
    }

    private static double StepOrSnap(DampedSpring spring, double dt, bool snap)
    {
        if (snap)
        {
            spring.SnapTo(spring.Target);
            return spring.Value;
        }
        return spring.Step(dt);
    }

    private DockTileVisual? FindTileAtPointerX(double xFromCenter)
    {
        DockTileVisual? best = null;
        double bestDist = double.MaxValue;
        double maxHitRadius = (_currentIconSize + _currentItemSpacing) * 0.72;

        for (int i = 0; i < _tiles.Count; i++)
        {
            var t = _tiles[i];
            if (t.IsExiting) continue;
            double d = Math.Abs(xFromCenter - t.CenterXSpring.Value);
            if (d < bestDist)
            {
                bestDist = d;
                best = t;
            }
        }

        return best is not null && bestDist <= maxHitRadius ? best : null;
    }

    private DockSeparatorVisual CreateSeparatorVisual(int iconSize)
    {
        var line = new Border
        {
            Width = 1,
            Height = Math.Round(iconSize * 0.56),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, _bottomPadding + 10 + Math.Round(iconSize * 0.16)),
            Opacity = 0.65,
            IsHitTestVisible = false
        };
        line.SetResourceReference(Border.BackgroundProperty, "DividerBrush");

        var translate = new TranslateTransform(0, 0);
        var host = new Grid
        {
            Width = SeparatorWidth,
            Height = _capsuleHeight,
            IsHitTestVisible = false,
            RenderTransform = translate
        };
        Canvas.SetBottom(host, 0);
        host.Children.Add(line);

        return new DockSeparatorVisual(host, line, translate, new DampedSpring(0.0, SpringConfig.DockReflow));
    }

    private DockTileVisual CreateLauncherVisual(string key, int iconSize, double tilePitch, double tileHeight)
    {
        var slotTranslate = new TranslateTransform(0, 0);
        var iconScale = new ScaleTransform(1.0, 1.0);
        var iconTranslate = new TranslateTransform(0, 0);
        var iconTg = new TransformGroup();
        iconTg.Children.Add(iconScale);
        iconTg.Children.Add(iconTranslate);

        var shadowScale = new ScaleTransform(1.0, 1.0);
        var contactShadow = new Ellipse
        {
            Width = Math.Round(iconSize * 0.68),
            Height = 4.5,
            Fill = IconContactShadowBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 6),
            RenderTransform = shadowScale,
            RenderTransformOrigin = new Point(0.5, 0.5),
            Opacity = 0.45,
            IsHitTestVisible = false
        };

        var searchIcon = CoveIcons.Create(CoveIcons.Search, Math.Max(15, iconSize * 0.44), "TextPrimaryBrush", strokeThickness: 1.8);

        var badge = new Border
        {
            Width = iconSize - 2,
            Height = iconSize - 2,
            CornerRadius = new CornerRadius(Math.Round((iconSize - 2) * 0.28)),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Child = searchIcon
        };
        badge.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");
        badge.SetResourceReference(Border.BorderBrushProperty, "SpecularRimBrush");

        var iconSlot = new Grid
        {
            Width = iconSize,
            Height = iconSize,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 8),
            RenderTransform = iconTg,
            RenderTransformOrigin = new Point(0.5, 0.92),
            IsHitTestVisible = false
        };
        iconSlot.Children.Add(badge);

        var root = new Grid
        {
            Width = tilePitch,
            Height = tileHeight,
            IsHitTestVisible = false,
            ClipToBounds = false,
            RenderTransform = slotTranslate
        };
        Panel.SetZIndex(root, 10);
        Canvas.SetBottom(root, _bottomPadding);
        root.Children.Add(contactShadow);
        root.Children.Add(iconSlot);

        var dummyInd1 = new Border { Visibility = Visibility.Collapsed };
        var dummyInd2 = new Border { Visibility = Visibility.Collapsed };

        return new DockTileVisual(
            tileKey: key,
            root: root,
            iconSlot: iconSlot,
            contactShadow: contactShadow,
            contactShadowScale: shadowScale,
            indicatorPrimary: dummyInd1,
            indicatorSecondary: dummyInd2,
            slotTranslate: slotTranslate,
            iconScale: iconScale,
            iconTranslate: iconTranslate,
            app: new DockAppInfo(key, "Search", string.Empty, null, true, false, false, Array.Empty<nint>()),
            label: "Search",
            badge: "Alt+Space",
            isLauncher: true,
            initialIndWidth: 0);
    }

    private DockTileVisual CreateAppVisual(
        string key,
        DockAppInfo app,
        int iconSize,
        double tilePitch,
        double tileHeight,
        bool showIndicators)
    {
        var slotTranslate = new TranslateTransform(0, 0);
        var iconScale = new ScaleTransform(1.0, 1.0);
        var iconTranslate = new TranslateTransform(0, 0);
        var iconTg = new TransformGroup();
        iconTg.Children.Add(iconScale);
        iconTg.Children.Add(iconTranslate);

        var shadowScale = new ScaleTransform(1.0, 1.0);
        var contactShadow = new Ellipse
        {
            Width = Math.Round(iconSize * 0.68),
            Height = 4.5,
            Fill = IconContactShadowBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 6),
            RenderTransform = shadowScale,
            RenderTransformOrigin = new Point(0.5, 0.5),
            Opacity = 0.5,
            IsHitTestVisible = false
        };

        var iconSlot = new Grid
        {
            Width = iconSize,
            Height = iconSize,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 8),
            RenderTransform = iconTg,
            RenderTransformOrigin = new Point(0.5, 0.94),
            IsHitTestVisible = false
        };

        var indicatorsRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 1.0),
            IsHitTestVisible = false
        };

        var indicatorPrimary = new Border
        {
            Height = 3.2,
            CornerRadius = new CornerRadius(1.6),
            VerticalAlignment = VerticalAlignment.Center
        };
        var indicatorSecondary = new Border
        {
            Width = 3.2,
            Height = 3.2,
            CornerRadius = new CornerRadius(1.6),
            Margin = new Thickness(2.5, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        indicatorsRow.Children.Add(indicatorPrimary);
        indicatorsRow.Children.Add(indicatorSecondary);

        var root = new Grid
        {
            Width = tilePitch,
            Height = tileHeight,
            IsHitTestVisible = false,
            ClipToBounds = false,
            RenderTransform = slotTranslate
        };
        Panel.SetZIndex(root, 10);
        Canvas.SetBottom(root, _bottomPadding);
        root.Children.Add(contactShadow);
        root.Children.Add(iconSlot);
        root.Children.Add(indicatorsRow);

        double initIndW = app.IsFocused ? 14.0 : app.IsRunningOnOtherWorkspace ? 5.0 : 4.8;
        var tile = new DockTileVisual(
            tileKey: key,
            root: root,
            iconSlot: iconSlot,
            contactShadow: contactShadow,
            contactShadowScale: shadowScale,
            indicatorPrimary: indicatorPrimary,
            indicatorSecondary: indicatorSecondary,
            slotTranslate: slotTranslate,
            iconScale: iconScale,
            iconTranslate: iconTranslate,
            app: app,
            label: app.Name,
            badge: FormatTileBadge(app),
            isLauncher: false,
            initialIndWidth: initIndW);

        UpdateTileIndicator(tile, app, showIndicators, animate: false);
        LoadTileIconAsync(tile, app, iconSize);
        return tile;
    }

    private const int DockIconDecodePx = 128;

    private void LoadTileIconAsync(DockTileVisual tile, DockAppInfo app, int iconSize)
    {
        nint primaryHwnd = app.WindowHandles.Count > 0 ? app.WindowHandles[0] : 0;
        string exePath = app.ExecutablePath;
        if (_iconCache.TryGet(exePath, primaryHwnd, DockIconDecodePx, out var cached) && cached is not null)
        {
            tile.SetIconImage(cached, iconSize);
            return;
        }

        if (tile.IconSlot.Children.Count == 0)
            tile.IconSlot.Children.Add(MakeFallbackGlyph(app.Name, iconSize));

        long gen = Interlocked.Increment(ref _iconLoadGeneration);

        _ = _iconCache.GetOrLoadAsync(exePath, primaryHwnd, DockIconDecodePx).ContinueWith(t =>
        {
            var bmp = t.Status == TaskStatus.RanToCompletion ? t.Result : null;
            if (bmp is null || _disposed) return;

            _ = Dispatcher.BeginInvoke(() =>
            {
                if (_disposed || tile.IsExiting) return;
                _ = gen;
                tile.SetIconImage(bmp, _currentIconSize);
            });
        }, TaskScheduler.Default);
    }

    private static Border MakeFallbackGlyph(string name, int iconSize)
    {
        var letter = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(name) ? "•" : name[..1].ToUpperInvariant(),
            FontSize = Math.Max(13, iconSize * 0.42),
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        letter.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
        letter.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        var badge = new Border
        {
            Width = iconSize - 4,
            Height = iconSize - 4,
            CornerRadius = new CornerRadius(Math.Round((iconSize - 4) * 0.28)),
            Child = letter
        };
        badge.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");
        return badge;
    }

    private void UpdateTileIndicator(DockTileVisual tile, DockAppInfo app, bool showIndicators, bool animate)
    {
        if (tile.IsLauncher) return;

        bool multi = showIndicators && app.IsRunning && app.WindowHandles.Count > 1;
        bool attention = app.IsDemandingAttention && !app.IsFocused;
        var nextState = (showIndicators, app.IsRunning, app.IsFocused, app.IsRunningOnOtherWorkspace, multi, attention);
        if (tile.LastIndicatorState == nextState)
            return;
        tile.LastIndicatorState = nextState;

        if (!showIndicators && !attention)
        {
            tile.IndicatorPrimary.Opacity = 0;
            tile.IndicatorSecondary.Visibility = Visibility.Collapsed;
            return;
        }

        double targetW = attention ? 12.0 : app.IsFocused ? 14.0 : app.IsRunningOnOtherWorkspace ? 5.0 : 4.8;
        tile.IndicatorPrimary.Height = attention ? 4.0 : app.IsRunningOnOtherWorkspace ? 5.0 : 3.2;
        tile.IndicatorPrimary.CornerRadius = new CornerRadius(attention ? 2.0 : app.IsRunningOnOtherWorkspace ? 2.5 : 1.6);
        tile.IndicatorPrimary.BorderThickness = new Thickness(app.IsRunningOnOtherWorkspace && !attention ? 1.15 : 0);
        tile.IndicatorPrimary.Opacity = attention ? 1.0 : app.IsRunning ? 1.0 : app.IsRunningOnOtherWorkspace ? 0.72 : 0.0;

        if (attention)
        {
            tile.IndicatorPrimary.SetResourceReference(Border.BackgroundProperty, "StateWarningBrush");
        }
        else if (app.IsRunningOnOtherWorkspace)
        {
            tile.IndicatorPrimary.Background = Brushes.Transparent;
            tile.IndicatorPrimary.SetResourceReference(Border.BorderBrushProperty, "TextSecondaryBrush");
        }
        else
        {
            tile.IndicatorPrimary.SetResourceReference(Border.BackgroundProperty, app.IsFocused ? "AccentBrush" : "TextSecondaryBrush");
        }

        tile.IndicatorSecondary.Visibility = multi && !attention ? Visibility.Visible : Visibility.Collapsed;
        if (multi && !attention)
            tile.IndicatorSecondary.SetResourceReference(Border.BackgroundProperty, app.IsFocused ? "AccentBrush" : "TextMutedBrush");

        if (!animate || IsReducedMotionActive)
        {
            tile.IndicatorWidthSpring.SnapTo(targetW);
            tile.IndicatorPrimary.Width = targetW;
            tile.LastAppliedIndWidth = targetW;
        }
        else
        {
            tile.IndicatorWidthSpring.SetTarget(targetW, SpringConfig.SelectionGlide);
            EnsureRenderLoop();
        }
    }

    private void ShowOrGlideTooltip(DockTileVisual tile)
    {
        _tooltipName.Text = tile.Label;
        if (!string.IsNullOrWhiteSpace(tile.Badge))
        {
            _tooltipBadgeText.Text = tile.Badge;
            _tooltipBadge.Visibility = Visibility.Visible;
        }
        else
        {
            _tooltipBadge.Visibility = Visibility.Collapsed;
        }

        double tipX = ComputeTooltipX(tile.CenterXSpring.Value, tile.CachedTooltipWidth);
        double tipY = ComputeTooltipY(tile);

        if (!_isTooltipShown)
        {
            _isTooltipShown = true;
            _tooltipXSpring.SnapTo(tipX);
            _tooltipYSpring.SnapTo(tipY);
            _tooltipOpacitySpring.SetTarget(1.0, SpringConfig.FlyoutOpen);
        }
        else
        {
            _tooltipXSpring.SetTarget(tipX, SpringConfig.DockGlide);
            _tooltipYSpring.SetTarget(tipY, SpringConfig.DockGlide);
            _tooltipOpacitySpring.SetTarget(1.0, SpringConfig.FlyoutOpen);
        }

        EnsureRenderLoop();
    }

    private double ComputeTooltipX(double tileCenterXFromCenter, double estimatedWidth)
    {
        double w = estimatedWidth > 20 ? estimatedWidth : 80.0;
        double desired = _hostCenterX + tileCenterXFromCenter - (w / 2.0);
        return Math.Clamp(desired, 8.0, Math.Max(8.0, Width - w - 8.0));
    }

    private double ComputeTooltipY(DockTileVisual tile)
    {
        // Float cleanly 12px above the hovered icon's magnified top edge!
        double magExtra = Math.Max(0.0, (_currentIconSize * (tile.ScaleSpring.Target - 1.0)) + (-tile.LiftYSpring.Target));
        return -(_capsuleHeight + 12.0 + magExtra);
    }

    private double EstimateTooltipWidth(string name, string? badge)
    {
        double dpi = 1.0;
        try { dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip; } catch { }

        var ft = new FormattedText(
            name ?? string.Empty,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface(_tooltipName.FontFamily, FontStyles.Normal, FontWeights.Medium, FontStretches.Normal),
            _tooltipName.FontSize,
            Brushes.White,
            dpi);

        double w = ft.Width + 24.0;
        if (!string.IsNullOrWhiteSpace(badge))
        {
            var bt = new FormattedText(
                badge,
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                new Typeface(_tooltipBadgeText.FontFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
                _tooltipBadgeText.FontSize,
                Brushes.White,
                dpi);
            w += bt.Width + 16.0;
        }

        return Math.Clamp(Math.Ceiling(w), 48.0, 290.0);
    }

    private void HideTooltipSmoothly()
    {
        if (!_isTooltipShown) return;
        _isTooltipShown = false;
        _tooltipOpacitySpring.SetTarget(0.0, SpringConfig.FlyoutClose);
        EnsureRenderLoop();
    }

    private void HideTooltipImmediate()
    {
        _isTooltipShown = false;
        _tooltipOpacitySpring.SnapTo(0.0);
        _tooltipRoot.Opacity = 0.0;
    }

    private void EvaluateVisibility()
    {
        if (_isFullscreenHidden || !_settingsStore.Current.Dock.Enabled || !HasVisibleTiles())
            return;

        var mode = _settingsStore.Current.Dock.VisibilityMode;
        if (mode == DockVisibilityMode.AlwaysVisible)
        {
            UpdateDockSlide(show: true);
            return;
        }

        // Never hide while interacting, dragging, or showing context menu — pause timer until interaction ends
        if (_isPointerOverDock || _draggedTile is not null || _activeContextMenu is not null)
        {
            UpdateDockSlide(show: true);
            SyncDodgeTimerState();
            return;
        }

        var mon = _cachedPrimaryMonitor ??= WindowEffectsBridge.Current?.GetPrimaryMonitor();
        double dpiScale = mon is not null ? Math.Max(0.5, mon.DpiScale) : 1.0;
        double monLeftPx = mon is not null ? mon.BoundsPx.Left : 0;
        double monWidthPx = mon is not null ? mon.BoundsPx.Width : SystemParameters.PrimaryScreenWidth * dpiScale;
        double monBottomPx = mon is not null ? mon.BoundsPx.Bottom : SystemParameters.PrimaryScreenHeight * dpiScale;

        double capsuleWpx = _capsuleWidthSpring.Value * dpiScale;
        double dockCenterPx = monLeftPx + (monWidthPx / 2.0);
        double dockLeftPx = dockCenterPx - (capsuleWpx / 2.0);
        double dockRightPx = dockCenterPx + (capsuleWpx / 2.0);

        bool hasCursor = _runningApps.TryGetCursorPositionPx(out int curX, out int curY);
        double distFromBottomPx = hasCursor ? (monBottomPx - curY) : 9999;

        // Adaptive polling: responsive 32ms near bottom edge, gentle 220ms far away
        SetDodgeTimerFast(distFromBottomPx < 140 * dpiScale || (_isDodgedHidden && distFromBottomPx < 90 * dpiScale));

        long nowMs = Environment.TickCount64;
        if (_isDodgedHidden)
        {
            // Reveal instantly when pointer hits bottom 4px within the dock's horizontal zone (+ generous wings)
            double wingPx = 150.0 * dpiScale;
            bool atTriggerEdge = hasCursor &&
                                 distFromBottomPx <= Math.Max(4.0, 4.0 * dpiScale) &&
                                 distFromBottomPx >= -2.0 &&
                                 curX >= dockLeftPx - wingPx &&
                                 curX <= dockRightPx + wingPx;

            if (atTriggerEdge)
            {
                _lastRevealTriggerTickMs = nowMs;
                UpdateDockSlide(show: true);
                return;
            }
        }
        else
        {
            // Keep visible while cursor is inside generous keep-alive zone above dock or within grace window
            double keepAliveHeightPx = (_capsuleHeight + _currentBottomMargin + 56.0) * dpiScale;
            bool inKeepAliveZone = hasCursor &&
                                   distFromBottomPx <= keepAliveHeightPx &&
                                   distFromBottomPx >= -2.0 &&
                                   curX >= dockLeftPx - (36.0 * dpiScale) &&
                                   curX <= dockRightPx + (36.0 * dpiScale);

            bool inGraceWindow = (nowMs - _lastPointerActiveTickMs) < 380 ||
                                 (nowMs - _lastRevealTriggerTickMs) < 620;

            if (inKeepAliveZone || inGraceWindow)
            {
                UpdateDockSlide(show: true);
                return;
            }
        }

        if (mode == DockVisibilityMode.AlwaysAutoHide)
        {
            UpdateDockSlide(show: false);
            return;
        }

        // Smart Dodge: geometry-aware horizontal + vertical overlap check!
        int dockBandPx = (int)Math.Round((_capsuleHeight + _currentBottomMargin + 6.0) * dpiScale);
        bool overlapping = _runningApps.IsActiveWindowOverlappingBottomZone(dockBandPx, dockLeftPx, dockRightPx);
        UpdateDockSlide(show: !overlapping);
    }

    private void SetDodgeTimerFast(bool fast)
    {
        var desired = TimeSpan.FromMilliseconds(fast ? 32 : 220);
        if (_dodgeTimer.Interval != desired)
            _dodgeTimer.Interval = desired;
    }

    private void UpdateDockSlide(bool show)
    {
        bool shouldHide = !show;
        if (shouldHide == _isDodgedHidden)
            return;

        _isDodgedHidden = shouldHide;

        if (shouldHide)
        {
            DismissContextMenu();
            RelaxHover();
            _interactionOverlay.IsHitTestVisible = false;
        }
        else
        {
            _interactionOverlay.IsHitTestVisible = true;
            if (!IsVisible)
            {
                RepositionCentered();
                Show();
            }
        }

        _visibilitySpring.SetTarget(show ? 1.0 : 0.0, SpringConfig.DockSlide);
        EnsureRenderLoop();
    }

    private void ApplySlideProgress(double p)
    {
        double clamped = Math.Clamp(p, 0.0, 1.02);
        _assemblySlide.Y = _hiddenSlideDistance * (1.0 - clamped);
        _dockAssembly.Opacity = Math.Clamp(clamped, 0.0, 1.0);
    }

    public void RepositionCentered()
    {
        var mon = WindowEffectsBridge.Current?.GetPrimaryMonitor();
        _cachedPrimaryMonitor = mon;
        double scale = mon is not null ? Math.Max(0.5, mon.DpiScale) : 1.0;
        double screenLeft = mon is not null ? mon.BoundsPx.Left / scale : 0;
        double screenWidth = mon is not null ? mon.BoundsPx.Width / scale : SystemParameters.PrimaryScreenWidth;
        double screenBottom = mon is not null ? mon.BoundsPx.Bottom / scale : SystemParameters.PrimaryScreenHeight;

        double w = Width > 0 && !double.IsNaN(Width) ? Width : 400;
        double h = Height > 0 && !double.IsNaN(Height) ? Height : 160;

        Left = Math.Round(screenLeft + ((screenWidth - w) / 2.0));
        Top = Math.Round(screenBottom - h);
    }

    private static string BuildTileKey(DockAppInfo app) =>
        app.IsPinned ? $"pin:{app.Id}" : $"run:{app.Id}";

    private static string? FormatTileBadge(DockAppInfo app)
    {
        if (app.IsRunningOnOtherWorkspace && app.OtherWorkspaceIndex is int ws)
            return $"W{ws}";
        if (app.IsRunning && app.WindowHandles.Count > 1)
            return $"{app.WindowHandles.Count}";
        return null;
    }

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _dodgeTimer.Stop();
        _previewOpenTimer.Stop();
        _previewCloseTimer.Stop();
        DetachRenderLoop();
        _previewPopup?.Dispose();
        _previewPopup = null;
        DismissContextMenu();
        _runningApps.AppsChanged -= OnAppsChanged;
        _settingsStore.SettingsChanged -= OnSettingsChanged;
        AdaptiveThemeManager.ThemeApplied -= OnThemeApplied;

        if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
        {
            try
            {
                Dispatcher.Invoke(() =>
                {
                    if (IsLoaded) Close();
                });
            }
            catch { }
        }
    }

    private sealed class DockSlotEntry
    {
        public DockTileVisual? Tile { get; }
        public DockSeparatorVisual? Separator { get; }
        public DampedSpring CenterXSpring => Tile is not null ? Tile.CenterXSpring : Separator!.CenterXSpring;
        public bool HasInitialPosition
        {
            get => Tile is not null ? Tile.HasInitialPosition : Separator!.HasInitialPosition;
            set
            {
                if (Tile is not null) Tile.HasInitialPosition = value;
                else Separator!.HasInitialPosition = value;
            }
        }

        public DockSlotEntry(DockTileVisual tile) => Tile = tile;
        public DockSlotEntry(DockSeparatorVisual sep) => Separator = sep;
    }

    private sealed class DockSeparatorVisual(Grid root, Border line, TranslateTransform translate, DampedSpring centerXSpring)
    {
        public Grid Root { get; } = root;
        public Border Line { get; } = line;
        public TranslateTransform Translate { get; } = translate;
        public DampedSpring CenterXSpring { get; } = centerXSpring;
        public bool HasInitialPosition { get; set; }

        public void ApplySizing(int iconSize, double capsuleHeight, double bottomPadding)
        {
            Root.Height = capsuleHeight;
            Line.Height = Math.Round(iconSize * 0.56);
            Line.Margin = new Thickness(0, 0, 0, bottomPadding + 10 + Math.Round(iconSize * 0.16));
        }
    }

    private sealed class DockTileVisual
    {
        public string TileKey { get; }
        public Grid Root { get; }
        public Grid IconSlot { get; }
        public Ellipse ContactShadow { get; }
        public ScaleTransform ContactShadowScale { get; }
        public Border IndicatorPrimary { get; }
        public Border IndicatorSecondary { get; }
        public TranslateTransform SlotTranslate { get; }
        public ScaleTransform IconScale { get; }
        public TranslateTransform IconTranslate { get; }

        public DampedSpring CenterXSpring { get; } = new(0.0, SpringConfig.DockReflow);
        public DampedSpring ScaleSpring { get; } = new(1.0, SpringConfig.DockWave);
        public DampedSpring LiftYSpring { get; } = new(0.0, SpringConfig.DockWave);
        public DampedSpring PressSpring { get; } = new(1.0, PressUpSpring);
        public DampedSpring PresenceSpring { get; } = new(1.0, PresenceSpringConfig);
        public DampedSpring IndicatorWidthSpring { get; }

        public DockAppInfo App { get; set; }
        public string Label { get; set; }
        public string? Badge { get; set; }
        public bool IsLauncher { get; }
        public bool IsExiting { get; set; }
        public bool HasInitialPosition { get; set; }
        public bool HasResolvedIcon { get; private set; }
        public double LastRestCenterX { get; set; }
        public double CachedTooltipWidth { get; set; } = 72.0;
        public double LastAppliedIndWidth { get; set; }
        public (bool Show, bool IsRunning, bool IsFocused, bool IsOtherWs, bool Multi, bool Attention)? LastIndicatorState { get; set; }

        // Launch bounce state
        public bool IsBouncing { get; set; }
        public double BounceStartSec { get; private set; }

        private Image? _iconImage;

        public DockTileVisual(
            string tileKey,
            Grid root,
            Grid iconSlot,
            Ellipse contactShadow,
            ScaleTransform contactShadowScale,
            Border indicatorPrimary,
            Border indicatorSecondary,
            TranslateTransform slotTranslate,
            ScaleTransform iconScale,
            TranslateTransform iconTranslate,
            DockAppInfo app,
            string label,
            string? badge,
            bool isLauncher,
            double initialIndWidth)
        {
            TileKey = tileKey;
            Root = root;
            IconSlot = iconSlot;
            ContactShadow = contactShadow;
            ContactShadowScale = contactShadowScale;
            IndicatorPrimary = indicatorPrimary;
            IndicatorSecondary = indicatorSecondary;
            SlotTranslate = slotTranslate;
            IconScale = iconScale;
            IconTranslate = iconTranslate;
            App = app;
            Label = label;
            Badge = badge;
            IsLauncher = isLauncher;
            LastAppliedIndWidth = initialIndWidth;
            IndicatorWidthSpring = new DampedSpring(initialIndWidth, SpringConfig.SelectionGlide);
        }

        public void SetIconImage(BitmapSource bmp, int iconSize)
        {
            HasResolvedIcon = true;
            if (_iconImage is null)
            {
                _iconImage = new Image
                {
                    Source = bmp,
                    Width = iconSize - 2,
                    Height = iconSize - 2,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                RenderOptions.SetBitmapScalingMode(_iconImage, BitmapScalingMode.HighQuality);
                IconSlot.Children.Clear();
                IconSlot.Children.Add(_iconImage);
            }
            else
            {
                _iconImage.Source = bmp;
                _iconImage.Width = iconSize - 2;
                _iconImage.Height = iconSize - 2;
            }
        }

        public void ApplySizing(int iconSize, double tilePitch, double tileHeight)
        {
            Root.Width = tilePitch;
            Root.Height = tileHeight;
            IconSlot.Width = iconSize;
            IconSlot.Height = iconSize;
            ContactShadow.Width = Math.Round(iconSize * 0.68);
            if (_iconImage is not null)
            {
                _iconImage.Width = iconSize - 2;
                _iconImage.Height = iconSize - 2;
            }
            else if (IsLauncher && IconSlot.Children.Count > 0 && IconSlot.Children[0] is Border b)
            {
                b.Width = iconSize - 2;
                b.Height = iconSize - 2;
                b.CornerRadius = new CornerRadius(Math.Round((iconSize - 2) * 0.28));
                b.Child = CoveIcons.Create(CoveIcons.Search, Math.Max(15, iconSize * 0.44), "TextPrimaryBrush", strokeThickness: 1.8);
            }
        }

        public void StartLaunchBounce(double nowSec)
        {
            IsBouncing = true;
            BounceStartSec = nowSec;
        }

        public void StopLaunchBounceSoon()
        {
            // Allow current hop to complete gracefully instead of snapping mid-air
        }
    }
}
