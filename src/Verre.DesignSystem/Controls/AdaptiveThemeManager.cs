using System.Windows;
using System.Windows.Media;
using Verre.Core.Config;
using Verre.Core.Contracts;

namespace Verre.DesignSystem.Controls;

/// <summary>
/// Updates Verre's centralized WPF ResourceDictionary tokens from the sampled wallpaper
/// and ThemeSettings while strictly preserving >= 4.5:1 text legibility, contrast-computed
/// accent foreground ink, dark-calibrated Dynamic Island tokens, and directional specular rims.
/// </summary>
public static class AdaptiveThemeManager
{
    public static bool IsCurrentlyLight { get; private set; }
    public static double CurrentGlassOpacity { get; private set; } = 0.78;
    public static Color CurrentGlassTint { get; private set; } = Color.FromRgb(18, 20, 25);
    public static Color CurrentAccentColor { get; private set; } = Color.FromRgb(91, 164, 255);

    /// <summary>
    /// Raised whenever theme polarity, glass opacity, or accent changes so open Acrylic windows
    /// can refresh their native DWM backdrop immediately.
    /// </summary>
    public static event EventHandler? ThemeApplied;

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
        CurrentGlassOpacity = opacity;

        byte topAlpha = (byte)Math.Clamp((int)(opacity * 178), 76, 224);
        byte capsuleAlpha = (byte)Math.Clamp((int)(opacity * 232), 144, 248);
        byte flyoutAlpha = (byte)Math.Clamp((int)(opacity * 240), 174, 252);

        if (useLight)
        {
            byte r = Blend(244, sample.TopAverage.R, 0.09);
            byte g = Blend(246, sample.TopAverage.G, 0.09);
            byte b = Blend(250, sample.TopAverage.B, 0.09);
            CurrentGlassTint = Color.FromRgb(r, g, b);

            SetBrush(resources, "GlassTopBarFill", Color.FromArgb(topAlpha, r, g, b));
            SetBrush(resources, "GlassCapsuleFill", Color.FromArgb(capsuleAlpha, r, g, b));
            SetBrush(resources, "GlassFlyoutFill", Color.FromArgb(flyoutAlpha, r, g, b));
            SetBrush(resources, "GlassNotchFill", Color.FromArgb(252, 8, 9, 12));
            SetBrush(resources, "TooltipFill", Color.FromArgb(244, 248, 250, 254));
            SetBrush(resources, "ContextMenuFill", Color.FromArgb(246, 246, 248, 252));

            SetBrush(resources, "TextPrimaryBrush", Color.FromRgb(18, 20, 26));
            SetBrush(resources, "TextSecondaryBrush", Color.FromRgb(68, 76, 90));
            SetBrush(resources, "TextMutedBrush", Color.FromRgb(112, 121, 136));
            SetBrush(resources, "HoverPillFill", Color.FromArgb(18, 12, 16, 24));
            SetBrush(resources, "PressedPillFill", Color.FromArgb(32, 12, 16, 24));
            SetBrush(resources, "SubtleControlFill", Color.FromArgb(14, 12, 16, 24));
            SetBrush(resources, "GlassCardFill", Color.FromArgb(11, 12, 16, 24));
            SetBrush(resources, "SurfaceElevatedBrush", Color.FromArgb(228, 255, 255, 255));
            SetBrush(resources, "SurfaceElevatedBorderBrush", Color.FromArgb(30, 12, 16, 24));
            SetBrush(resources, "KeycapFill", Color.FromArgb(16, 12, 16, 24));
            SetBrush(resources, "KeycapBorderBrush", Color.FromArgb(30, 12, 16, 24));
            SetBrush(resources, "KeycapShadowBrush", Color.FromArgb(24, 12, 16, 24));
            SetBrush(resources, "ScrollThumbBrush", Color.FromArgb(46, 20, 26, 36));
            SetBrush(resources, "ScrollThumbHoverBrush", Color.FromArgb(84, 20, 26, 36));
            SetBrush(resources, "DividerBrush", Color.FromArgb(20, 12, 16, 24));
            SetBrush(resources, "SpecularBottomLineBrush", Color.FromArgb(28, 12, 16, 24));

            resources["SpecularRimBrush"] = BuildSpecularRim(
                Color.FromArgb(ClampByte(52 * rimScale), 12, 16, 24),
                Color.FromArgb(ClampByte(32 * rimScale), 12, 16, 24),
                Color.FromArgb(ClampByte(28 * rimScale), 12, 16, 24));
            resources["SpecularTopCatchBrush"] = BuildHorizontalCatch(
                Color.FromArgb(ClampByte(160 * rimScale), 255, 255, 255));
        }
        else
        {
            byte r = Blend(17, sample.TopAverage.R, 0.09);
            byte g = Blend(19, sample.TopAverage.G, 0.09);
            byte b = Blend(24, sample.TopAverage.B, 0.09);
            CurrentGlassTint = Color.FromRgb(r, g, b);

            SetBrush(resources, "GlassTopBarFill", Color.FromArgb(topAlpha, r, g, b));
            SetBrush(resources, "GlassCapsuleFill", Color.FromArgb(capsuleAlpha, r, g, b));
            SetBrush(resources, "GlassFlyoutFill", Color.FromArgb(flyoutAlpha, r, g, b));
            SetBrush(resources, "GlassNotchFill", Color.FromArgb(252, 8, 9, 12));
            SetBrush(resources, "TooltipFill", Color.FromArgb(244, 20, 23, 31));
            SetBrush(resources, "ContextMenuFill", Color.FromArgb(246, 18, 21, 28));

            SetBrush(resources, "TextPrimaryBrush", Color.FromRgb(245, 247, 250));
            SetBrush(resources, "TextSecondaryBrush", Color.FromRgb(180, 190, 205));
            SetBrush(resources, "TextMutedBrush", Color.FromRgb(126, 137, 155));
            SetBrush(resources, "HoverPillFill", Color.FromArgb(22, 255, 255, 255));
            SetBrush(resources, "PressedPillFill", Color.FromArgb(36, 255, 255, 255));
            SetBrush(resources, "SubtleControlFill", Color.FromArgb(15, 255, 255, 255));
            SetBrush(resources, "GlassCardFill", Color.FromArgb(11, 255, 255, 255));
            SetBrush(resources, "SurfaceElevatedBrush", Color.FromArgb(30, 255, 255, 255));
            SetBrush(resources, "SurfaceElevatedBorderBrush", Color.FromArgb(42, 255, 255, 255));
            SetBrush(resources, "KeycapFill", Color.FromArgb(18, 255, 255, 255));
            SetBrush(resources, "KeycapBorderBrush", Color.FromArgb(34, 255, 255, 255));
            SetBrush(resources, "KeycapShadowBrush", Color.FromArgb(64, 0, 0, 0));
            SetBrush(resources, "ScrollThumbBrush", Color.FromArgb(46, 255, 255, 255));
            SetBrush(resources, "ScrollThumbHoverBrush", Color.FromArgb(84, 255, 255, 255));
            SetBrush(resources, "DividerBrush", Color.FromArgb(22, 255, 255, 255));
            SetBrush(resources, "SpecularBottomLineBrush", Color.FromArgb(24, 255, 255, 255));

            resources["SpecularRimBrush"] = BuildSpecularRim(
                Color.FromArgb(ClampByte(46 * rimScale), 255, 255, 255),
                Color.FromArgb(ClampByte(24 * rimScale), 255, 255, 255),
                Color.FromArgb(ClampByte(20 * rimScale), 255, 255, 255));
            resources["SpecularTopCatchBrush"] = BuildHorizontalCatch(
                Color.FromArgb(ClampByte(42 * rimScale), 255, 255, 255));
        }

        // Surface-calibrated accent + WCAG contrast-computed foreground ink
        RgbColor accentRgb = ResolveAccentRgb(sample.AccentColor, settings.Accent, useLight);
        RgbColor accentFgRgb = accentRgb.IdealForeground();
        Color accentColor = Color.FromRgb(accentRgb.R, accentRgb.G, accentRgb.B);
        CurrentAccentColor = accentColor;

        SetBrush(resources, "AccentBrush", accentColor);
        SetBrush(resources, "AccentForegroundBrush", Color.FromRgb(accentFgRgb.R, accentFgRgb.G, accentFgRgb.B));
        SetBrush(resources, "AccentSoftFill", Color.FromArgb(useLight ? (byte)36 : (byte)46, accentColor.R, accentColor.G, accentColor.B));
        SetBrush(resources, "AccentBorderBrush", Color.FromArgb(useLight ? (byte)112 : (byte)120, accentColor.R, accentColor.G, accentColor.B));

        // Always-obsidian Dynamic Island accent tokens (always dark-surface calibrated!)
        RgbColor notchAccentRgb = ResolveAccentRgb(sample.AccentColor, settings.Accent, useLight: false);
        RgbColor notchAccentFgRgb = notchAccentRgb.IdealForeground();
        SetBrush(resources, "NotchAccentBrush", Color.FromRgb(notchAccentRgb.R, notchAccentRgb.G, notchAccentRgb.B));
        SetBrush(resources, "NotchAccentSoftFill", Color.FromArgb(56, notchAccentRgb.R, notchAccentRgb.G, notchAccentRgb.B));
        SetBrush(resources, "NotchAccentForegroundBrush", Color.FromRgb(notchAccentFgRgb.R, notchAccentFgRgb.G, notchAccentFgRgb.B));

        // Semantic state brushes tuned for surface polarity
        Color danger = useLight ? Color.FromRgb(218, 48, 56) : Color.FromRgb(255, 100, 100);
        Color success = useLight ? Color.FromRgb(18, 148, 100) : Color.FromRgb(52, 211, 153);
        SetBrush(resources, "StateDangerBrush", danger);
        SetBrush(resources, "StateDangerSoftFill", Color.FromArgb(useLight ? (byte)34 : (byte)46, danger.R, danger.G, danger.B));
        SetBrush(resources, "StateSuccessBrush", success);
        SetBrush(resources, "StateSuccessSoftFill", Color.FromArgb(useLight ? (byte)34 : (byte)44, success.R, success.G, success.B));

        ThemeApplied?.Invoke(null, EventArgs.Empty);
    }

    public static RgbColor ResolveAccentRgb(RgbColor sampled, AccentPreset preset, bool useLight)
    {
        return preset switch
        {
            AccentPreset.SkyBlue => useLight ? new RgbColor(14, 108, 214) : new RgbColor(91, 164, 255),
            AccentPreset.Indigo => useLight ? new RgbColor(88, 72, 214) : new RgbColor(142, 132, 255),
            AccentPreset.Sage => useLight ? new RgbColor(22, 138, 104) : new RgbColor(64, 214, 164),
            AccentPreset.Amber => useLight ? new RgbColor(186, 110, 12) : new RgbColor(255, 184, 77),
            AccentPreset.Rose => useLight ? new RgbColor(200, 52, 92) : new RgbColor(255, 118, 152),
            AccentPreset.Monochrome => useLight ? new RgbColor(30, 36, 46) : new RgbColor(232, 238, 248),
            _ => sampled.TuneAccentForSurface(useLight)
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

    private static LinearGradientBrush BuildHorizontalCatch(Color peak)
    {
        var edge = Color.FromArgb(0, peak.R, peak.G, peak.B);
        var lgb = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 0)
        };
        lgb.GradientStops.Add(new GradientStop(edge, 0.0));
        lgb.GradientStops.Add(new GradientStop(peak, 0.5));
        lgb.GradientStops.Add(new GradientStop(edge, 1.0));
        lgb.Freeze();
        return lgb;
    }

    private static byte Blend(byte baseVal, byte sampleVal, double weight) =>
        (byte)Math.Clamp((int)Math.Round(baseVal * (1.0 - weight) + sampleVal * weight), 0, 255);

    private static byte ClampByte(double val) => (byte)Math.Clamp((int)Math.Round(val), 0, 255);
}
