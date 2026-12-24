using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Verre.DesignSystem.Controls;

/// <summary>
/// Shared Tahoe Liquid Rim UI micro-primitives: keyboard keycap pills, squircle icon badges,
/// and shortcut legend bars used consistently across Spotlight, Alt+Tab, Clipboard, and Scratchpad.
/// </summary>
public static class VerreUiChrome
{
    public static Border MakeKeycap(string keyText)
    {
        var tb = new TextBlock
        {
            Text = keyText,
            FontSize = 9.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        tb.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        tb.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

        var cap = new Border
        {
            MinWidth = 18,
            Height = 17,
            Padding = new Thickness(5, 0, 5, 0),
            CornerRadius = new CornerRadius(4.5),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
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
                FontSize = 10.5,
                Margin = new Thickness(5, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            lbl.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
            lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            pair.Children.Add(lbl);

            strip.Children.Add(pair);
        }

        return strip;
    }

    public static Border MakeSquircleIconBadge(UIElement icon, double size = 32, double cornerRadius = 8)
    {
        var badge = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(cornerRadius),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = icon
        };
        badge.SetResourceReference(Border.BackgroundProperty, "GlassCardFill");
        badge.SetResourceReference(Border.BorderBrushProperty, "DividerBrush");
        return badge;
    }
}
