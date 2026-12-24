using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Verre.Core.Physics;
using Verre.DesignSystem.Motion;

namespace Verre.DesignSystem.Controls;

/// <summary>
/// Base window for all top-bar flyouts (Living Notch expansion, Control Center, Active App menu).
/// Provides concentric Liquid Rim chrome, interruptible damped-spring entrance/exit, and click-outside dismissal.
/// </summary>
public abstract class FluidFlyoutWindow : Window
{
    private readonly SpringHost _springHost = new();
    private readonly DampedSpring _progressSpring = new(0.0, SpringConfig.FlyoutOpen);
    private readonly TranslateTransform _translate = new(0, -10);
    private readonly ScaleTransform _scale = new(0.96, 0.96);
    private readonly GlassSurface _surface;
    private bool _isClosingAnimated;
    private bool _closeOnDeactivate = true;

    public bool CloseOnDeactivate
    {
        get => _closeOnDeactivate;
        set => _closeOnDeactivate = value;
    }

    protected FluidFlyoutWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;

        var transformGroup = new TransformGroup();
        transformGroup.Children.Add(_scale);
        transformGroup.Children.Add(_translate);

        _surface = new GlassSurface
        {
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(12),
            Margin = new Thickness(16, 4, 16, 22), // Breathing room for soft elevation shadow
            RenderTransform = transformGroup,
            RenderTransformOrigin = new Point(0.5, 0.0),
            Opacity = 0
        };

        Content = _surface;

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
        _surface.Content = content;
        if (cornerRadius is { } cr) _surface.CornerRadius = cr;
        if (padding is { } pad) _surface.Padding = pad;
        if (surfaceBrush is not null) _surface.SurfaceBrush = surfaceBrush;
    }

    public void ShowAnchoredBelow(double anchorCenterX, double topBarBottomY, SpringConfig? openConfig = null)
    {
        _isClosingAnimated = false;
        UpdateLayout();

        // Show briefly off-opacity so WPF measures ActualWidth accurately
        Opacity = 1;
        if (!IsVisible)
            Show();

        UpdateLayout();

        double workWidth = SystemParameters.PrimaryScreenWidth;
        double width = ActualWidth > 0 ? ActualWidth : Width;
        double left = Math.Clamp(anchorCenterX - (width / 2.0), 4, Math.Max(4, workWidth - width - 4));

        Left = left;
        Top = topBarBottomY + 2;
        Activate();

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
        double clamped = Math.Clamp(p, 0.0, 1.06);
        _surface.Opacity = Math.Clamp(clamped, 0.0, 1.0);
        _translate.Y = -12.0 * (1.0 - clamped);
        double s = 0.94 + (0.06 * clamped);
        _scale.ScaleX = s;
        _scale.ScaleY = s;
    }

    protected override void OnClosed(EventArgs e)
    {
        _springHost.Dispose();
        base.OnClosed(e);
    }
}
