using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Verre.Core.Config;
using Verre.Core.Contracts;
using Verre.Core.Physics;
using Verre.DesignSystem.Controls;
using Verre.DesignSystem.Motion;

namespace Verre.Modules.Dock;

/// <summary>
/// Hardware-accelerated frosted Acrylic floating Bottom Dock replacing the native Windows 11 taskbar.
/// Features true non-layered DWM Acrylic glass (zero washed-out transparency), in-place tile diffing
/// (zero rebuild flicker on focus changes), continuous 120Hz Gaussian hover wave physics, tactile click
/// bounce, a gliding frosted glass tooltip pill, and silky Smart Dodge auto-hide.
/// </summary>
public sealed class DockWindow : AcrylicGlassWindow, IShellModule
{
    private const double HorizontalPadding = 10;
    private const double TopPadding = 6;
    private const double BottomPadding = 4;
    private const double SeparatorTotalWidth = 15;
    private const double WindowRimAllowance = 2;

    private readonly ISettingsStore _settingsStore;
    private readonly IRunningAppsService _runningApps;
    private readonly IIconProvider _iconProvider;
    private readonly IShellLogger _logger;

    private readonly ConcurrentDictionary<string, BitmapSource?> _iconCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SpringHost _springHost = new();
    private readonly DampedSpring _visibilitySpring = new(1.0, SpringConfig.DockSlide);
    private readonly StackPanel _iconStrip;
    private readonly List<DockTileState> _tiles = new();
    private readonly DispatcherTimer _dodgeTimer;
    private readonly DockTooltipWindow _tooltip;

    private bool _isFullscreenHidden;
    private bool _isDodgedHidden;
    private bool _isPointerOverDock;
    private long _lastPointerOverTickMs;
    private int _hoveredTileIndex = -1;
    private int _currentIconSize = 36;
    private string _lastStructureSignature = string.Empty;
    private string _lastStateSignature = string.Empty;
    private double _restingTop;

    public string Id => "bottom-dock";
    public string DisplayName => "Minimal Floating Dock";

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

        ApplyNoActivateStyle = true;
        HideFromTaskSwitcher = true;
        DarkAcrylicAlpha = 234;
        LightAcrylicAlpha = 242;
        DarkVeilAlpha = 112;
        LightVeilAlpha = 96;
        GlassCornerRadius = new CornerRadius(8);

        _iconStrip = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        SetGlassContent(_iconStrip, new Thickness(HorizontalPadding, TopPadding, HorizontalPadding, BottomPadding));

        _tooltip = new DockTooltipWindow();

        MouseEnter += (_, _) =>
        {
            _isPointerOverDock = true;
            _lastPointerOverTickMs = Environment.TickCount64;
            UpdateDockSlide(show: true);
        };

        PreviewMouseMove += (_, e) =>
        {
            _isPointerOverDock = true;
            _lastPointerOverTickMs = Environment.TickCount64;
            UpdateContinuousWave(e.GetPosition(_iconStrip).X);
        };

        MouseLeave += (_, _) =>
        {
            _isPointerOverDock = false;
            _lastPointerOverTickMs = Environment.TickCount64;
            ClearHoverWave();
        };

        _dodgeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _dodgeTimer.Tick += (_, _) => EvaluateVisibility();

        _runningApps.AppsChanged += OnAppsChanged;
        _settingsStore.SettingsChanged += OnSettingsChanged;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Dispatcher.Invoke(() =>
        {
            bool reduceMotion = _settingsStore.Current.Theme.RespectReduceMotion;
            _springHost.RespectReduceMotion = reduceMotion;
            _tooltip.SetReduceMotion(reduceMotion);
            _tooltip.Prewarm();

            RefreshDockItems(forceRebuild: true);
            if (_settingsStore.Current.Dock.Enabled && _tiles.Count > 0)
            {
                Opacity = 1;
                _visibilitySpring.SnapTo(1.0);
                Show();
                RefreshAcrylicBackdrop();
                RepositionCentered();
                _dodgeTimer.Start();
            }
        });
        return Task.CompletedTask;
    }

    public void SetFullscreenHidden(bool hidden)
    {
        _isFullscreenHidden = hidden;
        Dispatcher.BeginInvoke(() =>
        {
            if (!_settingsStore.Current.Dock.Enabled || _tiles.Count == 0)
            {
                _tooltip.HideSmoothly();
                Hide();
                return;
            }

            if (hidden)
            {
                _tooltip.HideSmoothly();
                Hide();
            }
            else if (!_isDodgedHidden)
            {
                Show();
                RefreshAcrylicBackdrop();
                RepositionCentered();
            }
        });
    }

    private void OnAppsChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() => RefreshDockItems(forceRebuild: false));
    }

    private void OnSettingsChanged(object? sender, ShellSettings settings)
    {
        Dispatcher.BeginInvoke(() =>
        {
            bool reduceMotion = settings.Theme.RespectReduceMotion;
            _springHost.RespectReduceMotion = reduceMotion;
            _tooltip.SetReduceMotion(reduceMotion);

            if (!settings.Dock.Enabled || _isFullscreenHidden)
            {
                _dodgeTimer.Stop();
                _tooltip.HideSmoothly();
                Hide();
                return;
            }

            RefreshAcrylicBackdrop();
            _tooltip.RefreshBackdrop();
            RefreshDockItems(forceRebuild: true);

            if (_tiles.Count == 0)
            {
                Hide();
                return;
            }

            if (!IsVisible && !_isDodgedHidden)
                Show();

            _dodgeTimer.Start();
            RepositionCentered();
            EvaluateVisibility();
        });
    }

    private void RefreshDockItems(bool forceRebuild)
    {
        var dockSettings = _settingsStore.Current.Dock;
        var items = _runningApps.GetDockItems(dockSettings.PinnedApps);
        int iconSize = Math.Clamp(dockSettings.IconSizePx, 28, 52);

        string stateSig = string.Join("|", items.Select(i =>
            $"{i.Id}:{i.IsPinned}:{i.IsRunning}:{i.IsFocused}:{i.IsRunningOnOtherWorkspace}:{i.OtherWorkspaceIndex}:{i.WindowHandles.Count}"));

        if (!forceRebuild && iconSize == _currentIconSize && string.Equals(stateSig, _lastStateSignature, StringComparison.Ordinal))
            return;

        string structureSig = $"{iconSize}|" + string.Join("|", items.Select(i => $"{i.Id}:{i.IsPinned}"));
        _lastStateSignature = stateSig;

        // Fast path: identical tile order -> update indicators, focus states & references IN PLACE
        // Zero visual rebuild, zero interrupted hover springs, zero flicker!
        if (!forceRebuild &&
            iconSize == _currentIconSize &&
            string.Equals(structureSig, _lastStructureSignature, StringComparison.Ordinal) &&
            items.Count == _tiles.Count)
        {
            for (int i = 0; i < items.Count; i++)
            {
                var tile = _tiles[i];
                var app = items[i];
                tile.App = app;
                tile.Label = FormatTileLabel(app);
                UpdateTileIndicator(tile, app, animate: true);
                tile.Host.ContextMenu = BuildContextMenu(app);

                if (_hoveredTileIndex == i && _isPointerOverDock)
                    _tooltip.UpdateLabel(tile.Label);
            }
            return;
        }

        _currentIconSize = iconSize;
        _lastStructureSignature = structureSig;
        _iconStrip.Children.Clear();
        _tiles.Clear();
        _hoveredTileIndex = -1;

        if (items.Count == 0)
        {
            _tooltip.HideSmoothly();
            Hide();
            return;
        }

        bool hasPinned = items.Any(i => i.IsPinned);
        bool addedSeparator = false;
        double tilePitch = iconSize + 14;
        double cursorX = 0;

        for (int i = 0; i < items.Count; i++)
        {
            var app = items[i];
            if (hasPinned && !app.IsPinned && !addedSeparator)
            {
                addedSeparator = true;
                var sep = new Border
                {
                    Width = 1,
                    Height = Math.Round(iconSize * 0.56),
                    Margin = new Thickness(7, 0, 7, 3),
                    VerticalAlignment = VerticalAlignment.Center
                };
                sep.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
                _iconStrip.Children.Add(sep);
                cursorX += SeparatorTotalWidth;
            }

            var tile = CreateDockTile(app, iconSize, i, centerX: cursorX + (tilePitch / 2.0));
            _tiles.Add(tile);
            _iconStrip.Children.Add(tile.Host);
            cursorX += tilePitch;
        }

        // Exact deterministic window dimensions (zero SizeToContent jitter)
        double tileHeight = iconSize + 14;
        Width = Math.Ceiling(cursorX + (HorizontalPadding * 2) + WindowRimAllowance);
        Height = Math.Ceiling(tileHeight + TopPadding + BottomPadding + WindowRimAllowance);

        if (!_isFullscreenHidden && _settingsStore.Current.Dock.Enabled && !_isDodgedHidden)
        {
            if (!IsVisible) Show();
            RepositionCentered();
        }
    }

    private DockTileState CreateDockTile(DockAppInfo app, int iconSize, int tileIndex, double centerX)
    {
        double tilePitch = iconSize + 14;
        double tileHeight = iconSize + 14;

        var outer = new Grid
        {
            Width = tilePitch,
            Height = tileHeight,
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand
        };

        // Subtle glass hover/focus pill behind the icon
        var hoverBg = new Border
        {
            Width = iconSize + 8,
            Height = iconSize + 6,
            CornerRadius = new CornerRadius(10),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0),
            Opacity = app.IsFocused ? 0.55 : 0.0,
            IsHitTestVisible = false
        };
        hoverBg.SetResourceReference(Border.BackgroundProperty, app.IsFocused ? "AccentSoftFill" : "HoverPillFill");

        var waveScale = new ScaleTransform(1.0, 1.0);
        var pressScale = new ScaleTransform(1.0, 1.0);
        var translate = new TranslateTransform(0, 0);
        var transformGroup = new TransformGroup();
        transformGroup.Children.Add(pressScale);
        transformGroup.Children.Add(waveScale);
        transformGroup.Children.Add(translate);

        var iconSlot = new Grid
        {
            Width = iconSize,
            Height = iconSize,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 5, 0, 0),
            RenderTransform = transformGroup,
            RenderTransformOrigin = new Point(0.5, 0.78),
            IsHitTestVisible = false
        };

        PopulateTileIcon(iconSlot, app, iconSize);

        // Clean active indicator beneath the icon
        var indicator = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 0.5),
            IsHitTestVisible = false
        };

        outer.Children.Add(hoverBg);
        outer.Children.Add(iconSlot);
        outer.Children.Add(indicator);

        var state = new DockTileState(
            tileIndex,
            centerX,
            outer,
            hoverBg,
            indicator,
            waveScale,
            pressScale,
            translate,
            new DampedSpring(0.0, SpringConfig.DockLift),
            new DampedSpring(1.0, SpringConfig.DockLift),
            new DampedSpring(app.IsFocused ? 14.0 : 4.5, SpringConfig.SelectionGlide),
            app,
            FormatTileLabel(app));

        UpdateTileIndicator(state, app, animate: false);

        outer.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;
            _springHost.Animate(state.PressSpring, 0.88, s =>
            {
                state.PressScale.ScaleX = s;
                state.PressScale.ScaleY = s;
            }, SpringConfig.SwitcherClose);
        };

        outer.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            _springHost.Animate(state.PressSpring, 1.0, s =>
            {
                state.PressScale.ScaleX = s;
                state.PressScale.ScaleY = s;
            }, SpringConfig.DockLift);

            var currentApp = state.App;
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
                _runningApps.LaunchNewInstance(currentApp);
            else
                _runningApps.ActivateOrLaunch(currentApp);
        };

        outer.MouseLeave += (_, _) =>
        {
            if (Math.Abs(state.PressSpring.Target - 1.0) > 0.001)
            {
                _springHost.Animate(state.PressSpring, 1.0, s =>
                {
                    state.PressScale.ScaleX = s;
                    state.PressScale.ScaleY = s;
                }, SpringConfig.DockLift);
            }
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
            ? $"{app.ExecutablePath}|{iconSize}"
            : $"hwnd:{primaryHwnd}|{iconSize}";

        if (_iconCache.TryGetValue(cacheKey, out var cached))
        {
            iconSlot.Children.Add(cached is not null
                ? MakeCrispIcon(cached, iconSize - 2)
                : MakeFallbackGlyph(app.Name, iconSize));
            return;
        }

        // Immediate crisp fallback while extracting off-thread (cached thereafter)
        var fallback = MakeFallbackGlyph(app.Name, iconSize);
        iconSlot.Children.Add(fallback);

        string exePath = app.ExecutablePath;
        _ = Task.Run(() =>
        {
            BitmapSource? bmp = null;
            try
            {
                byte[]? png = _iconProvider.GetAppIconPng(exePath, primaryHwnd);
                if (png is { Length: > 0 })
                    bmp = BitmapHelper.FromBytes(png, decodePixelWidth: iconSize * 2);
            }
            catch { }

            _iconCache[cacheKey] = bmp;
            if (bmp is null) return;

            _ = Dispatcher.BeginInvoke(() =>
            {
                if (!iconSlot.IsLoaded && !IsVisible) return;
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
            CornerRadius = new CornerRadius(9),
            Child = letter
        };
        badge.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");
        return badge;
    }

    private void UpdateTileIndicator(DockTileState tile, DockAppInfo app, bool animate)
    {
        double targetW = app.IsFocused ? 14.0 : app.IsRunningOnOtherWorkspace ? 5.0 : 4.5;
        tile.Indicator.Height = app.IsRunningOnOtherWorkspace ? 5.0 : 3.2;
        tile.Indicator.CornerRadius = new CornerRadius(app.IsRunningOnOtherWorkspace ? 2.5 : 1.6);
        tile.Indicator.BorderThickness = new Thickness(app.IsRunningOnOtherWorkspace ? 1.1 : 0);
        tile.Indicator.Opacity = app.IsRunning ? 1.0 : app.IsRunningOnOtherWorkspace ? 0.65 : 0.0;

        if (app.IsRunningOnOtherWorkspace)
        {
            tile.Indicator.Background = Brushes.Transparent;
            tile.Indicator.SetResourceReference(Border.BorderBrushProperty, "TextSecondaryBrush");
        }
        else
        {
            tile.Indicator.SetResourceReference(Border.BackgroundProperty, app.IsFocused ? "AccentBrush" : "TextSecondaryBrush");
        }

        tile.HoverBg.SetResourceReference(Border.BackgroundProperty, app.IsFocused ? "AccentSoftFill" : "HoverPillFill");
        if (_hoveredTileIndex != tile.Index)
            tile.HoverBg.Opacity = app.IsFocused ? 0.55 : 0.0;

        if (!animate)
        {
            tile.IndicatorWidthSpring.SnapTo(targetW);
            tile.Indicator.Width = targetW;
        }
        else
        {
            _springHost.Animate(tile.IndicatorWidthSpring, targetW, w => tile.Indicator.Width = Math.Max(3, w), SpringConfig.SelectionGlide);
        }
    }

    private void UpdateContinuousWave(double cursorXInStrip)
    {
        if (_tiles.Count == 0) return;

        bool enableMagnify = _settingsStore.Current.Dock.EnableHoverMagnification;
        double sigma = (_currentIconSize + 14) * 0.92;
        double twoSigmaSq = 2.0 * sigma * sigma;

        DockTileState? closest = null;
        double closestDist = double.MaxValue;

        foreach (var tile in _tiles)
        {
            double dx = Math.Abs(cursorXInStrip - tile.CenterX);
            if (dx < closestDist)
            {
                closestDist = dx;
                closest = tile;
            }

            double targetWeight = enableMagnify ? Math.Exp(-(dx * dx) / twoSigmaSq) : 0.0;
            if (targetWeight < 0.02) targetWeight = 0.0;

            var t = tile;
            _springHost.Animate(t.WaveSpring, targetWeight, p =>
            {
                double s = 1.0 + (0.16 * p);
                t.WaveScale.ScaleX = s;
                t.WaveScale.ScaleY = s;
                t.Translate.Y = -3.2 * p;
            }, SpringConfig.DockLift);
        }

        int newHoverIdx = closest is not null && closestDist <= (_currentIconSize + 14) * 0.65
            ? closest.Index
            : -1;

        if (newHoverIdx != _hoveredTileIndex)
        {
            if (_hoveredTileIndex >= 0 && _hoveredTileIndex < _tiles.Count)
            {
                var prev = _tiles[_hoveredTileIndex];
                prev.HoverBg.Opacity = prev.App.IsFocused ? 0.55 : 0.0;
            }

            _hoveredTileIndex = newHoverIdx;

            if (newHoverIdx >= 0 && closest is not null)
            {
                closest.HoverBg.Opacity = closest.App.IsFocused ? 0.85 : 0.95;
                double anchorScreenX = Left + HorizontalPadding + 1 + closest.CenterX;
                _tooltip.ShowOrGlideTo(closest.Label, anchorScreenX, dockTopDip: _restingTop);
            }
            else
            {
                _tooltip.HideSmoothly();
            }
        }
        else if (newHoverIdx >= 0 && closest is not null)
        {
            double anchorScreenX = Left + HorizontalPadding + 1 + closest.CenterX;
            _tooltip.GlideAnchorX(anchorScreenX);
        }
    }

    private void ClearHoverWave()
    {
        if (_hoveredTileIndex >= 0 && _hoveredTileIndex < _tiles.Count)
        {
            var prev = _tiles[_hoveredTileIndex];
            prev.HoverBg.Opacity = prev.App.IsFocused ? 0.55 : 0.0;
        }
        _hoveredTileIndex = -1;
        _tooltip.HideSmoothly();

        foreach (var tile in _tiles)
        {
            var t = tile;
            _springHost.Animate(t.WaveSpring, 0.0, p =>
            {
                double s = 1.0 + (0.16 * p);
                t.WaveScale.ScaleX = s;
                t.WaveScale.ScaleY = s;
                t.Translate.Y = -3.2 * p;
            }, SpringConfig.DockLift);
        }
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
            var closeItem = new MenuItem { Header = "Close window" };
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
        bool recentlyHovered = (Environment.TickCount64 - _lastPointerOverTickMs) < 340;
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

        // SmartDodge: hide gracefully only when the active window overlaps the bottom dock band
        int dockBandPx = _settingsStore.Current.Dock.IconSizePx + _settingsStore.Current.Dock.BottomMarginPx + 24;
        bool overlapping = _runningApps.IsActiveWindowOverlappingBottomZone(dockBandPx);
        UpdateDockSlide(show: !overlapping);
    }

    private void UpdateDockSlide(bool show)
    {
        bool shouldHide = !show;
        if (shouldHide == _isDodgedHidden)
            return;

        _isDodgedHidden = shouldHide;
        if (shouldHide)
            ClearHoverWave();

        ComputeRestingGeometry(out double restLeft, out double restTop, out double screenBottom);
        _restingTop = restTop;
        double hiddenTop = screenBottom + 10;

        if (show)
        {
            Left = restLeft;
            if (!IsVisible)
            {
                Top = hiddenTop;
                Opacity = 0;
                _visibilitySpring.SnapTo(0.0);
                Show();
                RefreshAcrylicBackdrop();
            }
        }

        _springHost.Animate(
            _visibilitySpring,
            target: show ? 1.0 : 0.0,
            onUpdate: p =>
            {
                double clamped = Math.Clamp(p, 0.0, 1.03);
                Top = hiddenTop + ((restTop - hiddenTop) * clamped);
                Opacity = Math.Clamp(clamped, 0.0, 1.0);
            },
            config: SpringConfig.DockSlide,
            onCompleted: () =>
            {
                if (_isDodgedHidden && IsVisible)
                    Hide();
            });
    }

    private void ComputeRestingGeometry(out double restLeft, out double restTop, out double screenBottom)
    {
        var mon = WindowEffectsBridge.Current?.GetPrimaryMonitor();
        double scale = mon is not null ? Math.Max(0.5, mon.DpiScale) : 1.0;
        double screenLeft = mon is not null ? mon.BoundsPx.Left / scale : 0;
        double screenWidth = mon is not null ? mon.BoundsPx.Width / scale : SystemParameters.PrimaryScreenWidth;
        screenBottom = mon is not null ? mon.BoundsPx.Bottom / scale : SystemParameters.PrimaryScreenHeight;

        double w = Width > 0 && !double.IsNaN(Width) ? Width : (ActualWidth > 0 ? ActualWidth : 280);
        double h = Height > 0 && !double.IsNaN(Height) ? Height : (ActualHeight > 0 ? ActualHeight : 60);
        int bottomMargin = Math.Clamp(_settingsStore.Current.Dock.BottomMarginPx, 4, 32);

        restLeft = screenLeft + ((screenWidth - w) / 2.0);
        restTop = screenBottom - h - bottomMargin;
    }

    public void RepositionCentered()
    {
        ComputeRestingGeometry(out double restLeft, out double restTop, out double screenBottom);
        _restingTop = restTop;
        Left = restLeft;
        if (!_isDodgedHidden)
            Top = restTop;
        else if (!IsVisible)
            Top = screenBottom + 10;
    }

    private static string FormatTileLabel(DockAppInfo app) =>
        app.IsRunningOnOtherWorkspace && app.OtherWorkspaceIndex is int ws
            ? $"{app.Name} · W{ws}"
            : app.Name;

    public void Dispose()
    {
        _dodgeTimer.Stop();
        _runningApps.AppsChanged -= OnAppsChanged;
        _settingsStore.SettingsChanged -= OnSettingsChanged;
        _springHost.Dispose();
        _tooltip.Dispose();
        Dispatcher.Invoke(() =>
        {
            if (IsLoaded) Close();
        });
    }

    private sealed class DockTileState(
        int index,
        double centerX,
        Grid host,
        Border hoverBg,
        Border indicator,
        ScaleTransform waveScale,
        ScaleTransform pressScale,
        TranslateTransform translate,
        DampedSpring waveSpring,
        DampedSpring pressSpring,
        DampedSpring indicatorWidthSpring,
        DockAppInfo app,
        string label)
    {
        public int Index { get; } = index;
        public double CenterX { get; } = centerX;
        public Grid Host { get; } = host;
        public Border HoverBg { get; } = hoverBg;
        public Border Indicator { get; } = indicator;
        public ScaleTransform WaveScale { get; } = waveScale;
        public ScaleTransform PressScale { get; } = pressScale;
        public TranslateTransform Translate { get; } = translate;
        public DampedSpring WaveSpring { get; } = waveSpring;
        public DampedSpring PressSpring { get; } = pressSpring;
        public DampedSpring IndicatorWidthSpring { get; } = indicatorWidthSpring;
        public DockAppInfo App { get; set; } = app;
        public string Label { get; set; } = label;
    }

    /// <summary>
    /// Pre-warmed, click-through frosted glass pill that glides smoothly above the hovered dock icon.
    /// </summary>
    private sealed class DockTooltipWindow : AcrylicGlassWindow, IDisposable
    {
        private readonly SpringHost _springs = new();
        private readonly DampedSpring _opacitySpring = new(0, SpringConfig.FlyoutOpen);
        private readonly DampedSpring _xSpring = new(0, SpringConfig.SelectionGlide);
        private readonly TextBlock _label;
        private bool _prewarmed;
        private bool _isShown;
        private double _dockTopDip;

        public DockTooltipWindow()
        {
            ApplyNoActivateStyle = true;
            ClickThrough = true;
            HideFromTaskSwitcher = true;
            DarkAcrylicAlpha = 236;
            LightAcrylicAlpha = 244;
            DarkVeilAlpha = 122;
            LightVeilAlpha = 104;
            GlassCornerRadius = new CornerRadius(7);
            Opacity = 0;

            _label = new TextBlock
            {
                FontSize = 11.5,
                FontWeight = FontWeights.Medium,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            _label.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
            _label.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

            SetGlassContent(_label, new Thickness(10, 4, 10, 4));
            Height = 28;
        }

        public void SetReduceMotion(bool reduce) => _springs.RespectReduceMotion = reduce;

        public void Prewarm()
        {
            if (_prewarmed) return;
            _prewarmed = true;
            Left = -10000;
            Top = -10000;
            Width = 100;
            Height = 28;
            Opacity = 0;
            Show();
            Hide();
        }

        public void RefreshBackdrop() => RefreshAcrylicBackdrop();

        public void UpdateLabel(string text)
        {
            if (string.Equals(_label.Text, text, StringComparison.Ordinal)) return;
            _label.Text = text;
            SizeToLabel(text);
        }

        public void ShowOrGlideTo(string text, double anchorCenterXDip, double dockTopDip)
        {
            _dockTopDip = dockTopDip;
            _label.Text = text;
            SizeToLabel(text);

            double targetLeft = anchorCenterXDip - (Width / 2.0);
            double targetTop = dockTopDip - Height - 8;

            if (!_isShown)
            {
                _isShown = true;
                _xSpring.SnapTo(targetLeft);
                Left = targetLeft;
                Top = targetTop;
                if (!IsVisible)
                {
                    Opacity = 0;
                    Show();
                    RefreshAcrylicBackdrop();
                }

                _springs.Animate(_opacitySpring, 1.0, p =>
                {
                    double c = Math.Clamp(p, 0, 1);
                    Opacity = c;
                    Top = targetTop + (4.0 * (1.0 - c));
                }, SpringConfig.FlyoutOpen);
            }
            else
            {
                Top = targetTop;
                _springs.Animate(_xSpring, targetLeft, x => Left = x, SpringConfig.SelectionGlide);
            }
        }

        public void GlideAnchorX(double anchorCenterXDip)
        {
            if (!_isShown) return;
            double targetLeft = anchorCenterXDip - (Width / 2.0);
            _springs.Animate(_xSpring, targetLeft, x => Left = x, SpringConfig.SelectionGlide);
        }

        public void HideSmoothly()
        {
            if (!_isShown) return;
            _isShown = false;
            double baseTop = _dockTopDip - Height - 8;

            _springs.Animate(_opacitySpring, 0.0, p =>
            {
                double c = Math.Clamp(p, 0, 1);
                Opacity = c;
                Top = baseTop + (4.0 * (1.0 - c));
            }, SpringConfig.FlyoutClose, onCompleted: () =>
            {
                if (!_isShown && IsVisible) Hide();
            });
        }

        private void SizeToLabel(string text)
        {
            var ft = new FormattedText(
                text,
                System.Globalization.CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                new Typeface(_label.FontFamily, FontStyles.Normal, FontWeights.Medium, FontStretches.Normal),
                _label.FontSize,
                Brushes.White,
                VisualTreeHelper.GetDpi(this).PixelsPerDip);

            Width = Math.Clamp(Math.Ceiling(ft.Width) + 24, 52, 260);
        }

        public void Dispose()
        {
            _springs.Dispose();
            Dispatcher.Invoke(() =>
            {
                if (IsLoaded) Close();
            });
        }
    }
}
