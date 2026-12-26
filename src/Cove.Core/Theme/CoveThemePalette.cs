using Cove.Core.Config;
using Cove.Core.Contracts;

namespace Cove.Core.Theme;

/// <summary>
/// Platform-agnostic 8-bit ARGB color value shared across Cove.Compose (Direct2D / Windows.UI.Composition)
/// and Cove.DesignSystem (WPF helper).
/// </summary>
public readonly record struct RgbaColor(byte A, byte R, byte G, byte B)
{
    public static RgbaColor Transparent { get; } = new(0, 0, 0, 0);
    public static RgbaColor White { get; } = new(255, 255, 255, 255);
    public static RgbaColor Black { get; } = new(255, 0, 0, 0);

    public static RgbaColor FromRgb(byte r, byte g, byte b) => new(255, r, g, b);
    public static RgbaColor FromRgb(RgbColor rgb, byte a = 255) => new(a, rgb.R, rgb.G, rgb.B);
    public static RgbaColor FromArgb(byte a, byte r, byte g, byte b) => new(a, r, g, b);

    public RgbaColor WithAlpha(byte a) => new(a, R, G, B);
    public RgbaColor ScaleAlpha(double factor) =>
        new((byte)Math.Clamp((int)Math.Round(A * factor), 0, 255), R, G, B);

    public RgbColor ToRgb() => new(R, G, B);

    public float Rf => R / 255f;
    public float Gf => G / 255f;
    public float Bf => B / 255f;
    public float Af => A / 255f;

    public string ToHex() => A == 255 ? $"#{R:X2}{G:X2}{B:X2}" : $"#{A:X2}{R:X2}{G:X2}{B:X2}";
}

/// <summary>
/// Immutable Cove Indirect Glass visual token palette computed purely in Cove.Core
/// from the sampled wallpaper and ThemeSettings. Guarantees WCAG >= 4.5:1 accent ink,
/// always-obsidian Center Cove legibility, and identical colors across Cove.exe and Cove.UI.exe.
/// </summary>
public sealed record CoveThemePalette(
    bool IsLight,
    double GlassOpacity,
    double SpecularRimIntensity,
    RgbaColor GlassTint,
    RgbaColor GlassTopBarFill,
    RgbaColor GlassCapsuleFill,
    RgbaColor GlassFlyoutFill,
    RgbaColor GlassNotchFill,
    RgbaColor TooltipFill,
    RgbaColor ContextMenuFill,
    RgbaColor TextPrimary,
    RgbaColor TextSecondary,
    RgbaColor TextMuted,
    RgbaColor HoverPillFill,
    RgbaColor PressedPillFill,
    RgbaColor SubtleControlFill,
    RgbaColor GlassCardFill,
    RgbaColor SurfaceElevated,
    RgbaColor SurfaceElevatedBorder,
    RgbaColor KeycapFill,
    RgbaColor KeycapBorder,
    RgbaColor KeycapShadow,
    RgbaColor ScrollThumb,
    RgbaColor ScrollThumbHover,
    RgbaColor Divider,
    RgbaColor SpecularBottomLine,
    RgbaColor SpecularRimTop,
    RgbaColor SpecularRimMid,
    RgbaColor SpecularRimBottom,
    RgbaColor SpecularTopCatchPeak,
    RgbaColor Accent,
    RgbaColor AccentForeground,
    RgbaColor AccentSoftFill,
    RgbaColor AccentBorder,
    RgbaColor NotchSurfaceTop,
    RgbaColor NotchSurfaceBottom,
    RgbaColor NotchMacTop,
    RgbaColor NotchMacBottom,
    RgbaColor NotchRimTop,
    RgbaColor NotchRimMid,
    RgbaColor NotchRimBottom,
    RgbaColor NotchTopCatchPeak,
    RgbaColor NotchTextPrimary,
    RgbaColor NotchTextSecondary,
    RgbaColor NotchTextMuted,
    RgbaColor NotchAccent,
    RgbaColor NotchAccentSoftFill,
    RgbaColor NotchAccentForeground,
    RgbaColor StateDanger,
    RgbaColor StateDangerSoftFill,
    RgbaColor StateSuccess,
    RgbaColor StateSuccessSoftFill,
    RgbaColor StateWarning,
    RgbaColor StateFocus,
    RgbaColor PrivacyMic,
    RgbaColor PrivacyCamera,
    RgbaColor ShadowAmbient,
    RgbaColor ShadowContact)
{
    public static ThemeSample DefaultStartupSample { get; } = new(
        TopAverage: new RgbColor(18, 20, 26),
        BottomAverage: new RgbColor(18, 20, 26),
        AccentColor: new RgbColor(91, 164, 255),
        IsTopLight: false,
        IsBottomLight: false);

    public static CoveThemePalette Build(ThemeSample sample, ThemeSettings settings)
    {
        bool useLight = settings.Mode switch
        {
            ThemeModePreference.LightGlass => true,
            ThemeModePreference.DarkGlass => false,
            _ => sample.IsTopLight
        };

        double opacity = Math.Clamp(settings.GlassOpacity, 0.35, 0.96);
        double rimScale = Math.Clamp(settings.SpecularRimIntensity, 0.2, 1.5);

        byte topAlpha = (byte)Math.Clamp((int)(opacity * 178), 76, 224);
        byte capsuleAlpha = (byte)Math.Clamp((int)(opacity * 232), 144, 248);
        byte flyoutAlpha = (byte)Math.Clamp((int)(opacity * 240), 174, 252);

        RgbColor accentRgb = ResolveAccentRgb(sample.AccentColor, settings.Accent, useLight);
        RgbColor accentFgRgb = EnsureAccessibleInk(accentRgb);

        RgbColor notchAccentRgb = ResolveAccentRgb(sample.AccentColor, settings.Accent, useLight: false);
        RgbColor notchAccentFgRgb = EnsureAccessibleInk(notchAccentRgb);

        RgbaColor danger = useLight ? RgbaColor.FromRgb(218, 48, 56) : RgbaColor.FromRgb(255, 100, 100);
        RgbaColor success = useLight ? RgbaColor.FromRgb(18, 148, 100) : RgbaColor.FromRgb(52, 211, 153);
        RgbaColor warning = useLight ? RgbaColor.FromRgb(196, 120, 12) : RgbaColor.FromRgb(251, 191, 36);
        RgbaColor focus = useLight ? RgbaColor.FromRgb(108, 76, 224) : RgbaColor.FromRgb(167, 139, 250);
        RgbaColor privacyMic = RgbaColor.FromRgb(251, 146, 60);
        RgbaColor privacyCam = RgbaColor.FromRgb(52, 211, 153);

        RgbaColor notchTop = RgbaColor.FromRgb(15, 17, 23);
        RgbaColor notchBottom = RgbaColor.FromRgb(7, 8, 11);
        RgbaColor notchMacTop = RgbaColor.FromRgb(10, 11, 15);
        RgbaColor notchMacBottom = RgbaColor.FromRgb(6, 7, 10);
        RgbaColor notchRimTop = RgbaColor.FromArgb(52, 255, 255, 255);
        RgbaColor notchRimMid = RgbaColor.FromArgb(20, 255, 255, 255);
        RgbaColor notchRimBottom = RgbaColor.FromArgb(14, 255, 255, 255);
        RgbaColor notchCatch = RgbaColor.FromArgb(44, 255, 255, 255);
        RgbaColor notchTextPrimary = RgbaColor.FromRgb(245, 244, 240);
        RgbaColor notchTextSecondary = RgbaColor.FromRgb(182, 181, 188);
        RgbaColor notchTextMuted = RgbaColor.FromRgb(131, 130, 140);

        if (useLight)
        {
            // Frosted warm alabaster architectural glass (#F5F4F0 + 9% wallpaper tint)
            byte r = Blend(245, sample.TopAverage.R, 0.09);
            byte g = Blend(244, sample.TopAverage.G, 0.09);
            byte b = Blend(240, sample.TopAverage.B, 0.09);

            return new CoveThemePalette(
                IsLight: true,
                GlassOpacity: opacity,
                SpecularRimIntensity: rimScale,
                GlassTint: RgbaColor.FromRgb(r, g, b),
                GlassTopBarFill: RgbaColor.FromArgb(topAlpha, r, g, b),
                GlassCapsuleFill: RgbaColor.FromArgb(capsuleAlpha, r, g, b),
                GlassFlyoutFill: RgbaColor.FromArgb(flyoutAlpha, r, g, b),
                GlassNotchFill: RgbaColor.FromArgb(252, 9, 9, 12),
                TooltipFill: RgbaColor.FromArgb(244, 249, 248, 245),
                ContextMenuFill: RgbaColor.FromArgb(246, 247, 246, 242),
                TextPrimary: RgbaColor.FromRgb(20, 20, 24),
                TextSecondary: RgbaColor.FromRgb(72, 73, 82),
                TextMuted: RgbaColor.FromRgb(106, 107, 116),
                HoverPillFill: RgbaColor.FromArgb(18, 18, 16, 14),
                PressedPillFill: RgbaColor.FromArgb(32, 18, 16, 14),
                SubtleControlFill: RgbaColor.FromArgb(14, 18, 16, 14),
                GlassCardFill: RgbaColor.FromArgb(11, 18, 16, 14),
                SurfaceElevated: RgbaColor.FromArgb(228, 255, 254, 252),
                SurfaceElevatedBorder: RgbaColor.FromArgb(30, 18, 16, 14),
                KeycapFill: RgbaColor.FromArgb(16, 18, 16, 14),
                KeycapBorder: RgbaColor.FromArgb(30, 18, 16, 14),
                KeycapShadow: RgbaColor.FromArgb(24, 18, 16, 14),
                ScrollThumb: RgbaColor.FromArgb(46, 24, 24, 30),
                ScrollThumbHover: RgbaColor.FromArgb(84, 24, 24, 30),
                Divider: RgbaColor.FromArgb(20, 18, 16, 14),
                SpecularBottomLine: RgbaColor.FromArgb(28, 18, 16, 14),
                SpecularRimTop: RgbaColor.FromArgb(ClampByte(52 * rimScale), 18, 16, 14),
                SpecularRimMid: RgbaColor.FromArgb(ClampByte(32 * rimScale), 18, 16, 14),
                SpecularRimBottom: RgbaColor.FromArgb(ClampByte(28 * rimScale), 18, 16, 14),
                SpecularTopCatchPeak: RgbaColor.FromArgb(ClampByte(166 * rimScale), 255, 253, 248),
                Accent: RgbaColor.FromRgb(accentRgb),
                AccentForeground: RgbaColor.FromRgb(accentFgRgb),
                AccentSoftFill: RgbaColor.FromArgb(36, accentRgb.R, accentRgb.G, accentRgb.B),
                AccentBorder: RgbaColor.FromArgb(112, accentRgb.R, accentRgb.G, accentRgb.B),
                NotchSurfaceTop: notchTop,
                NotchSurfaceBottom: notchBottom,
                NotchMacTop: notchMacTop,
                NotchMacBottom: notchMacBottom,
                NotchRimTop: notchRimTop,
                NotchRimMid: notchRimMid,
                NotchRimBottom: notchRimBottom,
                NotchTopCatchPeak: notchCatch,
                NotchTextPrimary: notchTextPrimary,
                NotchTextSecondary: notchTextSecondary,
                NotchTextMuted: notchTextMuted,
                NotchAccent: RgbaColor.FromRgb(notchAccentRgb),
                NotchAccentSoftFill: RgbaColor.FromArgb(56, notchAccentRgb.R, notchAccentRgb.G, notchAccentRgb.B),
                NotchAccentForeground: RgbaColor.FromRgb(notchAccentFgRgb),
                StateDanger: danger,
                StateDangerSoftFill: danger.WithAlpha(34),
                StateSuccess: success,
                StateSuccessSoftFill: success.WithAlpha(34),
                StateWarning: warning,
                StateFocus: focus,
                PrivacyMic: privacyMic,
                PrivacyCamera: privacyCam,
                ShadowAmbient: RgbaColor.FromArgb(16, 0, 0, 0),
                ShadowContact: RgbaColor.FromArgb(30, 0, 0, 0));
        }
        else
        {
            // Warm smoked basalt architectural glass (#121215 + 9% wallpaper tint)
            byte r = Blend(18, sample.TopAverage.R, 0.09);
            byte g = Blend(18, sample.TopAverage.G, 0.09);
            byte b = Blend(21, sample.TopAverage.B, 0.09);

            return new CoveThemePalette(
                IsLight: false,
                GlassOpacity: opacity,
                SpecularRimIntensity: rimScale,
                GlassTint: RgbaColor.FromRgb(r, g, b),
                GlassTopBarFill: RgbaColor.FromArgb(topAlpha, r, g, b),
                GlassCapsuleFill: RgbaColor.FromArgb(capsuleAlpha, r, g, b),
                GlassFlyoutFill: RgbaColor.FromArgb(flyoutAlpha, r, g, b),
                GlassNotchFill: RgbaColor.FromArgb(252, 9, 9, 12),
                TooltipFill: RgbaColor.FromArgb(244, 22, 22, 27),
                ContextMenuFill: RgbaColor.FromArgb(246, 20, 20, 25),
                TextPrimary: RgbaColor.FromRgb(245, 244, 240),
                TextSecondary: RgbaColor.FromRgb(182, 181, 188),
                TextMuted: RgbaColor.FromRgb(138, 137, 147),
                HoverPillFill: RgbaColor.FromArgb(22, 255, 248, 238),
                PressedPillFill: RgbaColor.FromArgb(36, 255, 248, 238),
                SubtleControlFill: RgbaColor.FromArgb(15, 255, 248, 238),
                GlassCardFill: RgbaColor.FromArgb(11, 255, 248, 238),
                SurfaceElevated: RgbaColor.FromArgb(30, 255, 248, 238),
                SurfaceElevatedBorder: RgbaColor.FromArgb(42, 255, 248, 238),
                KeycapFill: RgbaColor.FromArgb(18, 255, 248, 238),
                KeycapBorder: RgbaColor.FromArgb(34, 255, 248, 238),
                KeycapShadow: RgbaColor.FromArgb(64, 0, 0, 0),
                ScrollThumb: RgbaColor.FromArgb(46, 255, 248, 238),
                ScrollThumbHover: RgbaColor.FromArgb(84, 255, 248, 238),
                Divider: RgbaColor.FromArgb(22, 255, 248, 238),
                SpecularBottomLine: RgbaColor.FromArgb(24, 255, 248, 238),
                SpecularRimTop: RgbaColor.FromArgb(ClampByte(46 * rimScale), 255, 248, 238),
                SpecularRimMid: RgbaColor.FromArgb(ClampByte(24 * rimScale), 255, 248, 238),
                SpecularRimBottom: RgbaColor.FromArgb(ClampByte(20 * rimScale), 255, 248, 238),
                SpecularTopCatchPeak: RgbaColor.FromArgb(ClampByte(44 * rimScale), 255, 248, 238),
                Accent: RgbaColor.FromRgb(accentRgb),
                AccentForeground: RgbaColor.FromRgb(accentFgRgb),
                AccentSoftFill: RgbaColor.FromArgb(46, accentRgb.R, accentRgb.G, accentRgb.B),
                AccentBorder: RgbaColor.FromArgb(120, accentRgb.R, accentRgb.G, accentRgb.B),
                NotchSurfaceTop: notchTop,
                NotchSurfaceBottom: notchBottom,
                NotchMacTop: notchMacTop,
                NotchMacBottom: notchMacBottom,
                NotchRimTop: notchRimTop,
                NotchRimMid: notchRimMid,
                NotchRimBottom: notchRimBottom,
                NotchTopCatchPeak: notchCatch,
                NotchTextPrimary: notchTextPrimary,
                NotchTextSecondary: notchTextSecondary,
                NotchTextMuted: notchTextMuted,
                NotchAccent: RgbaColor.FromRgb(notchAccentRgb),
                NotchAccentSoftFill: RgbaColor.FromArgb(56, notchAccentRgb.R, notchAccentRgb.G, notchAccentRgb.B),
                NotchAccentForeground: RgbaColor.FromRgb(notchAccentFgRgb),
                StateDanger: danger,
                StateDangerSoftFill: danger.WithAlpha(46),
                StateSuccess: success,
                StateSuccessSoftFill: success.WithAlpha(44),
                StateWarning: warning,
                StateFocus: focus,
                PrivacyMic: privacyMic,
                PrivacyCamera: privacyCam,
                ShadowAmbient: RgbaColor.FromArgb(28, 0, 0, 0),
                ShadowContact: RgbaColor.FromArgb(50, 0, 0, 0));
        }
    }

    public static RgbColor ResolveAccentRgb(RgbColor sampled, AccentPreset preset, bool useLight) => preset switch
    {
        AccentPreset.CoveWarm => useLight ? new RgbColor(180, 110, 24) : new RgbColor(230, 169, 92),
        AccentPreset.SkyBlue => useLight ? new RgbColor(14, 108, 214) : new RgbColor(91, 164, 255),
        AccentPreset.Indigo => useLight ? new RgbColor(88, 72, 214) : new RgbColor(142, 132, 255),
        AccentPreset.Sage => useLight ? new RgbColor(18, 126, 94) : new RgbColor(64, 214, 164),
        AccentPreset.Amber => useLight ? new RgbColor(168, 96, 8) : new RgbColor(255, 184, 77),
        AccentPreset.Rose => useLight ? new RgbColor(196, 46, 86) : new RgbColor(255, 118, 152),
        AccentPreset.Monochrome => useLight ? new RgbColor(30, 36, 46) : new RgbColor(232, 238, 248),
        _ => sampled.TuneAccentForSurface(useLight)
    };

    private static RgbColor EnsureAccessibleInk(RgbColor background)
    {
        var darkInk = new RgbColor(14, 17, 22);
        var pureBlack = new RgbColor(0, 0, 0);
        var white = new RgbColor(255, 255, 255);

        double darkRatio = background.ContrastRatioWith(darkInk);
        double whiteRatio = background.ContrastRatioWith(white);
        if (darkRatio >= whiteRatio)
            return darkRatio >= 4.5 ? darkInk : pureBlack;
        return white;
    }

    private static byte Blend(byte baseVal, byte sampleVal, double weight) =>
        (byte)Math.Clamp((int)Math.Round(baseVal * (1.0 - weight) + sampleVal * weight), 0, 255);

    private static byte ClampByte(double val) => (byte)Math.Clamp((int)Math.Round(val), 0, 255);
}
