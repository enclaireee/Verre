using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using Verre.Core.Physics;
using Verre.DesignSystem.Motion;

namespace Verre.DesignSystem.Controls;

/// <summary>
/// Hardware-accelerated macOS-style Menu Bar flyout backed by real Windows 11 DWM Acrylic blur,
/// native DWMWCP_ROUND rounded corners, crisp 1px architectural hairline rim, and 120Hz spring physics.
/// </summary>
public abstract class FluidFlyoutWindow : Window
{
    private readonly SpringHost _springHost = new();
    private readonly DampedSpring _progressSpring = new(0.0, SpringConfig.FlyoutOpen);
    private readonly TranslateTransform _translate = new(0, -6);
    private readonly ScaleTransform _scale = new(0.97, 0.97);
    private readonly Border _rimBorder;
    private readonly ContentPresenter _contentHost;
    private bool _isClosingAnimated;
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

        _rimBorder = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12),
            SnapsToDevicePixels = true,
            Child = _contentHost
        };
        _rimBorder.SetResourceReference(Border.BorderBrushProperty, "SpecularRimBrush");
        _rimBorder.SetResourceReference(Border.BackgroundProperty, "GlassFlyoutFill");

        Content = _rimBorder;

        SourceInitialized += (_, _) => ApplyNativeBackdrop();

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
        if (_customSurfaceBrush is not null)
        {
            WindowEffectsBridge.Current.EnableAcrylicBlur(hwnd, 224, 10, 12, 16);
        }
        else if (light)
        {
            WindowEffectsBridge.Current.EnableAcrylicBlur(hwnd, 226, 244, 246, 250);
            _rimBorder.Background = new SolidColorBrush(Color.FromArgb(62, 248, 250, 255));
        }
        else
        {
            WindowEffectsBridge.Current.EnableAcrylicBlur(hwnd, 212, 16, 18, 24);
            _rimBorder.Background = new SolidColorBrush(Color.FromArgb(72, 12, 14, 20));
        }
    }

    public void ShowAnchoredBelow(double anchorCenterX, double topBarBottomY, SpringConfig? openConfig = null)
    {
        _isClosingAnimated = false;
        Opacity = 0.01;
        if (!IsVisible)
            Show();

        ApplyNativeBackdrop();
        UpdateLayout();

        var mon = WindowEffectsBridge.Current?.GetPrimaryMonitor();
        double scale = mon is not null ? Math.Max(0.5, mon.DpiScale) : 1.0;
        double minLeft = mon is not null ? (mon.BoundsPx.Left / scale) + 6 : 6;
        double maxRight = mon is not null ? ((mon.BoundsPx.Left + mon.BoundsPx.Width) / scale) - 6 : SystemParameters.PrimaryScreenWidth - 6;

        double width = ActualWidth > 0 ? ActualWidth : Width;
        double left = Math.Clamp(anchorCenterX - (width / 2.0), minLeft, Math.Max(minLeft, maxRight - width));

        Left = left;
        Top = topBarBottomY + 4;
        Activate();

        _progressSpring.SnapTo(0.0);
        _springHost.Animate(
            _progressSpring,
            target: 1.0,
            onUpdate: ApplyProgress,
            config: openConfig ?? SpringConfig.FlyoutOpen);
    }

    public void AnimateClose(SpringConfig? closeConfig = null)
    {
        if (_isClosingAnimated || !IsVisible)
            return;

        _isClosingAnimated = true;
        _springHost.Animate(
            _progressSpring,
            target: 0.0,
            onUpdate: ApplyProgress,
            config: closeConfig ?? SpringConfig.FlyoutClose,
            onCompleted: () =>
            {
                if (_isClosingAnimated)
                {
                    Hide();
                    _isClosingAnimated = false;
                }
            });
    }

    private void ApplyProgress(double p)
    {
        double clamped = Math.Clamp(p, 0.0, 1.04);
        Opacity = Math.Clamp(clamped, 0.0, 1.0);
        _translate.Y = -8.0 * (1.0 - clamped);
        double s = 0.965 + (0.035 * clamped);
        _scale.ScaleX = s;
        _scale.ScaleY = s;
    }

    protected override void OnClosed(EventArgs e)
    {
        _springHost.Dispose();
        base.OnClosed(e);
    }
}
