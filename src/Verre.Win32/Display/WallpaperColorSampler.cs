using System.Drawing;
using System.Text;
using Verre.Core.Contracts;
using Verre.Win32.Native;

namespace Verre.Win32.Display;

/// <summary>
/// Samples the active Windows desktop wallpaper's top/bottom edges and dominant accent color
/// so Verre's Tahoe Liquid Rim glass adapts seamlessly to any minimal wallpaper.
/// </summary>
public sealed class WallpaperColorSampler : IWallpaperSampler
{
    private readonly IShellLogger _logger;

    public WallpaperColorSampler(IShellLogger logger)
    {
        _logger = logger;
    }

    public ThemeSample SamplePrimaryMonitor()
    {
        try
        {
            var sb = new StringBuilder(512);
            if (!Win32Interop.SystemParametersInfo(Win32Interop.SPI_GETDESKWALLPAPER, (uint)sb.Capacity, sb, 0))
                return DefaultDarkSample();

            string path = sb.ToString();
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return DefaultDarkSample();

            using var original = new Bitmap(path);
            using var small = new Bitmap(original, new Size(96, 54));

            var top = AverageRegion(small, 0, 0, small.Width, 8);
            var bottom = AverageRegion(small, 0, small.Height - 10, small.Width, 10);
            var accent = PickVibrantAccent(small);

            return new ThemeSample(
                TopAverage: top,
                BottomAverage: bottom,
                AccentColor: accent,
                IsTopLight: top.RelativeLuminance > 0.42,
                IsBottomLight: bottom.RelativeLuminance > 0.42);
        }
        catch (Exception ex)
        {
            _logger.Warn(nameof(WallpaperColorSampler), $"Wallpaper sampling fallback: {ex.Message}");
            return DefaultDarkSample();
        }
    }

    private static ThemeSample DefaultDarkSample() =>
        new(
            TopAverage: new RgbColor(18, 20, 26),
            BottomAverage: new RgbColor(18, 20, 26),
            AccentColor: new RgbColor(91, 164, 255),
            IsTopLight: false,
            IsBottomLight: false);

    private static RgbColor AverageRegion(Bitmap bmp, int x0, int y0, int w, int h)
    {
        long r = 0, g = 0, b = 0, count = 0;
        for (int y = y0; y < Math.Min(bmp.Height, y0 + h); y++)
        {
            for (int x = x0; x < Math.Min(bmp.Width, x0 + w); x++)
            {
                Color c = bmp.GetPixel(x, y);
                r += c.R;
                g += c.G;
                b += c.B;
                count++;
            }
        }
        if (count == 0) return new RgbColor(18, 20, 26);
        return new RgbColor((byte)(r / count), (byte)(g / count), (byte)(b / count));
    }

    private static RgbColor PickVibrantAccent(Bitmap bmp)
    {
        double bestScore = -1;
        RgbColor best = new(91, 164, 255);

        for (int y = 0; y < bmp.Height; y += 2)
        {
            for (int x = 0; x < bmp.Width; x += 2)
            {
                Color c = bmp.GetPixel(x, y);
                float sat = c.GetSaturation();
                float bri = c.GetBrightness();
                if (sat < 0.25f || bri < 0.28f || bri > 0.85f)
                    continue;

                double score = sat * (1.0 - Math.Abs(bri - 0.58));
                if (score > bestScore)
                {
                    bestScore = score;
                    best = new RgbColor(c.R, c.G, c.B);
                }
            }
        }

        return best;
    }
}
