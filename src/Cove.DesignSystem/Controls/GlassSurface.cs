using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace Cove.DesignSystem.Controls;

/// <summary>
/// Cove Indirect Glass glass container with concentric geometry, 1px directional specular rim,
/// subtle top catch-light, and soft offset shadow.
/// </summary>
public sealed class GlassSurface : ContentControl
{
    public static readonly DependencyProperty CornerRadiusProperty =
        DependencyProperty.Register(nameof(CornerRadius), typeof(CornerRadius), typeof(GlassSurface),
            new PropertyMetadata(new CornerRadius(16)));

    public static readonly DependencyProperty SurfaceBrushProperty =
        DependencyProperty.Register(nameof(SurfaceBrush), typeof(Brush), typeof(GlassSurface),
            new PropertyMetadata(null));

    public static readonly DependencyProperty ShowElevationShadowProperty =
        DependencyProperty.Register(nameof(ShowElevationShadow), typeof(bool), typeof(GlassSurface),
            new PropertyMetadata(true));

    public CornerRadius CornerRadius
    {
        get => (CornerRadius)GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    public Brush? SurfaceBrush
    {
        get => (Brush?)GetValue(SurfaceBrushProperty);
        set => SetValue(SurfaceBrushProperty, value);
    }

    public bool ShowElevationShadow
    {
        get => (bool)GetValue(ShowElevationShadowProperty);
        set => SetValue(ShowElevationShadowProperty, value);
    }

    private static readonly ControlTemplate SharedTemplate = BuildTemplate();
    private static readonly DropShadowEffect FrozenElevationShadow = CreateFrozenShadow();

    public GlassSurface()
    {
        Focusable = false;
        Template = SharedTemplate;
    }

    private static DropShadowEffect CreateFrozenShadow()
    {
        var fx = new DropShadowEffect
        {
            Color = Colors.Black,
            Direction = 270,
            ShadowDepth = 4,
            BlurRadius = 16,
            Opacity = 0.22
        };
        fx.Freeze();
        return fx;
    }

    private static ControlTemplate BuildTemplate()
    {
        var template = new ControlTemplate(typeof(GlassSurface));

        var outerBorder = new FrameworkElementFactory(typeof(Border));
        outerBorder.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        outerBorder.SetResourceReference(Border.BorderBrushProperty, "SpecularRimBrush");
        outerBorder.SetValue(Border.SnapsToDevicePixelsProperty, true);
        outerBorder.SetBinding(Border.CornerRadiusProperty, new System.Windows.Data.Binding(nameof(CornerRadius))
        {
            RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent
        });
        outerBorder.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding(nameof(SurfaceBrush))
        {
            RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent
        });

        var innerGrid = new FrameworkElementFactory(typeof(Grid));

        // 1px subtle top catch-light reflection inside the glass
        var topHighlight = new FrameworkElementFactory(typeof(Border));
        topHighlight.SetValue(FrameworkElement.HeightProperty, 1.0);
        topHighlight.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Top);
        topHighlight.SetValue(FrameworkElement.MarginProperty, new Thickness(12, 0, 12, 0));
        topHighlight.SetResourceReference(Border.BackgroundProperty, "SpecularTopCatchBrush");
        topHighlight.SetValue(UIElement.IsHitTestVisibleProperty, false);

        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetBinding(FrameworkElement.MarginProperty, new System.Windows.Data.Binding(nameof(Padding))
        {
            RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent
        });

        innerGrid.AppendChild(topHighlight);
        innerGrid.AppendChild(presenter);
        outerBorder.AppendChild(innerGrid);
        template.VisualTree = outerBorder;
        template.Seal();

        return template;
    }

    protected override void OnInitialized(EventArgs e)
    {
        base.OnInitialized(e);
        if (SurfaceBrush is null)
            SetResourceReference(SurfaceBrushProperty, "GlassFlyoutFill");

        if (ShowElevationShadow)
            Effect = FrozenElevationShadow;
    }
}
