using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Verre.Core.Config;
using Verre.Core.Contracts;
using Verre.Core.Physics;
using Verre.DesignSystem.Controls;
using Verre.DesignSystem.Motion;

namespace Verre.Modules.Dock;

/// <summary>
/// Minimal Tahoe Liquid Rim floating bottom dock replacing the native Windows 11 taskbar.
/// Supports Smart Dodge (glides away when a window maximizes/overlaps), Always Visible, and Always Auto-Hide.
/// </summary>
public sealed class DockWindow : Window, IShellModule
{
    private readonly ISettingsStore _settingsStore;
    private readonly IRunningAppsService _runningApps;
    private readonly IIconProvider _iconProvider;
    private readonly IShellLogger _logger;

    private readonly SpringHost _springHost = new();
    private readonly DampedSpring _visibilitySpring = new(1.0, SpringConfig.DockSlide);
    private readonly TranslateTransform _dockSlideTransform = new(0, 0);
    private readonly ScaleTransform _dockSlideScale = new(1.0, 1.0);
    private readonly StackPanel _iconStrip;
    private readonly GlassSurface _dockCapsule;
    private readonly Border _hoverPill;
    private readonly TextBlock _hoverPillText;
    private readonly TranslateTransform _hoverPillTransform = new(0, 6);
    private readonly DampedSpring _hoverPillSpring = new(0.0, SpringConfig.FlyoutOpen);
    private readonly List<DockTileAnimState> _tileStates = new();
    private readonly DispatcherTimer _dodgeTimer;

    private bool _isFullscreenHidden;
    private bool _isDodgedHidden;
    private bool _isPointerOverDock;
    private int _hoveredTileIndex = -1;
    private IReadOnlyList<DockAppInfo> _currentItems = Array.Empty<DockAppInfo>();
    private string _lastRenderSignature = string.Empty;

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

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;

        _iconStrip = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        var dockTransform = new TransformGroup();
        dockTransform.Children.Add(_dockSlideScale);
        dockTransform.Children.Add(_dockSlideTransform);

        _dockCapsule = new GlassSurface
        {
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(9, 7, 9, 5),
            Margin = new Thickness(22, 34, 22, 14), // Top breathing room for wave lift + floating glass label
            Content = _iconStrip,
            RenderTransform = dockTransform,
            RenderTransformOrigin = new Point(0.5, 1.0)
        };
        _dockCapsule.SetResourceReference(GlassSurface.SurfaceBrushProperty, "GlassCapsuleFill");

        // Floating frosted glass hover tooltip pill (replaces default Win32 tooltip!)
        _hoverPillText = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        _hoverPillText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _hoverPillText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        _hoverPill = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 6, 0, 0),
            Padding = new Thickness(10, 4, 10, 4),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            IsHitTestVisible = false,
            Opacity = 0,
            RenderTransform = _hoverPillTransform,
            Child = _hoverPillText
        };
        _hoverPill.SetResourceReference(Border.BackgroundProperty, "GlassFlyoutFill");
        _hoverPill.SetResourceReference(Border.BorderBrushProperty, "SpecularRimBrush");

        var rootHost = new Grid();
        rootHost.Children.Add(_dockCapsule);
        rootHost.Children.Add(_hoverPill);
        Content = rootHost;

        MouseEnter += (_, _) =>
        {
            _isPointerOverDock = true;
            UpdateDockSlide(show: true);
        };
        MouseLeave += (_, _) =>
        {
            _isPointerOverDock = false;
            ApplyWaveMagnification(-1, null);
        };

        _dodgeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
        _dodgeTimer.Tick += (_, _) => EvaluateVisibility();

        _runningApps.AppsChanged += OnAppsChanged;
        _settingsStore.SettingsChanged += OnSettingsChanged;
        SizeChanged += (_, _) => RepositionCentered();
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Dispatcher.Invoke(() =>
        {
            _springHost.RespectReduceMotion = _settingsStore.Current.Theme.RespectReduceMotion;
            RefreshDockItems(force: true);
            if (_settingsStore.Current.Dock.Enabled)
            {
                Show();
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
            if (!_settingsStore.Current.Dock.Enabled)
            {
                Hide();
                return;
            }

            if (hidden)
                Hide();
            else
            {
                Show();
                RepositionCentered();
            }
        });
    }

    private void OnAppsChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() => RefreshDockItems(force: false));
    }

    private void OnSettingsChanged(object? sender, ShellSettings settings)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _springHost.RespectReduceMotion = settings.Theme.RespectReduceMotion;
            if (!settings.Dock.Enabled || _isFullscreenHidden)
            {
                _dodgeTimer.Stop();
                Hide();
            }
            else
            {
                if (!IsVisible) Show();
                _dodgeTimer.Start();
                RefreshDockItems(force: true);
                RepositionCentered();
                EvaluateVisibility();
            }
        });
    }

    private void RefreshDockItems(bool force)
    {
        var dockSettings = _settingsStore.Current.Dock;
        var items = _runningApps.GetDockItems(dockSettings.PinnedApps);

        string sig = string.Join("|", items.Select(i => $"{i.Id}:{i.IsPinned}:{i.IsRunning}:{i.IsFocused}:{i.IsRunningOnOtherWorkspace}:{i.OtherWorkspaceIndex}"));
        if (!force && string.Equals(sig, _lastRenderSignature, StringComparison.Ordinal))
            return;

        _lastRenderSignature = sig;
        _currentItems = items;
        _iconStrip.Children.Clear();
        _tileStates.Clear();
        _hoveredTileIndex = -1;

        int iconSize = Math.Clamp(dockSettings.IconSizePx, 28, 52);
        bool addedSeparator = false;
        bool hasPinned = items.Any(i => i.IsPinned);
        int tileIndex = 0;

        foreach (var app in items)
        {
            if (hasPinned && !app.IsPinned && !addedSeparator)
            {
                addedSeparator = true;
                var sep = new Border
                {
                    Width = 1,
                    Height = iconSize * 0.62,
                    Margin = new Thickness(6, 0, 6, 4),
                    VerticalAlignment = VerticalAlignment.Center
                };
                sep.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
                _iconStrip.Children.Add(sep);
            }

            _iconStrip.Children.Add(CreateDockTile(app, iconSize, dockSettings.EnableHoverMagnification, tileIndex++));
        }

        UpdateLayout();
        RepositionCentered();
    }

    private UIElement CreateDockTile(DockAppInfo app, int iconSize, bool enableMagnify, int tileIndex)
    {
        // Fixed-width outer hitbox so hover NEVER shifts adjacent dock icons
        string label = app.IsRunningOnOtherWorkspace && app.OtherWorkspaceIndex is int otherWs
            ? $"{app.Name} · Workspace {otherWs}"
            : app.Name;

        var outer = new Grid
        {
            Width = iconSize + 12,
            Height = iconSize + 12,
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand
        };

        var scale = new ScaleTransform(1.0, 1.0);
        var translate = new TranslateTransform(0, 0);
        var group = new TransformGroup();
        group.Children.Add(scale);
        group.Children.Add(translate);

        var iconContainer = new Border
        {
            Width = iconSize,
            Height = iconSize,
            CornerRadius = new CornerRadius(10),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0),
            RenderTransform = group,
            RenderTransformOrigin = new Point(0.5, 0.85),
            Background = Brushes.Transparent
        };

        nint primaryHwnd = app.WindowHandles.Count > 0 ? app.WindowHandles[0] : 0;
        var bmp = BitmapHelper.FromBytes(_iconProvider.GetAppIconPng(app.ExecutablePath, primaryHwnd), decodePixelWidth: iconSize * 2);
        if (bmp is not null)
        {
            var img = new Image
            {
                Source = bmp,
                Width = iconSize - 4,
                Height = iconSize - 4,
                Stretch = Stretch.Uniform
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            iconContainer.Child = img;
        }
        else
        {
            // Minimal geometric fallback tile when exe icon cannot be extracted
            iconContainer.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");
            var letter = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(app.Name) ? "•" : app.Name[..1].ToUpperInvariant(),
                FontSize = 15,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            letter.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            iconContainer.Child = letter;
        }

        // Minimal rounded active indicator beneath running apps:
        // Solid accent pill when focused, solid dot when running on current workspace,
        // subtle hollow ring when a pinned app is running on another workspace.
        var dot = new Border
        {
            Width = app.IsFocused ? 14 : app.IsRunningOnOtherWorkspace ? 5 : 4,
            Height = app.IsRunningOnOtherWorkspace ? 5 : 3.5,
            CornerRadius = new CornerRadius(app.IsRunningOnOtherWorkspace ? 2.5 : 1.75),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 1),
            BorderThickness = new Thickness(app.IsRunningOnOtherWorkspace ? 1 : 0),
            Opacity = app.IsRunning ? 1.0 : app.IsRunningOnOtherWorkspace ? 0.62 : 0.0
        };
        if (app.IsRunningOnOtherWorkspace)
        {
            dot.Background = Brushes.Transparent;
            dot.SetResourceReference(Border.BorderBrushProperty, "TextSecondaryBrush");
        }
        else
        {
            dot.SetResourceReference(Border.BackgroundProperty, app.IsFocused ? "AccentBrush" : "TextSecondaryBrush");
        }

        outer.Children.Add(iconContainer);
        outer.Children.Add(dot);

        var tileState = new DockTileAnimState(tileIndex, outer, scale, translate, new DampedSpring(0.0, SpringConfig.DockLift), label);
        _tileStates.Add(tileState);

        outer.MouseEnter += (_, _) =>
        {
            ApplyWaveMagnification(enableMagnify ? tileIndex : -2, tileState);
        };

        outer.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
                _runningApps.LaunchNewInstance(app);
            else
                _runningApps.ActivateOrLaunch(app);
        };

        outer.MouseDown += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Middle)
            {
                e.Handled = true;
                _runningApps.LaunchNewInstance(app);
            }
        };

        outer.ContextMenu = BuildContextMenu(app);
        return outer;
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
        {
            settings.Dock.PinnedApps.RemoveAll(p => string.Equals(p.Id, app.Id, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            settings.Dock.PinnedApps.Add(new PinnedAppEntry(app.Id, app.Name, app.ExecutablePath, app.Arguments));
        }
        _settingsStore.Save(settings);
    }

    private void EvaluateVisibility()
    {
        if (!IsVisible || _isFullscreenHidden)
            return;

        var mode = _settingsStore.Current.Dock.VisibilityMode;
        if (mode == DockVisibilityMode.AlwaysVisible)
        {
            UpdateDockSlide(show: true);
            return;
        }

        // Check whether cursor is hugging the bottom 8px trigger edge
        bool cursorAtBottomEdge = IsCursorAtBottomTriggerEdge();
        if (_isPointerOverDock || cursorAtBottomEdge)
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
        int dockBandPx = _settingsStore.Current.Dock.IconSizePx + _settingsStore.Current.Dock.BottomMarginPx + 26;
        bool overlapping = _runningApps.IsActiveWindowOverlappingBottomZone(dockBandPx);
        UpdateDockSlide(show: !overlapping);
    }

    private bool IsCursorAtBottomTriggerEdge() =>
        _runningApps.IsCursorAtBottomEdge(thresholdPx: 6);

    private void ApplyWaveMagnification(int activeIndex, DockTileAnimState? activeTile)
    {
        _hoveredTileIndex = activeIndex;
        foreach (var tile in _tileStates)
        {
            double targetWeight = 0.0;
            if (activeIndex >= 0)
            {
                int dist = Math.Abs(tile.Index - activeIndex);
                targetWeight = dist switch
                {
                    0 => 1.0,
                    1 => 0.42,
                    2 => 0.14,
                    _ => 0.0
                };
            }

            var t = tile;
            _springHost.Animate(t.Spring, targetWeight, p =>
            {
                double s = 1.0 + (0.24 * p);
                t.Scale.ScaleX = s;
                t.Scale.ScaleY = s;
                t.Translate.Y = -7.0 * p;
            }, SpringConfig.DockLift);
        }

        // Animate floating Tahoe glass label pill directly above hovered icon
        if (activeTile is not null)
        {
            _hoverPillText.Text = activeTile.Label;
            _springHost.Animate(_hoverPillSpring, 1.0, p =>
            {
                _hoverPill.Opacity = Math.Clamp(p, 0, 1);
                _hoverPillTransform.Y = 6.0 * (1.0 - p);
            }, SpringConfig.FlyoutOpen);
        }
        else
        {
            _springHost.Animate(_hoverPillSpring, 0.0, p =>
            {
                _hoverPill.Opacity = Math.Clamp(p, 0, 1);
                _hoverPillTransform.Y = 6.0 * (1.0 - p);
            }, SpringConfig.FlyoutClose);
        }
    }

    private void UpdateDockSlide(bool show)
    {
        bool shouldHide = !show;
        if (shouldHide == _isDodgedHidden)
            return;

        _isDodgedHidden = shouldHide;
        double hideOffset = Math.Max(82, ActualHeight + 12);

        _springHost.Animate(
            _visibilitySpring,
            target: show ? 1.0 : 0.0,
            onUpdate: p =>
            {
                double clamped = Math.Clamp(p, 0.0, 1.04);
                _dockSlideTransform.Y = (1.0 - clamped) * hideOffset;
                double s = 0.94 + (0.06 * clamped);
                _dockSlideScale.ScaleX = s;
                _dockSlideScale.ScaleY = s;
                _dockCapsule.Opacity = Math.Clamp(0.15 + (0.85 * clamped), 0.0, 1.0);
            },
            config: SpringConfig.DockSlide);
    }

    private sealed record DockTileAnimState(
        int Index,
        Grid Host,
        ScaleTransform Scale,
        TranslateTransform Translate,
        DampedSpring Spring,
        string Label);

    public void RepositionCentered()
    {
        double screenWidth = SystemParameters.PrimaryScreenWidth;
        double screenHeight = SystemParameters.PrimaryScreenHeight;
        double width = ActualWidth > 0 ? ActualWidth : 280;
        double height = ActualHeight > 0 ? ActualHeight : 88;
        int bottomMargin = Math.Clamp(_settingsStore.Current.Dock.BottomMarginPx, 0, 32);

        Left = (screenWidth - width) / 2.0;
        Top = screenHeight - height + 10 - bottomMargin;
    }

    public void Dispose()
    {
        _dodgeTimer.Stop();
        _runningApps.AppsChanged -= OnAppsChanged;
        _settingsStore.SettingsChanged -= OnSettingsChanged;
        _springHost.Dispose();
        Dispatcher.Invoke(() =>
        {
            if (IsLoaded) Close();
        });
    }
}
