using System.IO;
using System.Windows.Media.Imaging;

namespace Verre.DesignSystem.Controls;

public static class BitmapHelper
{
    public static BitmapImage? FromBytes(byte[]? bytes, int decodePixelWidth = 0)
    {
        if (bytes is null || bytes.Length == 0)
            return null;

        try
        {
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            if (decodePixelWidth > 0)
                bmp.DecodePixelWidth = decodePixelWidth;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }
}
