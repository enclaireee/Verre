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
