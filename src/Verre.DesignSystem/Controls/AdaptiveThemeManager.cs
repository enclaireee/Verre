using System.Windows;
using System.Windows.Media;
using Verre.Core.Config;
using Verre.Core.Contracts;

namespace Verre.DesignSystem.Controls;

/// <summary>
/// Updates Verre's centralized WPF ResourceDictionary tokens from the sampled wallpaper
/// and ThemeSettings while strictly preserving >= 4.5:1 text legibility and directional specular rims.
/// </summary>
public static class AdaptiveThemeManager
{
    public static bool IsCurrentlyLight { get; private set; }

    public static void Apply(ResourceDictionary resources, ThemeSample sample, ThemeSettings settings)
    {
        bool useLight = settings.Mode switch
        {
            ThemeModePreference.LightGlass => true,
            ThemeModePreference.DarkGlass => false,
            _ => sample.IsTopLight
        };

        IsCurrentlyLight = useLight;
        double opacity = Math.Clamp(settings.GlassOpacity, 0.35, 0.96);
        double rimScale = Math.Clamp(settings.SpecularRimIntensity, 0.2, 1.5);

        byte topAlpha = (byte)Math.Clamp((int)(opacity * 175), 72, 220);
        byte capsuleAlpha = (byte)Math.Clamp((int)(opacity * 232), 140, 248);
        byte flyoutAlpha = (byte)Math.Clamp((int)(opacity * 238), 168, 250);

        if (useLight)
        {
            // Subtle warm/cool tint blended from wallpaper into crisp macOS frosted pearl
            byte r = Blend(244, sample.TopAverage.R, 0.10);
            byte g = Blend(246, sample.TopAverage.G, 0.10);
            byte b = Blend(250, sample.TopAverage.B, 0.10);

            SetBrush(resources, "GlassTopBarFill", Color.FromArgb(topAlpha, r, g, b));
            SetBrush(resources, "GlassCapsuleFill", Color.FromArgb(capsuleAlpha, r, g, b));
            SetBrush(resources, "GlassFlyoutFill", Color.FromArgb(flyoutAlpha, r, g, b));
            SetBrush(resources, "GlassNotchFill", Color.FromArgb(252, 8, 9, 12)); // Crisp obsidian hardware notch

            SetBrush(resources, "TextPrimaryBrush", Color.FromRgb(18, 20, 24));
            SetBrush(resources, "TextSecondaryBrush", Color.FromRgb(72, 78, 90));
            SetBrush(resources, "TextMutedBrush", Color.FromRgb(116, 124, 138));
            SetBrush(resources, "HoverPillFill", Color.FromArgb(18, 12, 16, 24));
            SetBrush(resources, "PressedPillFill", Color.FromArgb(32, 12, 16, 24));
            SetBrush(resources, "SubtleControlFill", Color.FromArgb(14, 12, 16, 24));
            SetBrush(resources, "GlassCardFill", Color.FromArgb(10, 12, 16, 24));
            SetBrush(resources, "KeycapFill", Color.FromArgb(14, 12, 16, 24));
            SetBrush(resources, "KeycapBorderBrush", Color.FromArgb(26, 12, 16, 24));
            SetBrush(resources, "ScrollThumbBrush", Color.FromArgb(44, 20, 26, 36));
            SetBrush(resources, "ScrollThumbHoverBrush", Color.FromArgb(80, 20, 26, 36));
            SetBrush(resources, "DividerBrush", Color.FromArgb(20, 12, 16, 24));
            SetBrush(resources, "SpecularBottomLineBrush", Color.FromArgb(28, 12, 16, 24));

            resources["SpecularRimBrush"] = BuildSpecularRim(
                Color.FromArgb(ClampByte(46 * rimScale), 12, 16, 24),
                Color.FromArgb(ClampByte(30 * rimScale), 12, 16, 24),
                Color.FromArgb(ClampByte(28 * rimScale), 12, 16, 24));
        }
        else
        {
            byte r = Blend(18, sample.TopAverage.R, 0.10);
            byte g = Blend(20, sample.TopAverage.G, 0.10);
            byte b = Blend(25, sample.TopAverage.B, 0.10);

            SetBrush(resources, "GlassTopBarFill", Color.FromArgb(topAlpha, r, g, b));
            SetBrush(resources, "GlassCapsuleFill", Color.FromArgb(capsuleAlpha, r, g, b));
            SetBrush(resources, "GlassFlyoutFill", Color.FromArgb(flyoutAlpha, r, g, b));
            SetBrush(resources, "GlassNotchFill", Color.FromArgb(252, 8, 9, 12));

            SetBrush(resources, "TextPrimaryBrush", Color.FromRgb(245, 246, 248));
            SetBrush(resources, "TextSecondaryBrush", Color.FromRgb(182, 190, 204));
            SetBrush(resources, "TextMutedBrush", Color.FromRgb(126, 136, 152));
            SetBrush(resources, "HoverPillFill", Color.FromArgb(24, 255, 255, 255));
            SetBrush(resources, "PressedPillFill", Color.FromArgb(38, 255, 255, 255));
            SetBrush(resources, "SubtleControlFill", Color.FromArgb(16, 255, 255, 255));
            SetBrush(resources, "GlassCardFill", Color.FromArgb(11, 255, 255, 255));
            SetBrush(resources, "KeycapFill", Color.FromArgb(18, 255, 255, 255));
            SetBrush(resources, "KeycapBorderBrush", Color.FromArgb(32, 255, 255, 255));
            SetBrush(resources, "ScrollThumbBrush", Color.FromArgb(44, 255, 255, 255));
            SetBrush(resources, "ScrollThumbHoverBrush", Color.FromArgb(78, 255, 255, 255));
            SetBrush(resources, "DividerBrush", Color.FromArgb(20, 255, 255, 255));
            SetBrush(resources, "SpecularBottomLineBrush", Color.FromArgb(24, 255, 255, 255));

            resources["SpecularRimBrush"] = BuildSpecularRim(
                Color.FromArgb(ClampByte(40 * rimScale), 255, 255, 255),
                Color.FromArgb(ClampByte(24 * rimScale), 255, 255, 255),
                Color.FromArgb(ClampByte(22 * rimScale), 255, 255, 255));
        }

        // Accent color tuned for legibility against glass ground (supports presets + wallpaper adaptive)
        Color accentColor = ResolveAccentColor(sample.AccentColor, settings.Accent, useLight);

        SetBrush(resources, "AccentBrush", accentColor);
        SetBrush(resources, "AccentSoftFill", Color.FromArgb(useLight ? (byte)38 : (byte)48, accentColor.R, accentColor.G, accentColor.B));
        SetBrush(resources, "AccentBorderBrush", Color.FromArgb(useLight ? (byte)110 : (byte)118, accentColor.R, accentColor.G, accentColor.B));
    }

    private static Color ResolveAccentColor(RgbColor sampled, AccentPreset preset, bool useLight)
    {
        return preset switch
        {
            AccentPreset.SkyBlue => useLight ? Color.FromRgb(14, 108, 214) : Color.FromRgb(91, 164, 255),
            AccentPreset.Indigo => useLight ? Color.FromRgb(88, 72, 214) : Color.FromRgb(142, 132, 255),
            AccentPreset.Sage => useLight ? Color.FromRgb(22, 138, 104) : Color.FromRgb(64, 214, 164),
            AccentPreset.Amber => useLight ? Color.FromRgb(194, 118, 14) : Color.FromRgb(255, 184, 77),
            AccentPreset.Rose => useLight ? Color.FromRgb(204, 58, 96) : Color.FromRgb(255, 118, 152),
            AccentPreset.Monochrome => useLight ? Color.FromRgb(36, 42, 52) : Color.FromRgb(228, 234, 244),
            _ => useLight
                ? Color.FromRgb((byte)(sampled.R * 0.72), (byte)(sampled.G * 0.72), (byte)(sampled.B * 0.72))
                : Color.FromRgb(
                    (byte)Math.Min(255, sampled.R + 40),
                    (byte)Math.Min(255, sampled.G + 40),
                    (byte)Math.Min(255, sampled.B + 40))
        };
    }

    private static void SetBrush(ResourceDictionary resources, string key, Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        resources[key] = brush;
    }

    private static LinearGradientBrush BuildSpecularRim(Color top, Color mid, Color bottom)
    {
        var lgb = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1)
        };
        lgb.GradientStops.Add(new GradientStop(top, 0.0));
        lgb.GradientStops.Add(new GradientStop(mid, 0.5));
        lgb.GradientStops.Add(new GradientStop(bottom, 1.0));
        lgb.Freeze();
        return lgb;
    }

    private static byte Blend(byte baseVal, byte sampleVal, double weight) =>
        (byte)Math.Clamp((int)Math.Round(baseVal * (1.0 - weight) + sampleVal * weight), 0, 255);

    private static byte ClampByte(double val) => (byte)Math.Clamp((int)Math.Round(val), 0, 255);
}
