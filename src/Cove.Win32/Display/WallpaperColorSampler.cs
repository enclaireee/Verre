using System.Drawing;
using System.Drawing.Imaging;
using System.Text;
using Cove.Core.Contracts;
using Cove.Win32.Native;

namespace Cove.Win32.Display;

/// <summary>
/// Samples the active Windows desktop wallpaper's top/bottom edges and dominant accent color
/// so Cove's Cove Indirect Glass glass adapts seamlessly to any minimal wallpaper.
/// Uses LockBits direct memory scanning and (path, mtime, length) caching to avoid redundant decodes.
/// </summary>
public sealed class WallpaperColorSampler : IWallpaperSampler
{
    private readonly IShellLogger _logger;
    private readonly object _cacheSync = new();
    private string? _cachedPath;
    private DateTime _cachedMtimeUtc;
    private long _cachedLength;
    private ThemeSample? _cachedSample;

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
            if (string.IsNullOrWhiteSpace(path))
                return DefaultDarkSample();

            var fi = new FileInfo(path);
            if (!fi.Exists)
                return DefaultDarkSample();

            DateTime mtime = fi.LastWriteTimeUtc;
            long len = fi.Length;

            lock (_cacheSync)
            {
                if (_cachedSample is not null &&
                    string.Equals(_cachedPath, path, StringComparison.OrdinalIgnoreCase) &&
                    _cachedMtimeUtc == mtime &&
                    _cachedLength == len)
                {
                    return _cachedSample;
                }
            }

            using var original = new Bitmap(path);
            using var small = new Bitmap(96, 54, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(small))
            {
                g.DrawImage(original, 0, 0, small.Width, small.Height);
            }

            var sample = SampleLockedBitmap(small);

            lock (_cacheSync)
            {
                _cachedPath = path;
                _cachedMtimeUtc = mtime;
                _cachedLength = len;
                _cachedSample = sample;
            }

            return sample;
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

    private static unsafe ThemeSample SampleLockedBitmap(Bitmap bmp)
    {
        int width = bmp.Width;
        int height = bmp.Height;
        int topEndY = Math.Min(height, 8);
        int bottomStartY = Math.Max(0, height - 10);

        long topR = 0, topG = 0, topB = 0, topCount = 0;
        long botR = 0, botG = 0, botB = 0, botCount = 0;
        double bestScore = -1;
        RgbColor bestAccent = new(91, 164, 255);

        var rect = new Rectangle(0, 0, width, height);
        BitmapData data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            byte* basePtr = (byte*)data.Scan0;
            int stride = data.Stride;

            for (int y = 0; y < height; y++)
            {
                byte* row = basePtr + (y * stride);
                bool inTop = y < topEndY;
                bool inBottom = y >= bottomStartY;
                bool sampleAccentRow = (y & 1) == 0;

                for (int x = 0; x < width; x++)
                {
                    int off = x * 4;
                    byte b = row[off];
                    byte g = row[off + 1];
                    byte r = row[off + 2];

                    if (inTop)
                    {
                        topR += r;
                        topG += g;
                        topB += b;
                        topCount++;
                    }
                    if (inBottom)
                    {
                        botR += r;
                        botG += g;
                        botB += b;
                        botCount++;
                    }

                    if (sampleAccentRow && (x & 1) == 0)
                    {
                        float rf = r * (1f / 255f);
                        float gf = g * (1f / 255f);
                        float bf = b * (1f / 255f);
                        float max = rf > gf ? (rf > bf ? rf : bf) : (gf > bf ? gf : bf);
                        float min = rf < gf ? (rf < bf ? rf : bf) : (gf < bf ? gf : bf);
                        float bri = (max + min) * 0.5f;
                        if (bri < 0.28f || bri > 0.85f)
                            continue;

                        float delta = max - min;
                        float sat = delta == 0f
                            ? 0f
                            : (bri <= 0.5f ? delta / (max + min) : delta / (2f - max - min));
                        if (sat < 0.25f)
                            continue;

                        double score = sat * (1.0 - Math.Abs(bri - 0.58));
                        if (score > bestScore)
                        {
                            bestScore = score;
                            bestAccent = new RgbColor(r, g, b);
                        }
                    }
                }
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }

        RgbColor top = topCount > 0
            ? new RgbColor((byte)(topR / topCount), (byte)(topG / topCount), (byte)(topB / topCount))
            : new RgbColor(18, 20, 26);
        RgbColor bottom = botCount > 0
            ? new RgbColor((byte)(botR / botCount), (byte)(botG / botCount), (byte)(botB / botCount))
            : new RgbColor(18, 20, 26);

        return new ThemeSample(
            TopAverage: top,
            BottomAverage: bottom,
            AccentColor: bestAccent,
            IsTopLight: top.RelativeLuminance > 0.42,
            IsBottomLight: bottom.RelativeLuminance > 0.42);
    }
}
