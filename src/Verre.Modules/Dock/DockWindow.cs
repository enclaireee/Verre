using System.Collections.Concurrent;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Verre.Core.Config;
using Verre.Core.Contracts;
using Verre.Core.Physics;
using Verre.DesignSystem.Controls;
using Verre.DesignSystem.Motion;

namespace Verre.Modules.Dock;

/// <summary>
/// Buttery-smooth, zero-DWM-lag GPU-composited Bottom Dock replacing the native Windows 11 taskbar.
/// Renders inside a single fixed transparent HWND with zero SetWindowPos animation calls,
/// zero clipped magnified icons, an in-window gliding glass tooltip pill, a liquid gliding hover halo,
/// customizable capsule / docked / minimal-icon styles, and silky VSync-paced spring physics.
/// </summary>
public sealed class DockWindow : Window, IShellModule
{
    private const double SideRoom = 34;          // Space for elevation shadow & tooltip overhang
    private const double TopOverlayRoom = 74;    // Headroom for magnified icons (up to 1.45x) + tooltip pill
    private const double SeparatorWidth = 13;    // Hairline divider spacing between sections

    private readonly ISettingsStore _settingsStore;
    private readonly IRunningAppsService _runningApps;
    private readonly IIconProvider _iconProvider;
    private readonly IShellLogger _logger;

    private readonly ConcurrentDictionary<string, BitmapSource?> _iconCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SpringHost _springHost = new();
    private readonly DampedSpring _visibilitySpring = new(1.0, SpringConfig.DockSlide);
    private readonly DampedSpring _haloXSpring = new(0.0, SpringConfig.DockGlide);
    private readonly DampedSpring _haloOpacitySpring = new(0.0, SpringConfig.FlyoutOpen);
    private readonly DampedSpring _tooltipXSpring = new(0.0, SpringConfig.DockGlide);
    private readonly DampedSpring _tooltipOpacitySpring = new(0.0, SpringConfig.FlyoutOpen);

    // Pre-allocated delegate callbacks (zero GC allocations during mouse sweeps)
    private readonly Action<double> _applySlideDelegate;
    private readonly Action<double> _applyHaloXDelegate;
    private readonly Action<double> _applyHaloOpacityDelegate;
    private readonly Action<double> _applyTooltipXDelegate;
    private readonly Action<double> _applyTooltipOpacityDelegate;

    // Scene graph layers
    private readonly Grid _rootHost;
    private readonly Grid _dockAssembly;
    private readonly TranslateTransform _assemblySlide = new(0, 0);
    private readonly Border _shadowLayer;
    private readonly Border _glassBase;
    private readonly Border _glassGrain;
    private readonly Border _glassSheen;
    private readonly Border _topCatchLine;
    private readonly Border _rimBorder;
    private readonly Canvas _hoverHaloLayer;
    private readonly Border _hoverHalo;
    private readonly TranslateTransform _haloTranslate = new(0, 0);
    private readonly StackPanel _iconStrip;
    private readonly Grid _capsuleBody;

    // In-window gliding glass tooltip pill (zero second HWND!)
    private readonly Border _tooltipPill;
    private readonly TextBlock _tooltipName;
    private readonly Border _tooltipBadge;
    private readonly TextBlock _tooltipBadgeText;
    private readonly TranslateTransform _tooltipTranslate = new(0, 0);
    private readonly ScaleTransform _tooltipScale = new(0.95, 0.95);

    private readonly List<DockTileState> _tiles = new();
    private readonly DispatcherTimer _dodgeTimer;
    private readonly DispatcherTimer _hideCleanupTimer;

    private Action? _openSpotlightAction;
    private bool _isFullscreenHidden;
    private bool _isDodgedHidden;
    private bool _isPointerOverDock;
    private bool _isTooltipShown;
    private volatile bool _disposed;
    private long _rebuildGeneration;
    private long _lastPointerOverTickMs;
    private int _hoveredTileIndex = -1;
    private int _currentIconSize = 38;
    private int _currentItemSpacing = 8;
    private string _lastStructureSignature = string.Empty;
    private string _lastStateSignature = string.Empty;
    private double _capsuleWidth;
    private double _capsuleHeight;
    private double _hiddenSlideDistance;
    private double _horizontalPadding = 12;
    private double _topPadding = 8;
    private double _bottomPadding = 7;

    public string Id => "bottom-dock";
    public string DisplayName => "Fluid Floating Dock";

    public DockWindow(
        ISettingsStore settingsStore,
        IRunningAppsService runningApps,
        IIconProvider iconProvider,
        IShellLogger logger)
    {
        _settingsStore = settingsStore;
        _runningApps = runningApps;
        _iconProvider = iconProvider;
        _logger = logger;

        _applySlideDelegate = ApplySlideProgress;
        _applyHaloXDelegate = x => _haloTranslate.X = x;
        _applyHaloOpacityDelegate = o => { if (_hoverHalo is not null) _hoverHalo.Opacity = Math.Clamp(o, 0, 1); };
        _applyTooltipXDelegate = x => _tooltipTranslate.X = x;
        _applyTooltipOpacityDelegate = ApplyTooltipOpacity;

        // Fixed transparent layered host window -> ZERO DWM Acrylic SetWindowPos lag!
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        UseLayoutRounding = true;

        // 1. Static cached shadow layer (pure rounded rect, zero children -> 1 GPU quad draw!)
        _shadowLayer = new Border
        {
            IsHitTestVisible = false,
            SnapsToDevicePixels = false,
            CacheMode = new BitmapCache(),
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                Direction = 270,
                ShadowDepth = 7,
                BlurRadius = 24,
                Opacity = 0.42
            }
        };
        _shadowLayer.SetResourceReference(Border.BackgroundProperty, "GlassCapsuleFill");

        // 2. Optical glass fill layer
        _glassBase = new Border
        {
            IsHitTestVisible = false,
            SnapsToDevicePixels = false
        };
        _glassBase.SetResourceReference(Border.BackgroundProperty, "GlassCapsuleFill");

        // 3. Subtle frosted optical micro-grain texture (frozen ImageBrush, 0% CPU)
        _glassGrain = new Border
        {
            IsHitTestVisible = false,
            Background = GlassNoiseBrush.GetForTheme(AdaptiveThemeManager.IsCurrentlyLight)
        };

        // 4. Soft top-down optical sheen
        _glassSheen = new Border
        {
            IsHitTestVisible = false
        };
        _glassSheen.SetResourceReference(Border.BackgroundProperty, "OverlaySheenBrush");

        // 5. Crisp 1px top catch-light reflection
        _topCatchLine = new Border
        {
            Height = 1,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(16, 0.5, 16, 0),
            IsHitTestVisible = false
        };
        _topCatchLine.SetResourceReference(Border.BackgroundProperty, "SpecularTopCatchBrush");

        // 6. Crisp 1px directional specular rim
        _rimBorder = new Border
        {
            BorderThickness = new Thickness(1),
            IsHitTestVisible = false
        };
        _rimBorder.SetResourceReference(Border.BorderBrushProperty, "SpecularRimBrush");

        // 7. Single liquid gliding hover halo pill inside the dock
        _hoverHalo = new Border
        {
            Opacity = 0,
            IsHitTestVisible = false,
            RenderTransform = _haloTranslate
        };
        _hoverHalo.SetResourceReference(Border.BackgroundProperty, "HoverPillFill");

        _hoverHaloLayer = new Canvas
        {
            IsHitTestVisible = false,
            ClipToBounds = false
        };
        _hoverHaloLayer.Children.Add(_hoverHalo);

        // 8. Unclipped icon strip (icons smoothly magnify ABOVE the glass capsule!)
        _iconStrip = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Center,
            ClipToBounds = false
        };

        // Assemble capsule body (notice zero ClipToBounds on icon strip!)
        _capsuleBody = new Grid
        {
            Background = null, // Empty transparent pixels pass clicks through
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            ClipToBounds = false
        };
        _capsuleBody.Children.Add(_shadowLayer);
        _capsuleBody.Children.Add(_glassBase);
        _capsuleBody.Children.Add(_glassGrain);
        _capsuleBody.Children.Add(_glassSheen);
        _capsuleBody.Children.Add(_topCatchLine);
        _capsuleBody.Children.Add(_rimBorder);
        _capsuleBody.Children.Add(_hoverHaloLayer);
        _capsuleBody.Children.Add(_iconStrip);

        _capsuleBody.MouseEnter += (_, _) =>
        {
            _isPointerOverDock = true;
            _lastPointerOverTickMs = Environment.TickCount64;
            UpdateDockSlide(show: true);
        };

        _capsuleBody.PreviewMouseMove += (_, e) =>
        {
            _isPointerOverDock = true;
            _lastPointerOverTickMs = Environment.TickCount64;
            UpdateContinuousWave(e.GetPosition(_iconStrip).X);
        };

        _capsuleBody.MouseLeave += (_, _) =>
        {
            _isPointerOverDock = false;
            _lastPointerOverTickMs = Environment.TickCount64;
            ClearHoverWave();
        };

        // 9. In-window gliding glass tooltip pill (zero second HWND, pure GPU transform!)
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

        var tooltipTg = new TransformGroup();
        tooltipTg.Children.Add(_tooltipScale);
        tooltipTg.Children.Add(_tooltipTranslate);

        _tooltipPill = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 4.5, 10, 4.5),
            Opacity = 0,
            IsHitTestVisible = false,
            RenderTransform = tooltipTg,
            RenderTransformOrigin = new Point(0.5, 1.0),
            Child = tooltipContent,
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                Direction = 270,
                ShadowDepth = 3,
                BlurRadius = 12,
                Opacity = 0.34
            }
        };
        _tooltipPill.SetResourceReference(Border.BackgroundProperty, "GlassFlyoutFill");
        _tooltipPill.SetResourceReference(Border.BorderBrushProperty, "SpecularRimBrush");

        // Assembly moves as one unit via pure GPU TranslateTransform (NO SetWindowPos!)
        _dockAssembly = new Grid
        {
            Background = null,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            RenderTransform = _assemblySlide,
            ClipToBounds = false
        };
        _dockAssembly.Children.Add(_capsuleBody);
        _dockAssembly.Children.Add(_tooltipPill);

        _rootHost = new Grid
        {
            Background = null, // CRITICAL: null keeps empty space 100% click-through!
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

        _dodgeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(110) };
        _dodgeTimer.Tick += (_, _) => EvaluateVisibility();

        _hideCleanupTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _hideCleanupTimer.Tick += (_, _) =>
        {
            _hideCleanupTimer.Stop();
            if (_isDodgedHidden && IsVisible)
                _capsuleBody.IsHitTestVisible = false;
        };

        _runningApps.AppsChanged += OnAppsChanged;
        _settingsStore.SettingsChanged += OnSettingsChanged;
    }

    public void SetLauncherAction(Action? openSpotlight)
    {
        _openSpotlightAction = openSpotlight;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Dispatcher.Invoke(() =>
        {
            _springHost.RespectReduceMotion = _settingsStore.Current.Theme.RespectReduceMotion;
            RefreshDockItems(forceRebuild: true);

            if (_settingsStore.Current.Dock.Enabled && _tiles.Count > 0)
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

            if (!_settingsStore.Current.Dock.Enabled || _tiles.Count == 0)
            {
                _dodgeTimer.Stop();
                HideTooltipImmediate();
                Hide();
                return;
            }

            if (hidden)
            {
                _dodgeTimer.Stop();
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

    private void OnAppsChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (!_disposed)
                RefreshDockItems(forceRebuild: false);
        });
    }

    private void OnSettingsChanged(object? sender, ShellSettings settings)
    {
        if (_disposed) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            _springHost.RespectReduceMotion = settings.Theme.RespectReduceMotion;

            if (!settings.Dock.Enabled || _isFullscreenHidden)
            {
                _dodgeTimer.Stop();
                HideTooltipImmediate();
                Hide();
                return;
            }

            ApplyDockVisualStyle(settings.Dock);
            RefreshDockItems(forceRebuild: false);

            if (_tiles.Count == 0)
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
        bool shouldPoll = !_disposed &&
                          !_isFullscreenHidden &&
                          dock.Enabled &&
                          _tiles.Count > 0 &&
                          dock.VisibilityMode != DockVisibilityMode.AlwaysVisible;

        if (shouldPoll)
        {
            if (!_dodgeTimer.IsEnabled)
                _dodgeTimer.Start();
        }
        else
        {
            if (_dodgeTimer.IsEnabled)
                _dodgeTimer.Stop();
            if (!_disposed && !_isFullscreenHidden && dock.Enabled && _tiles.Count > 0)
                UpdateDockSlide(show: true);
        }
    }

    private void ApplyDockVisualStyle(DockSettings dock)
    {
        bool light = AdaptiveThemeManager.IsCurrentlyLight;
        double cr = Math.Clamp(dock.CornerRadiusPx, 6, 28);
        bool showBorder = dock.ShowBorder;

        _glassGrain.Background = GlassNoiseBrush.GetForTheme(light);

        switch (dock.Style)
        {
            case DockVisualStyle.DockedGlass:
                var dockedCr = new CornerRadius(Math.Min(cr, 18), Math.Min(cr, 18), 0, 0);
                _shadowLayer.Visibility = Visibility.Visible;
                _shadowLayer.CornerRadius = dockedCr;
                _glassBase.Visibility = Visibility.Visible;
                _glassBase.CornerRadius = dockedCr;
                _glassGrain.Visibility = Visibility.Visible;
                _glassGrain.CornerRadius = dockedCr;
                _glassSheen.Visibility = Visibility.Visible;
                _glassSheen.CornerRadius = dockedCr;
                _topCatchLine.Visibility = showBorder ? Visibility.Visible : Visibility.Collapsed;
                _rimBorder.Visibility = showBorder ? Visibility.Visible : Visibility.Collapsed;
                _rimBorder.CornerRadius = dockedCr;
                _rimBorder.BorderThickness = new Thickness(1, 1, 1, 0);
                break;

            case DockVisualStyle.MinimalIcons:
                _shadowLayer.Visibility = Visibility.Collapsed;
                _glassBase.Visibility = Visibility.Collapsed;
                _glassGrain.Visibility = Visibility.Collapsed;
                _glassSheen.Visibility = Visibility.Collapsed;
                _topCatchLine.Visibility = Visibility.Collapsed;
                _rimBorder.Visibility = Visibility.Collapsed;
                break;

            default: // FloatingCapsule
                var pillCr = new CornerRadius(cr);
                _shadowLayer.Visibility = Visibility.Visible;
                _shadowLayer.CornerRadius = pillCr;
                _glassBase.Visibility = Visibility.Visible;
                _glassBase.CornerRadius = pillCr;
                _glassGrain.Visibility = Visibility.Visible;
                _glassGrain.CornerRadius = pillCr;
                _glassSheen.Visibility = Visibility.Visible;
                _glassSheen.CornerRadius = pillCr;
                _topCatchLine.Visibility = showBorder ? Visibility.Visible : Visibility.Collapsed;
                _topCatchLine.Margin = new Thickness(Math.Max(14, cr * 0.9), 0.5, Math.Max(14, cr * 0.9), 0);
                _rimBorder.Visibility = showBorder ? Visibility.Visible : Visibility.Collapsed;
                _rimBorder.CornerRadius = pillCr;
                _rimBorder.BorderThickness = new Thickness(1);
                break;
        }
    }

    private void RefreshDockItems(bool forceRebuild)
    {
        var dockSettings = _settingsStore.Current.Dock;
        var items = _runningApps.GetDockItems(dockSettings.PinnedApps);

        var mon = WindowEffectsBridge.Current?.GetPrimaryMonitor();
        double scale = mon is not null ? Math.Max(0.5, mon.DpiScale) : 1.0;
        double screenWidthDip = mon is not null ? mon.BoundsPx.Width / scale : SystemParameters.PrimaryScreenWidth;

        int rawIconSize = Math.Clamp(dockSettings.IconSizePx, 28, 56);
        int rawSpacing = Math.Clamp(dockSettings.ItemSpacingPx, 4, 18);
        bool showLauncher = dockSettings.ShowLauncherButton && _openSpotlightAction is not null;

        // Auto-fit gracefully on narrower screens so the dock never clips off the edges
        int slotCount = items.Count + (showLauncher ? 1 : 0);
        double maxUsable = Math.Max(320, screenWidthDip - 64);
        int iconSize = rawIconSize;
        int spacing = rawSpacing;
        if (slotCount > 0 && slotCount * (iconSize + spacing) + 40 > maxUsable)
        {
            double targetPitch = (maxUsable - 40) / slotCount;
            spacing = Math.Clamp((int)Math.Floor(targetPitch * 0.16), 3, rawSpacing);
            iconSize = Math.Clamp((int)Math.Floor(targetPitch - spacing), 26, rawIconSize);
        }

        string styleSig = $"{dockSettings.Style}|{dockSettings.CornerRadiusPx}|{dockSettings.BottomMarginPx}|{dockSettings.ShowBorder}|{dockSettings.ShowRunningIndicators}|{dockSettings.ShowTooltips}|{dockSettings.EnableHoverMagnification}|{dockSettings.MagnificationStrength:F2}|{showLauncher}|{iconSize}|{spacing}";
        string stateSig = $"{styleSig}|" + string.Join("|", items.Select(i =>
            $"{i.Id}:{i.IsPinned}:{i.IsRunning}:{i.IsFocused}:{i.IsRunningOnOtherWorkspace}:{i.OtherWorkspaceIndex}:{i.WindowHandles.Count}"));

        if (!forceRebuild && string.Equals(stateSig, _lastStateSignature, StringComparison.Ordinal))
            return;

        string structureSig = $"{styleSig}|" + string.Join("|", items.Select(i => $"{i.Id}:{i.IsPinned}"));
        _lastStateSignature = stateSig;

        // Fast path: identical structure -> update indicators & focus IN PLACE (zero flicker, zero interrupted hover!)
        if (!forceRebuild &&
            string.Equals(structureSig, _lastStructureSignature, StringComparison.Ordinal))
        {
            int offset = showLauncher ? 1 : 0;
            if (_tiles.Count == items.Count + offset)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    var tile = _tiles[i + offset];
                    var app = items[i];
                    tile.App = app;
                    tile.Label = app.Name;
                    tile.Badge = FormatTileBadge(app);
                    UpdateTileIndicator(tile, app, dockSettings.ShowRunningIndicators, animate: true);
                    tile.Host.ContextMenu = BuildContextMenu(app);

                    if (_hoveredTileIndex == tile.Index && _isPointerOverDock)
                        UpdateTooltipText(tile.Label, tile.Badge);
                }
                return;
            }
        }

        // Cancel any in-flight springs on old tiles before detaching them
        foreach (var oldTile in _tiles)
        {
            _springHost.Cancel(oldTile.WaveSpring);
            _springHost.Cancel(oldTile.PressSpring);
            _springHost.Cancel(oldTile.IndicatorWidthSpring);
        }

        _rebuildGeneration++;
        _currentIconSize = iconSize;
        _currentItemSpacing = spacing;
        _lastStructureSignature = structureSig;
        _iconStrip.Children.Clear();
        _tiles.Clear();
        _hoveredTileIndex = -1;
        _hoverHalo.Opacity = 0;

        if (items.Count == 0 && !showLauncher)
        {
            HideTooltipImmediate();
            Hide();
            return;
        }

        _horizontalPadding = dockSettings.Style == DockVisualStyle.MinimalIcons ? 6 : 12;
        _topPadding = dockSettings.Style == DockVisualStyle.MinimalIcons ? 4 : 8;
        _bottomPadding = dockSettings.Style == DockVisualStyle.DockedGlass ? 9 : 7;

        double tilePitch = iconSize + spacing;
        double tileHeight = iconSize + 10;
        double cursorX = 0;
        int tileIdx = 0;

        // Optional clean Spotlight Launcher button on the left
        if (showLauncher)
        {
            var launcherTile = CreateLauncherTile(iconSize, tilePitch, tileHeight, tileIdx++, centerX: cursorX + (tilePitch / 2.0));
            _tiles.Add(launcherTile);
            _iconStrip.Children.Add(launcherTile.Host);
            cursorX += tilePitch;

            if (items.Count > 0)
            {
                _iconStrip.Children.Add(MakeSeparator(iconSize));
                cursorX += SeparatorWidth;
            }
        }

        bool hasPinned = items.Any(i => i.IsPinned);
        bool addedSeparator = false;

        for (int i = 0; i < items.Count; i++)
        {
            var app = items[i];
            if (hasPinned && !app.IsPinned && !addedSeparator)
            {
                addedSeparator = true;
                _iconStrip.Children.Add(MakeSeparator(iconSize));
                cursorX += SeparatorWidth;
            }

            var tile = CreateAppTile(app, iconSize, tilePitch, tileHeight, tileIdx++, centerX: cursorX + (tilePitch / 2.0), dockSettings.ShowRunningIndicators);
            _tiles.Add(tile);
            _iconStrip.Children.Add(tile.Host);
            cursorX += tilePitch;
        }

        // Compute exact concentric capsule size
        _capsuleWidth = Math.Ceiling(cursorX + (_horizontalPadding * 2));
        _capsuleHeight = Math.Ceiling(tileHeight + _topPadding + _bottomPadding);
        int bottomMargin = dockSettings.Style == DockVisualStyle.DockedGlass
            ? 0
            : Math.Clamp(dockSettings.BottomMarginPx, 0, 28);

        _iconStrip.Margin = new Thickness(_horizontalPadding, _topPadding, _horizontalPadding, _bottomPadding);
        _capsuleBody.Width = _capsuleWidth;
        _capsuleBody.Height = _capsuleHeight;

        _hoverHalo.Width = iconSize + 10;
        _hoverHalo.Height = iconSize + 8;
        _hoverHalo.CornerRadius = new CornerRadius(Math.Clamp(dockSettings.CornerRadiusPx * 0.62, 7, 14));
        Canvas.SetTop(_hoverHalo, _topPadding - 3);

        // Position tooltip base just above the capsule + magnification clearance
        _tooltipPill.Margin = new Thickness(0, 0, 0, _capsuleHeight + 22);

        ApplyDockVisualStyle(dockSettings);

        // Fixed transparent host bounds with headroom for magnified icons + tooltip + shadow
        Width = Math.Ceiling(_capsuleWidth + (SideRoom * 2));
        Height = Math.Ceiling(_capsuleHeight + TopOverlayRoom + bottomMargin);
        _dockAssembly.Margin = new Thickness(SideRoom, 0, SideRoom, bottomMargin);
        _hiddenSlideDistance = _capsuleHeight + bottomMargin + 16;

        if (!_isFullscreenHidden && dockSettings.Enabled)
        {
            if (!IsVisible) Show();
            RepositionCentered();
        }
    }

    private Border MakeSeparator(int iconSize)
    {
        var sep = new Border
        {
            Width = 1,
            Height = Math.Round(iconSize * 0.56),
            Margin = new Thickness(6, 0, 6, 4),
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.72,
            IsHitTestVisible = false
        };
        sep.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
        return sep;
    }

    private DockTileState CreateLauncherTile(int iconSize, double tilePitch, double tileHeight, int tileIndex, double centerX)
    {
        var outer = new Grid
        {
            Width = tilePitch,
            Height = tileHeight,
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            ClipToBounds = false
        };

        var waveScale = new ScaleTransform(1.0, 1.0);
        var pressScale = new ScaleTransform(1.0, 1.0);
        var translate = new TranslateTransform(0, 0);
        var tg = new TransformGroup();
        tg.Children.Add(pressScale);
        tg.Children.Add(waveScale);
        tg.Children.Add(translate);

        var glyph = new TextBlock
        {
            Text = "\uE721", // Crisp search icon
            FontSize = Math.Max(14, iconSize * 0.44),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        glyph.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcons");
        glyph.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        var badge = new Border
        {
            Width = iconSize - 2,
            Height = iconSize - 2,
            CornerRadius = new CornerRadius(Math.Round((iconSize - 2) * 0.28)),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 8),
            RenderTransform = tg,
            RenderTransformOrigin = new Point(0.5, 0.92),
            IsHitTestVisible = false,
            Child = glyph
        };
        badge.SetResourceReference(Border.BackgroundProperty, "AccentSoftFill");
        badge.SetResourceReference(Border.BorderBrushProperty, "AccentBorderBrush");

        var dummyIndicator = new Border { Visibility = Visibility.Collapsed, IsHitTestVisible = false };
        var dummyIndicator2 = new Border { Visibility = Visibility.Collapsed, IsHitTestVisible = false };

        outer.Children.Add(badge);

        var state = new DockTileState(
            tileIndex,
            centerX,
            outer,
            dummyIndicator,
            dummyIndicator2,
            waveScale,
            pressScale,
            translate,
            new DampedSpring(0.0, SpringConfig.DockWave),
            new DampedSpring(1.0, SpringConfig.DockLift),
            new DampedSpring(0.0, SpringConfig.SelectionGlide),
            app: new DockAppInfo("spotlight", "Search", string.Empty, null, true, false, false, Array.Empty<nint>()),
            label: "Search",
            badge: "Alt+Space",
            isLauncher: true);

        outer.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;
            _springHost.Animate(state.PressSpring, 0.86, state.ApplyPress, SpringConfig.SwitcherClose);
        };
        outer.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            _springHost.Animate(state.PressSpring, 1.0, state.ApplyPress, SpringConfig.DockLift);
            _openSpotlightAction?.Invoke();
        };
        outer.MouseLeave += (_, _) =>
        {
            if (Math.Abs(state.PressSpring.Target - 1.0) > 0.001)
                _springHost.Animate(state.PressSpring, 1.0, state.ApplyPress, SpringConfig.DockLift);
        };

        return state;
    }

    private DockTileState CreateAppTile(
        DockAppInfo app,
        int iconSize,
        double tilePitch,
        double tileHeight,
        int tileIndex,
        double centerX,
        bool showIndicators)
    {
        var outer = new Grid
        {
            Width = tilePitch,
            Height = tileHeight,
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            ClipToBounds = false
        };

        var waveScale = new ScaleTransform(1.0, 1.0);
        var pressScale = new ScaleTransform(1.0, 1.0);
        var translate = new TranslateTransform(0, 0);
        var tg = new TransformGroup();
        tg.Children.Add(pressScale);
        tg.Children.Add(waveScale);
        tg.Children.Add(translate);

        var iconSlot = new Grid
        {
            Width = iconSize,
            Height = iconSize,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 8),
            RenderTransform = tg,
            RenderTransformOrigin = new Point(0.5, 0.94), // Anchored cleanly on bottom baseline like macOS!
            IsHitTestVisible = false
        };

        PopulateTileIcon(iconSlot, app, iconSize);

        // Crisp running/focused indicator row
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

        outer.Children.Add(iconSlot);
        outer.Children.Add(indicatorsRow);

        var state = new DockTileState(
            tileIndex,
            centerX,
            outer,
            indicatorPrimary,
            indicatorSecondary,
            waveScale,
            pressScale,
            translate,
            new DampedSpring(0.0, SpringConfig.DockWave),
            new DampedSpring(1.0, SpringConfig.DockLift),
            new DampedSpring(app.IsFocused ? 14.0 : 4.8, SpringConfig.SelectionGlide),
            app,
            app.Name,
            FormatTileBadge(app),
            isLauncher: false);

        UpdateTileIndicator(state, app, showIndicators, animate: false);

        outer.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;
            _springHost.Animate(state.PressSpring, 0.86, state.ApplyPress, SpringConfig.SwitcherClose);
        };

        outer.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            _springHost.Animate(state.PressSpring, 1.0, state.ApplyPress, SpringConfig.DockLift);

            var currentApp = state.App;
            if (!currentApp.IsRunning && !currentApp.IsRunningOnOtherWorkspace)
            {
                // Playful crisp launch bounce that always settles cleanly back to 1.0x
                state.PressSpring.SnapTo(1.18);
                _springHost.Animate(state.PressSpring, 1.0, state.ApplyPress, SpringConfig.NotchOpen);
            }

            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
                _runningApps.LaunchNewInstance(currentApp);
            else
                _runningApps.ActivateOrLaunch(currentApp);
        };

        outer.MouseLeave += (_, _) =>
        {
            if (Math.Abs(state.PressSpring.Target - 1.0) > 0.001)
                _springHost.Animate(state.PressSpring, 1.0, state.ApplyPress, SpringConfig.DockLift);
        };

        outer.MouseDown += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Middle)
            {
                e.Handled = true;
                _runningApps.LaunchNewInstance(state.App);
            }
        };

        outer.ContextMenu = BuildContextMenu(app);
        return state;
    }

    private void PopulateTileIcon(Grid iconSlot, DockAppInfo app, int iconSize)
    {
        nint primaryHwnd = app.WindowHandles.Count > 0 ? app.WindowHandles[0] : 0;
        string cacheKey = !string.IsNullOrWhiteSpace(app.ExecutablePath)
            ? app.ExecutablePath
            : $"hwnd:{primaryHwnd}";

        if (_iconCache.TryGetValue(cacheKey, out var cached) && cached is not null)
        {
            iconSlot.Children.Add(MakeCrispIcon(cached, iconSize - 2));
            return;
        }

        iconSlot.Children.Add(MakeFallbackGlyph(app.Name, iconSize));

        string exePath = app.ExecutablePath;
        long gen = _rebuildGeneration;
        _ = Task.Run(() =>
        {
            BitmapSource? bmp = null;
            try
            {
                byte[]? png = _iconProvider.GetAppIconPng(exePath, primaryHwnd);
                if (png is { Length: > 0 })
                    bmp = BitmapHelper.FromBytes(png, decodePixelWidth: 128);
            }
            catch { }

            // Do not permanently cache null so slow-starting apps can resolve their icon on next refresh
            if (bmp is null) return;

            if (_iconCache.Count >= 128)
                _iconCache.Clear();
            _iconCache[cacheKey] = bmp;

            if (_disposed) return;

            _ = Dispatcher.BeginInvoke(() =>
            {
                if (_disposed || gen != _rebuildGeneration) return;
                iconSlot.Children.Clear();
                iconSlot.Children.Add(MakeCrispIcon(bmp, iconSize - 2));
            });
        });
    }

    private static Image MakeCrispIcon(BitmapSource bmp, double size)
    {
        var img = new Image
        {
            Source = bmp,
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        return img;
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

    private void UpdateTileIndicator(DockTileState tile, DockAppInfo app, bool showIndicators, bool animate)
    {
        if (tile.IsLauncher) return;

        if (!showIndicators)
        {
            tile.IndicatorPrimary.Opacity = 0;
            tile.IndicatorSecondary.Visibility = Visibility.Collapsed;
            return;
        }

        double targetW = app.IsFocused ? 14.0 : app.IsRunningOnOtherWorkspace ? 5.0 : 4.8;
        tile.IndicatorPrimary.Height = app.IsRunningOnOtherWorkspace ? 5.0 : 3.2;
        tile.IndicatorPrimary.CornerRadius = new CornerRadius(app.IsRunningOnOtherWorkspace ? 2.5 : 1.6);
        tile.IndicatorPrimary.BorderThickness = new Thickness(app.IsRunningOnOtherWorkspace ? 1.15 : 0);
        tile.IndicatorPrimary.Opacity = app.IsRunning ? 1.0 : app.IsRunningOnOtherWorkspace ? 0.72 : 0.0;

        if (app.IsRunningOnOtherWorkspace)
        {
            tile.IndicatorPrimary.Background = Brushes.Transparent;
            tile.IndicatorPrimary.SetResourceReference(Border.BorderBrushProperty, "TextSecondaryBrush");
        }
        else
        {
            tile.IndicatorPrimary.SetResourceReference(Border.BackgroundProperty, app.IsFocused ? "AccentBrush" : "TextSecondaryBrush");
        }

        bool multi = app.IsRunning && app.WindowHandles.Count > 1;
        tile.IndicatorSecondary.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
        if (multi)
            tile.IndicatorSecondary.SetResourceReference(Border.BackgroundProperty, app.IsFocused ? "AccentBrush" : "TextMutedBrush");

        if (!animate)
        {
            tile.IndicatorWidthSpring.SnapTo(targetW);
            tile.IndicatorPrimary.Width = targetW;
        }
        else
        {
            _springHost.Animate(tile.IndicatorWidthSpring, targetW, tile.ApplyIndicator, SpringConfig.SelectionGlide);
        }
    }

    private void UpdateContinuousWave(double cursorXInStrip)
    {
        if (_tiles.Count == 0) return;

        var dock = _settingsStore.Current.Dock;
        bool enableMagnify = dock.EnableHoverMagnification && dock.MagnificationStrength > 1.01;
        double maxGain = Math.Clamp(dock.MagnificationStrength - 1.0, 0.0, 0.48);
        double pitch = _currentIconSize + _currentItemSpacing;
        double sigma = pitch * 1.12;
        double twoSigmaSq = 2.0 * sigma * sigma;

        DockTileState? closest = null;
        double closestDist = double.MaxValue;

        for (int i = 0; i < _tiles.Count; i++)
        {
            var tile = _tiles[i];
            double dx = Math.Abs(cursorXInStrip - tile.CenterX);
            if (dx < closestDist)
            {
                closestDist = dx;
                closest = tile;
            }

            tile.MaxGain = maxGain;
            double weight = enableMagnify ? Math.Exp(-(dx * dx) / twoSigmaSq) : 0.0;
            if (weight < 0.015) weight = 0.0;

            _springHost.Animate(tile.WaveSpring, weight, tile.ApplyWave, SpringConfig.DockWave);
        }

        int newHoverIdx = closest is not null && closestDist <= pitch * 0.65 ? closest.Index : -1;
        if (newHoverIdx != _hoveredTileIndex)
        {
            _hoveredTileIndex = newHoverIdx;

            if (newHoverIdx >= 0 && closest is not null)
            {
                // Liquid hover halo glides effortlessly between icons!
                double haloLeft = _horizontalPadding + closest.CenterX - (_hoverHalo.Width / 2.0);
                if (_hoverHalo.Opacity < 0.05)
                {
                    _haloXSpring.SnapTo(haloLeft);
                    _haloTranslate.X = haloLeft;
                }
                else
                {
                    _springHost.Animate(_haloXSpring, haloLeft, _applyHaloXDelegate, SpringConfig.DockGlide);
                }
                _springHost.Animate(_haloOpacitySpring, dock.Style == DockVisualStyle.MinimalIcons ? 0.9 : 0.72, _applyHaloOpacityDelegate, SpringConfig.FlyoutOpen);

                if (dock.ShowTooltips)
                    ShowOrGlideTooltip(closest.Label, closest.Badge, closest.CenterX);
                else
                    HideTooltipSmoothly();
            }
            else
            {
                _springHost.Animate(_haloOpacitySpring, 0.0, _applyHaloOpacityDelegate, SpringConfig.FlyoutClose);
                HideTooltipSmoothly();
            }
        }
        else if (newHoverIdx >= 0 && closest is not null && dock.ShowTooltips)
        {
            double targetX = ComputeTooltipX(closest.CenterX);
            _springHost.Animate(_tooltipXSpring, targetX, _applyTooltipXDelegate, SpringConfig.DockGlide);
        }
    }

    private void ClearHoverWave()
    {
        _hoveredTileIndex = -1;
        _springHost.Animate(_haloOpacitySpring, 0.0, _applyHaloOpacityDelegate, SpringConfig.FlyoutClose);
        HideTooltipSmoothly();

        for (int i = 0; i < _tiles.Count; i++)
        {
            var tile = _tiles[i];
            _springHost.Animate(tile.WaveSpring, 0.0, tile.ApplyWave, SpringConfig.DockWave);
        }
    }

    private void UpdateTooltipText(string name, string? badge)
    {
        _tooltipName.Text = name;
        if (!string.IsNullOrWhiteSpace(badge))
        {
            _tooltipBadgeText.Text = badge;
            _tooltipBadge.Visibility = Visibility.Visible;
        }
        else
        {
            _tooltipBadge.Visibility = Visibility.Collapsed;
        }
        _tooltipPill.UpdateLayout();
    }

    private double ComputeTooltipX(double tileCenterXInStrip)
    {
        double w = _tooltipPill.ActualWidth > 10 ? _tooltipPill.ActualWidth : EstimateTooltipWidth(_tooltipName.Text, _tooltipBadgeText.Text);
        double desired = _horizontalPadding + tileCenterXInStrip - (w / 2.0);
        return Math.Clamp(desired, -SideRoom + 8, _capsuleWidth + SideRoom - w - 8);
    }

    private double EstimateTooltipWidth(string name, string badge)
    {
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var ft = new FormattedText(
            name,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface(_tooltipName.FontFamily, FontStyles.Normal, FontWeights.Medium, FontStretches.Normal),
            _tooltipName.FontSize,
            Brushes.White,
            dpi);
        double w = ft.Width + 24;
        if (!string.IsNullOrWhiteSpace(badge))
            w += 42;
        return Math.Clamp(Math.Ceiling(w), 52, 280);
    }

    private void ShowOrGlideTooltip(string name, string? badge, double tileCenterXInStrip)
    {
        UpdateTooltipText(name, badge);
        double targetX = ComputeTooltipX(tileCenterXInStrip);

        if (!_isTooltipShown)
        {
            _isTooltipShown = true;
            _tooltipXSpring.SnapTo(targetX);
            _tooltipTranslate.X = targetX;
            _springHost.Animate(_tooltipOpacitySpring, 1.0, _applyTooltipOpacityDelegate, SpringConfig.FlyoutOpen);
        }
        else
        {
            _springHost.Animate(_tooltipXSpring, targetX, _applyTooltipXDelegate, SpringConfig.DockGlide);
        }
    }

    private void HideTooltipSmoothly()
    {
        if (!_isTooltipShown) return;
        _isTooltipShown = false;
        _springHost.Animate(_tooltipOpacitySpring, 0.0, _applyTooltipOpacityDelegate, SpringConfig.FlyoutClose);
    }

    private void HideTooltipImmediate()
    {
        _isTooltipShown = false;
        _tooltipOpacitySpring.SnapTo(0.0);
        ApplyTooltipOpacity(0.0);
    }

    private void ApplyTooltipOpacity(double p)
    {
        double c = Math.Clamp(p, 0.0, 1.0);
        _tooltipPill.Opacity = c;
        _tooltipTranslate.Y = 5.0 * (1.0 - c);
        double s = 0.94 + (0.06 * c);
        _tooltipScale.ScaleX = s;
        _tooltipScale.ScaleY = s;
    }

    private ContextMenu BuildContextMenu(DockAppInfo app)
    {
        var menu = new ContextMenu();

        var openNew = new MenuItem { Header = $"Open new {app.Name} window" };
        openNew.Click += (_, _) => _runningApps.LaunchNewInstance(app);
        menu.Items.Add(openNew);

        var pinToggle = new MenuItem { Header = app.IsPinned ? "Unpin from Dock" : "Pin to Dock" };
        pinToggle.Click += (_, _) => TogglePin(app);
        menu.Items.Add(pinToggle);

        if (app.IsRunning)
        {
            menu.Items.Add(new Separator());
            var closeItem = new MenuItem { Header = app.WindowHandles.Count > 1 ? "Close all windows" : "Close window" };
            closeItem.Click += (_, _) => _runningApps.CloseAllWindows(app);
            menu.Items.Add(closeItem);
        }

        return menu;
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

    private void EvaluateVisibility()
    {
        if (_isFullscreenHidden || !_settingsStore.Current.Dock.Enabled || _tiles.Count == 0)
            return;

        var mode = _settingsStore.Current.Dock.VisibilityMode;
        if (mode == DockVisibilityMode.AlwaysVisible)
        {
            UpdateDockSlide(show: true);
            return;
        }

        bool cursorAtBottomEdge = _runningApps.IsCursorAtBottomEdge(thresholdPx: 6);
        bool recentlyHovered = (Environment.TickCount64 - _lastPointerOverTickMs) < 320;
        if (_isPointerOverDock || cursorAtBottomEdge || recentlyHovered)
        {
            UpdateDockSlide(show: true);
            return;
        }

        if (mode == DockVisibilityMode.AlwaysAutoHide)
        {
            UpdateDockSlide(show: false);
            return;
        }

        var mon = WindowEffectsBridge.Current?.GetPrimaryMonitor();
        double dpiScale = mon is not null ? Math.Max(0.5, mon.DpiScale) : 1.0;
        int bottomMargin = _settingsStore.Current.Dock.Style == DockVisualStyle.DockedGlass
            ? 0
            : _settingsStore.Current.Dock.BottomMarginPx;
        int dockBandDip = _settingsStore.Current.Dock.IconSizePx + bottomMargin + 24;
        int dockBandPx = (int)Math.Round(dockBandDip * dpiScale);
        bool overlapping = _runningApps.IsActiveWindowOverlappingBottomZone(dockBandPx);
        UpdateDockSlide(show: !overlapping);
    }

    private void UpdateDockSlide(bool show)
    {
        bool shouldHide = !show;
        if (shouldHide == _isDodgedHidden)
            return;

        _isDodgedHidden = shouldHide;
        _hideCleanupTimer.Stop();

        if (shouldHide)
        {
            ClearHoverWave();
        }
        else
        {
            _capsuleBody.IsHitTestVisible = true;
            if (!IsVisible)
            {
                RepositionCentered();
                Show();
            }
        }

        // Pure GPU TranslateTransform.Y + Opacity -> ZERO SetWindowPos calls, locked 60/120+ FPS!
        _springHost.Animate(
            _visibilitySpring,
            target: show ? 1.0 : 0.0,
            onUpdate: _applySlideDelegate,
            config: SpringConfig.DockSlide,
            onCompleted: () =>
            {
                if (_isDodgedHidden)
                    _hideCleanupTimer.Start();
            });
    }

    private void ApplySlideProgress(double p)
    {
        double clamped = Math.Clamp(p, 0.0, 1.03);
        _assemblySlide.Y = _hiddenSlideDistance * (1.0 - clamped);
        _dockAssembly.Opacity = Math.Clamp(clamped, 0.0, 1.0);
    }

    public void RepositionCentered()
    {
        var mon = WindowEffectsBridge.Current?.GetPrimaryMonitor();
        double scale = mon is not null ? Math.Max(0.5, mon.DpiScale) : 1.0;
        double screenLeft = mon is not null ? mon.BoundsPx.Left / scale : 0;
        double screenWidth = mon is not null ? mon.BoundsPx.Width / scale : SystemParameters.PrimaryScreenWidth;
        double screenBottom = mon is not null ? mon.BoundsPx.Bottom / scale : SystemParameters.PrimaryScreenHeight;

        double w = Width > 0 && !double.IsNaN(Width) ? Width : 320;
        double h = Height > 0 && !double.IsNaN(Height) ? Height : 120;

        Left = Math.Round(screenLeft + ((screenWidth - w) / 2.0));
        Top = Math.Round(screenBottom - h);
    }

    private static string? FormatTileBadge(DockAppInfo app)
    {
        if (app.IsRunningOnOtherWorkspace && app.OtherWorkspaceIndex is int ws)
            return $"W{ws}";
        if (app.IsRunning && app.WindowHandles.Count > 1)
            return $"{app.WindowHandles.Count}";
        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _dodgeTimer.Stop();
        _hideCleanupTimer.Stop();
        _runningApps.AppsChanged -= OnAppsChanged;
        _settingsStore.SettingsChanged -= OnSettingsChanged;
        _springHost.Dispose();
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

    private sealed class DockTileState
    {
        public int Index { get; }
        public double CenterX { get; }
        public Grid Host { get; }
        public Border IndicatorPrimary { get; }
        public Border IndicatorSecondary { get; }
        public ScaleTransform WaveScale { get; }
        public ScaleTransform PressScale { get; }
        public TranslateTransform Translate { get; }
        public DampedSpring WaveSpring { get; }
        public DampedSpring PressSpring { get; }
        public DampedSpring IndicatorWidthSpring { get; }
        public DockAppInfo App { get; set; }
        public string Label { get; set; }
        public string? Badge { get; set; }
        public bool IsLauncher { get; }
        public double MaxGain { get; set; } = 0.28;

        public Action<double> ApplyWave { get; }
        public Action<double> ApplyPress { get; }
        public Action<double> ApplyIndicator { get; }

        public DockTileState(
            int index,
            double centerX,
            Grid host,
            Border indicatorPrimary,
            Border indicatorSecondary,
            ScaleTransform waveScale,
            ScaleTransform pressScale,
            TranslateTransform translate,
            DampedSpring waveSpring,
            DampedSpring pressSpring,
            DampedSpring indicatorWidthSpring,
            DockAppInfo app,
            string label,
            string? badge,
            bool isLauncher)
        {
            Index = index;
            CenterX = centerX;
            Host = host;
            IndicatorPrimary = indicatorPrimary;
            IndicatorSecondary = indicatorSecondary;
            WaveScale = waveScale;
            PressScale = pressScale;
            Translate = translate;
            WaveSpring = waveSpring;
            PressSpring = pressSpring;
            IndicatorWidthSpring = indicatorWidthSpring;
            App = app;
            Label = label;
            Badge = badge;
            IsLauncher = isLauncher;

            ApplyWave = p =>
            {
                double clamped = Math.Max(0.0, p);
                double s = 1.0 + (MaxGain * clamped);
                WaveScale.ScaleX = s;
                WaveScale.ScaleY = s;
                Translate.Y = -Math.Min(11.0, 20.0 * MaxGain) * clamped;
            };

            ApplyPress = s =>
            {
                PressScale.ScaleX = s;
                PressScale.ScaleY = s;
            };

            ApplyIndicator = w =>
            {
                IndicatorPrimary.Width = Math.Max(3.0, w);
            };
        }
    }
}
