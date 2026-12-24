using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Verre.Core.Contracts;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace Verre.Win32.Capture;

/// <summary>
/// Physical-pixel DPI-accurate screen capture + zero-dependency offline Windows WinRT OCR
/// (Windows.Media.Ocr) powering Verre's Quick Screen Capture Suite.
/// </summary>
public sealed class ScreenCaptureOcrService : IScreenCaptureService
{
    private const uint CF_DIB = 8;

    private readonly IShellLogger _logger;

    public ScreenCaptureOcrService(IShellLogger logger)
    {
        _logger = logger;
    }

    public byte[]? CaptureMonitorPng(DisplayMonitorInfo monitor)
    {
        try
        {
            int w = monitor.BoundsPx.Width;
            int h = monitor.BoundsPx.Height;
            if (w <= 0 || h <= 0) return null;

            using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(monitor.BoundsPx.Left, monitor.BoundsPx.Top, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);
            }

            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Png);
            return ms.ToArray();
        }
        catch (Exception ex)
        {
            _logger.Warn(nameof(ScreenCaptureOcrService), $"Monitor capture failed: {ex.Message}");
            return null;
        }
    }

    public byte[]? CropPng(byte[] monitorPng, ScreenRect cropPx)
    {
        try
        {
            using var ms = new MemoryStream(monitorPng);
            using var src = new Bitmap(ms);

            int x = Math.Clamp(cropPx.Left, 0, src.Width - 1);
            int y = Math.Clamp(cropPx.Top, 0, src.Height - 1);
            int w = Math.Clamp(cropPx.Width, 1, src.Width - x);
            int h = Math.Clamp(cropPx.Height, 1, src.Height - y);

            using var cropped = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(cropped))
            {
                g.DrawImage(src, new Rectangle(0, 0, w, h), new Rectangle(x, y, w, h), GraphicsUnit.Pixel);
            }

            using var outMs = new MemoryStream();
            cropped.Save(outMs, ImageFormat.Png);
            return outMs.ToArray();
        }
        catch (Exception ex)
        {
            _logger.Warn(nameof(ScreenCaptureOcrService), $"Crop failed: {ex.Message}");
            return null;
        }
    }

    public async Task<string> RecognizeTextAsync(byte[] pngBytes)
    {
        try
        {
            var engine = OcrEngine.TryCreateFromUserProfileLanguages();
            if (engine is null)
                return string.Empty;

            using var ras = new InMemoryRandomAccessStream();
            await ras.WriteAsync(pngBytes.AsBuffer());
            ras.Seek(0);

            var decoder = await BitmapDecoder.CreateAsync(ras);
            using var softBmp = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
            var result = await engine.RecognizeAsync(softBmp);

            if (result.Lines.Count == 0)
                return result.Text?.Trim() ?? string.Empty;

            return string.Join(Environment.NewLine, result.Lines.Select(l => l.Text)).Trim();
        }
        catch (Exception ex)
        {
            _logger.Warn(nameof(ScreenCaptureOcrService), $"WinRT OCR failed: {ex.Message}");
            return string.Empty;
        }
    }

    public void CopyPngToClipboard(byte[] pngBytes)
    {
        try
        {
            using var inMs = new MemoryStream(pngBytes);
            using var bmp = new Bitmap(inMs);
            using var bmpMs = new MemoryStream();
            bmp.Save(bmpMs, ImageFormat.Bmp);
            byte[] bmpBytes = bmpMs.ToArray();
            if (bmpBytes.Length <= 14) return;
            int dibLen = bmpBytes.Length - 14;

            for (int i = 0; i < 5; i++)
            {
                if (OpenClipboard(0))
                {
                    try
                    {
                        EmptyClipboard();
                        nint hGlobal = GlobalAlloc(0x0002, (nuint)dibLen);
                        if (hGlobal != 0)
                        {
                            nint ptr = GlobalLock(hGlobal);
                            if (ptr != 0)
                            {
                                Marshal.Copy(bmpBytes, 14, ptr, dibLen);
                                GlobalUnlock(hGlobal);
                                SetClipboardData(CF_DIB, hGlobal);
                            }
                        }
                        return;
                    }
                    finally { CloseClipboard(); }
                }
                Thread.Sleep(20);
            }
        }
        catch { }
    }

    public string SavePngToDisk(byte[] pngBytes, string? customDir)
    {
        string dir = !string.IsNullOrWhiteSpace(customDir)
            ? customDir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Verre Captures");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, $"Verre_{DateTime.Now:yyyyMMdd_HHmmss}.png");
        File.WriteAllBytes(path, pngBytes);
        return path;
    }

    [DllImport("user32.dll")] private static extern bool OpenClipboard(nint hWndNewOwner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern nint SetClipboardData(uint uFormat, nint hMem);
    [DllImport("kernel32.dll")] private static extern nint GlobalAlloc(uint uFlags, nuint dwBytes);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint hMem);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint hMem);
}
