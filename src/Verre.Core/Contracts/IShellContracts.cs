namespace Verre.Core.Contracts;

public enum TopBarZone
{
    Left,
    Center,
    Right
}

/// <summary>
/// Base lifecycle contract for any pluggable Verre shell module.
/// Modules are isolated so an error in one module never crashes the shell.
/// </summary>
public interface IShellModule : IDisposable
{
    string Id { get; }
    string DisplayName { get; }
    Task StartAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Contract for a modular widget mounted inside the Top Bar.
/// Implementations live in Verre.Modules and return a WPF FrameworkElement (typed as object in Core to keep Core UI-free).
/// </summary>
public interface ITopBarWidget : IShellModule
{
    TopBarZone Zone { get; }
    int Order { get; }
    object CreateView();
}

/// <summary>
/// Lightweight structured diagnostic sink shared across all layers.
/// </summary>
public interface IShellLogger
{
    void Info(string source, string message);
    void Warn(string source, string message);
    void Error(string source, string message, Exception? ex = null);
}

public readonly record struct RgbColor(byte R, byte G, byte B)
{
    public double RelativeLuminance =>
        (0.2126 * Linearize(R) + 0.7152 * Linearize(G) + 0.0722 * Linearize(B));

    public double ContrastRatioWith(RgbColor other)
    {
        double l1 = Math.Max(RelativeLuminance, other.RelativeLuminance);
        double l2 = Math.Min(RelativeLuminance, other.RelativeLuminance);
        return (l1 + 0.05) / (l2 + 0.05);
    }

    /// <summary>
    /// Selects crisp dark charcoal or pure white foreground ink with maximum WCAG contrast against this color.
    /// </summary>
    public RgbColor IdealForeground()
    {
        var darkInk = new RgbColor(14, 17, 22);
        var lightInk = new RgbColor(255, 255, 255);
        return ContrastRatioWith(darkInk) >= ContrastRatioWith(lightInk) ? darkInk : lightInk;
    }

    /// <summary>
    /// Clamps a wallpaper-sampled accent into a refined, high-legibility saturation and lightness band
    /// so adaptive accents never wash out into muddy grey or illegible extremes.
    /// </summary>
    public RgbColor TuneAccentForSurface(bool isLightSurface)
    {
        double r = R / 255.0;
        double g = G / 255.0;
        double b = B / 255.0;

        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double delta = max - min;
        double l = (max + min) / 2.0;
        double s = delta < 0.0001 ? 0.0 : delta / (1.0 - Math.Abs(2.0 * l - 1.0));

        // Near-achromatic wallpapers fall back to calm Tahoe SkyBlue rather than flat grey
        if (s < 0.14)
            return isLightSurface ? new RgbColor(14, 108, 214) : new RgbColor(91, 164, 255);

        double h;
        if (delta < 0.0001) h = 0.0;
        else if (max == r) h = 60.0 * (((g - b) / delta) % 6.0);
        else if (max == g) h = 60.0 * (((b - r) / delta) + 2.0);
        else h = 60.0 * (((r - g) / delta) + 4.0);
        if (h < 0) h += 360.0;

        double targetS = Math.Clamp(s, 0.42, 0.78);
        double targetL = isLightSurface ? Math.Clamp(l, 0.34, 0.46) : Math.Clamp(l, 0.60, 0.72);
        var candidate = FromHsl(h, targetS, targetL);

        // Enforce perceptual relative-luminance bounds because HSL lightness ignores
        // high-luminance hues like yellow/lime on light surfaces and deep blue on dark surfaces.
        if (isLightSurface)
        {
            while (candidate.RelativeLuminance > 0.32 && targetL > 0.22)
            {
                targetL -= 0.02;
                candidate = FromHsl(h, targetS, targetL);
            }
        }
        else
        {
            while (candidate.RelativeLuminance < 0.22 && targetL < 0.80)
            {
                targetL += 0.02;
                candidate = FromHsl(h, targetS, targetL);
            }
        }

        return candidate;
    }

    private static RgbColor FromHsl(double h, double s, double l)
    {
        double c = (1.0 - Math.Abs(2.0 * l - 1.0)) * s;
        double x = c * (1.0 - Math.Abs(((h / 60.0) % 2.0) - 1.0));
        double m = l - (c / 2.0);

        double r1, g1, b1;
        if (h < 60) (r1, g1, b1) = (c, x, 0);
        else if (h < 120) (r1, g1, b1) = (x, c, 0);
        else if (h < 180) (r1, g1, b1) = (0, c, x);
        else if (h < 240) (r1, g1, b1) = (0, x, c);
        else if (h < 300) (r1, g1, b1) = (x, 0, c);
        else (r1, g1, b1) = (c, 0, x);

        return new RgbColor(
            (byte)Math.Clamp((int)Math.Round((r1 + m) * 255.0), 0, 255),
            (byte)Math.Clamp((int)Math.Round((g1 + m) * 255.0), 0, 255),
            (byte)Math.Clamp((int)Math.Round((b1 + m) * 255.0), 0, 255));
    }

    private static double Linearize(byte channel)
    {
        double c = channel / 255.0;
        return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    }

    public string ToHex() => $"#{R:X2}{G:X2}{B:X2}";
}

public sealed record ThemeSample(
    RgbColor TopAverage,
    RgbColor BottomAverage,
    RgbColor AccentColor,
    bool IsTopLight,
    bool IsBottomLight);
