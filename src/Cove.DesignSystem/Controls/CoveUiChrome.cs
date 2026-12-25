using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Cove.DesignSystem.Controls;

/// <summary>
/// Shared Cove Indirect Glass UI micro-primitives: tactile keyboard keycaps, shortcut legend bars,
/// true Geometry-clipped rounded/circular image frames (fixing WPF Border.ClipToBounds corner bleed),
/// section headers, and hairline dividers.
/// </summary>
public static class CoveUiChrome
{
    public static Border MakeKeycap(string keyText)
    {
        var tb = new TextBlock
        {
            Text = keyText,
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        tb.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        tb.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

        // Tactile physical keycap with 1px top/side rim and 2px bottom bevel
        var cap = new Border
        {
            MinWidth = 20,
            Height = 18,
            Padding = new Thickness(5, 0, 5, 0),
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1, 1, 1, 2),
            VerticalAlignment = VerticalAlignment.Center,
            SnapsToDevicePixels = true,
            Child = tb
        };
        cap.SetResourceReference(Border.BackgroundProperty, "KeycapFill");
        cap.SetResourceReference(Border.BorderBrushProperty, "KeycapBorderBrush");
        return cap;
    }

    public static StackPanel MakeKeycapLegend(params (string Key, string Label)[] hints)
    {
        var strip = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        for (int i = 0; i < hints.Length; i++)
        {
            var (key, label) = hints[i];
            var pair = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(i == 0 ? 0 : 12, 0, 0, 0)
            };

            pair.Children.Add(MakeKeycap(key));

            var lbl = new TextBlock
            {
                Text = label,
                FontSize = 11,
                Margin = new Thickness(4, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            lbl.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
            lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            pair.Children.Add(lbl);

            strip.Children.Add(pair);
        }

        return strip;
    }

    public static Border MakeSquircleIconBadge(UIElement icon, double size = 32, double cornerRadius = 6)
    {
        var badge = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(cornerRadius),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            SnapsToDevicePixels = true,
            Child = icon
        };
        badge.SetResourceReference(Border.BackgroundProperty, "GlassCardFill");
        badge.SetResourceReference(Border.BorderBrushProperty, "DividerBrush");
        return badge;
    }

    /// <summary>
    /// Attaches a live RectangleGeometry clip synced to ActualWidth/ActualHeight so child Images
    /// never bleed square 90-degree corners outside a rounded Border in WPF.
    /// </summary>
    public static void AttachRoundedClip(FrameworkElement element, double cornerRadius)
    {
        void UpdateClip()
        {
            double w = element.ActualWidth > 0 ? element.ActualWidth : (double.IsNaN(element.Width) ? 0 : element.Width);
            double h = element.ActualHeight > 0 ? element.ActualHeight : (double.IsNaN(element.Height) ? 0 : element.Height);
            if (w <= 0 || h <= 0) return;
            var geom = new RectangleGeometry(new Rect(0, 0, w, h), cornerRadius, cornerRadius);
            geom.Freeze();
            element.Clip = geom;
        }

        element.SizeChanged += (_, _) => UpdateClip();
        UpdateClip();
    }

    /// <summary>
    /// Attaches a true circular EllipseGeometry clip (fixes square pixel bleed in circular loupes/avatars).
    /// </summary>
    public static void AttachCircularClip(FrameworkElement element)
    {
        void UpdateClip()
        {
            double w = element.ActualWidth > 0 ? element.ActualWidth : (double.IsNaN(element.Width) ? 0 : element.Width);
            double h = element.ActualHeight > 0 ? element.ActualHeight : (double.IsNaN(element.Height) ? 0 : element.Height);
            if (w <= 0 || h <= 0) return;
            var geom = new EllipseGeometry(new Point(w / 2.0, h / 2.0), w / 2.0, h / 2.0);
            geom.Freeze();
            element.Clip = geom;
        }

        element.SizeChanged += (_, _) => UpdateClip();
        UpdateClip();
    }

    public static Border MakeHairlineDivider(double verticalMargin = 8, double horizontalMargin = 0)
    {
        var b = new Border
        {
            Height = 1,
            Margin = new Thickness(horizontalMargin, verticalMargin, horizontalMargin, verticalMargin),
            SnapsToDevicePixels = true
        };
        b.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
        return b;
    }

    public static TextBlock MakeSectionLabel(string text, Thickness? margin = null)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Margin = margin ?? new Thickness(0, 0, 0, 8)
        };
        tb.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        tb.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        return tb;
    }
}
