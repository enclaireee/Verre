using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using Cove.Core.Physics;
using Cove.DesignSystem.Motion;

namespace Cove.DesignSystem.Controls;

public enum FlyoutAnchorAlignment
{
    Left,
    Center,
    Right
}

/// <summary>
/// Hardware-accelerated macOS-style Menu Bar flyout backed by real Windows 11 DWM Acrylic blur,
/// native DWMWCP_ROUND 8px rounded corners, crisp 1px architectural specular rim + top catch-light,
/// edge-accurate trigger anchoring, and 120Hz spring physics.
/// </summary>
public abstract class FluidFlyoutWindow : Window
{
    private readonly SpringHost _springHost = new();
    private readonly DampedSpring _progressSpring = new(0.0, SpringConfig.FlyoutOpen);
    private readonly TranslateTransform _translate = new(0, -6);
    private readonly ScaleTransform _scale = new(0.972, 0.972);
    private readonly Border _rimBorder;
    private readonly ContentPresenter _contentHost;
    private bool _isClosingAnimated;
    private bool _isClosed;
    private bool _closeOnDeactivate = true;
    private Brush? _customSurfaceBrush;

    public bool CloseOnDeactivate
    {
        get => _closeOnDeactivate;
        set => _closeOnDeactivate = value;
    }

    protected FluidFlyoutWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = false;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Auto);

        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            CornerRadius = new CornerRadius(0),
            GlassFrameThickness = new Thickness(-1),
            ResizeBorderThickness = new Thickness(0),
            UseAeroCaptionButtons = false
        });

        var transformGroup = new TransformGroup();
        transformGroup.Children.Add(_scale);
        transformGroup.Children.Add(_translate);

        _contentHost = new ContentPresenter
        {
            RenderTransform = transformGroup,
            RenderTransformOrigin = new Point(0.5, 0.0)
        };

        var topCatch = new Border
        {
            Height = 1,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(12, 0, 12, 0),
            IsHitTestVisible = false
        };
        topCatch.SetResourceReference(Border.BackgroundProperty, "SpecularTopCatchBrush");

        var chromeGrid = new Grid();
        chromeGrid.Children.Add(_contentHost);
        chromeGrid.Children.Add(topCatch);

        _rimBorder = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12),
            SnapsToDevicePixels = true,
            Child = chromeGrid
        };
        _rimBorder.SetResourceReference(Border.BorderBrushProperty, "SpecularRimBrush");
        _rimBorder.SetResourceReference(Border.BackgroundProperty, "GlassFlyoutFill");

        Content = _rimBorder;

        SourceInitialized += (_, _) => ApplyNativeBackdrop();
        AdaptiveThemeManager.ThemeApplied += OnThemeApplied;

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
                AnimateClose();
        };

        Deactivated += (_, _) =>
        {
            if (_closeOnDeactivate)
                AnimateClose();
        };
    }

    private void OnThemeApplied(object? sender, EventArgs e)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (IsLoaded && IsVisible)
                ApplyNativeBackdrop();
        });
    }

    protected void SetFlyoutContent(UIElement content, CornerRadius? cornerRadius = null, Thickness? padding = null, Brush? surfaceBrush = null)
    {
        _contentHost.Content = content;
        if (padding is { } pad) _rimBorder.Padding = pad;
        if (surfaceBrush is not null)
        {
            _customSurfaceBrush = surfaceBrush;
            _rimBorder.Background = surfaceBrush;
        }
        // OS DWMWCP_ROUND natively rounds the outer window edge cleanly at 8px
        _rimBorder.CornerRadius = new CornerRadius(8);
    }

    private void ApplyNativeBackdrop()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0 || WindowEffectsBridge.Current is null) return;

        WindowEffectsBridge.Current.ApplyToolWindowStyle(hwnd, noActivate: false);
        WindowEffectsBridge.Current.SetRoundedCorners(hwnd, round: true);

        bool light = AdaptiveThemeManager.IsCurrentlyLight;
        double opacityFactor = Math.Clamp(AdaptiveThemeManager.CurrentGlassOpacity / 0.78, 0.55, 1.22);
        Color tint = AdaptiveThemeManager.CurrentGlassTint;

        if (_customSurfaceBrush is not null)
        {
            WindowEffectsBridge.Current.EnableAcrylicBlur(hwnd, 224, 10, 12, 16);
        }
        else if (light)
        {
            byte acAlpha = (byte)Math.Clamp((int)Math.Round(226 * opacityFactor), 156, 248);
            byte veilAlpha = (byte)Math.Clamp((int)Math.Round(60 * opacityFactor), 36, 128);
            WindowEffectsBridge.Current.EnableAcrylicBlur(hwnd, acAlpha, tint.R, tint.G, tint.B);
            var brush = new SolidColorBrush(Color.FromArgb(veilAlpha, tint.R, tint.G, tint.B));
            brush.Freeze();
            _rimBorder.Background = brush;
        }
        else
        {
            byte acAlpha = (byte)Math.Clamp((int)Math.Round(216 * opacityFactor), 148, 246);
            byte veilAlpha = (byte)Math.Clamp((int)Math.Round(72 * opacityFactor), 42, 144);
            WindowEffectsBridge.Current.EnableAcrylicBlur(hwnd, acAlpha, tint.R, tint.G, tint.B);
            var brush = new SolidColorBrush(Color.FromArgb(veilAlpha, tint.R, tint.G, tint.B));
            brush.Freeze();
            _rimBorder.Background = brush;
        }
    }

    public void ShowAnchoredBelow(
        double anchorX,
        double topBarBottomY,
        FlyoutAnchorAlignment alignment = FlyoutAnchorAlignment.Center,
        SpringConfig? openConfig = null)
    {
        _isClosingAnimated = false;
        Opacity = 0.01;
        if (!IsVisible)
            Show();

        ApplyNativeBackdrop();
        UpdateLayout();

        var mon = WindowEffectsBridge.Current?.GetPrimaryMonitor();
        double scale = mon is not null ? Math.Max(0.5, mon.DpiScale) : 1.0;
        double minLeft = mon is not null ? (mon.BoundsPx.Left / scale) + 8 : 8;
        double maxRight = mon is not null ? ((mon.BoundsPx.Left + mon.BoundsPx.Width) / scale) - 8 : SystemParameters.PrimaryScreenWidth - 8;

        double width = ActualWidth > 0 ? ActualWidth : Width;
        double desiredLeft = alignment switch
        {
            FlyoutAnchorAlignment.Left => anchorX,
            FlyoutAnchorAlignment.Right => anchorX - width,
            _ => anchorX - (width / 2.0)
        };

        Left = Math.Round(Math.Clamp(desiredLeft, minLeft, Math.Max(minLeft, maxRight - width)));
        Top = Math.Round(topBarBottomY + 6);
        Activate();

        _progressSpring.SnapTo(0.0);
        _springHost.Animate(
            _progressSpring,
            target: 1.0,
            onUpdate: ApplyProgress,
            config: openConfig ?? SpringConfig.FlyoutOpen);
    }

    /// <summary>
    /// Helper that computes device-independent trigger edge coordinates for clean flyout anchoring.
    /// </summary>
    public static (double AnchorX, double BottomY) GetAnchorPoint(FrameworkElement trigger, FlyoutAnchorAlignment alignment)
    {
        double localX = alignment switch
        {
            FlyoutAnchorAlignment.Left => 0.0,
            FlyoutAnchorAlignment.Right => trigger.ActualWidth,
            _ => trigger.ActualWidth / 2.0
        };
        var screenPt = trigger.PointToScreen(new Point(localX, trigger.ActualHeight));
        var source = PresentationSource.FromVisual(trigger);
        double dpiX = source?.CompositionTarget?.TransformFromDevice.M11 ?? 1.0;
        double dpiY = source?.CompositionTarget?.TransformFromDevice.M22 ?? 1.0;
        return (screenPt.X * dpiX, screenPt.Y * dpiY);
    }

    public void AnimateClose(SpringConfig? closeConfig = null)
    {
        if (_isClosingAnimated || _isClosed || !IsVisible)
            return;

        _isClosingAnimated = true;
        _springHost.Animate(
            _progressSpring,
            target: 0.0,
            onUpdate: ApplyProgress,
            config: closeConfig ?? SpringConfig.FlyoutClose,
            onCompleted: () =>
            {
                if (_isClosingAnimated && !_isClosed)
                {
                    _isClosingAnimated = false;
                    try { Close(); }
                    catch { Hide(); }
                }
            });
    }

    private void ApplyProgress(double p)
    {
        double clamped = Math.Clamp(p, 0.0, 1.03);
        Opacity = Math.Clamp(clamped, 0.0, 1.0);
        _translate.Y = -6.0 * (1.0 - clamped);
        double s = 0.972 + (0.028 * clamped);
        _scale.ScaleX = s;
        _scale.ScaleY = s;
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        _isClosingAnimated = false;
        AdaptiveThemeManager.ThemeApplied -= OnThemeApplied;
        _springHost.Dispose();
        base.OnClosed(e);
    }
}
