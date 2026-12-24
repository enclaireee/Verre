using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Verre.DesignSystem.Controls;

/// <summary>
/// Generates a tiny frozen tileable optical micro-grain texture so layered translucent glass
/// surfaces look crisp and tactile (like frosted Apple Liquid Glass) with zero DWM blur lag.
/// </summary>
public static class GlassNoiseBrush
{
    private static readonly Lazy<ImageBrush> DarkGrain = new(() => CreateGrainBrush(isLight: false));
    private static readonly Lazy<ImageBrush> LightGrain = new(() => CreateGrainBrush(isLight: true));

    public static Brush GetForTheme(bool isLight) => isLight ? LightGrain.Value : DarkGrain.Value;

    private static ImageBrush CreateGrainBrush(bool isLight)
    {
        const int size = 64;
        var pixels = new byte[size * size * 4];
        var rng = new Random(1337); // Deterministic crisp optical grain

        for (int i = 0; i < size * size; i++)
        {
            int n = rng.Next(0, 256);
            int idx = i * 4;
            if (isLight)
            {
                byte shade = (byte)(n > 128 ? 255 : 20);
                byte alpha = (byte)(n > 128 ? 10 : 6);
                pixels[idx] = shade;
                pixels[idx + 1] = shade;
                pixels[idx + 2] = shade;
                pixels[idx + 3] = alpha;
            }
            else
            {
                byte shade = (byte)(n > 128 ? 255 : 0);
                byte alpha = (byte)(n > 128 ? 9 : 7);
                pixels[idx] = shade;
                pixels[idx + 1] = shade;
                pixels[idx + 2] = shade;
                pixels[idx + 3] = alpha;
            }
        }

        var bmp = BitmapSource.Create(
            size, size, 96, 96, PixelFormats.Bgra32, null, pixels, size * 4);
        bmp.Freeze();

        var brush = new ImageBrush(bmp)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, size, size),
            ViewportUnits = BrushMappingMode.Absolute,
            Stretch = Stretch.None
        };
        brush.Freeze();
        return brush;
    }
}
