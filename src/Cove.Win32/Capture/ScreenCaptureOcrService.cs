using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Cove.Core.Contracts;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace Cove.Win32.Capture;

/// <summary>
/// Physical-pixel DPI-accurate screen capture + zero-dependency offline Windows WinRT OCR
/// (Windows.Media.Ocr) powering Cove's Quick Screen Capture Suite.
/// </summary>
public sealed class ScreenCaptureOcrService : IScreenCaptureService
{
    private const uint CF_DIB = 8;

    private readonly IShellLogger _logger;
    private readonly object _ocrLock = new();
    private OcrEngine? _ocrEngine;

    public ScreenCaptureOcrService(IShellLogger logger)
    {
        _logger = logger;
    }

    public unsafe CapturedFrame? CaptureMonitorFrame(DisplayMonitorInfo monitor)
    {
        try
        {
            int w = monitor.BoundsPx.Width;
            int h = monitor.BoundsPx.Height;
            if (w <= 0 || h <= 0) return null;

            using var bmp = new Bitmap(w, h, PixelFormat.Format32bppRgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(monitor.BoundsPx.Left, monitor.BoundsPx.Top, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);
            }

            int stride = checked(w * 4);
            byte[] pixels = new byte[checked(stride * h)];
            var rect = new Rectangle(0, 0, w, h);
            BitmapData data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                if (data.Stride == stride)
                {
                    fixed (byte* dst = pixels)
                    {
                        System.Buffer.MemoryCopy((void*)data.Scan0, dst, pixels.Length, pixels.Length);
                    }
                }
                else
                {
                    byte* srcBase = (byte*)data.Scan0;
                    fixed (byte* dstBase = pixels)
                    {
                        for (int y = 0; y < h; y++)
                        {
                            System.Buffer.MemoryCopy(
                                srcBase + ((long)y * data.Stride),
                                dstBase + ((long)y * stride),
                                stride,
                                stride);
                        }
                    }
                }
            }
            finally
            {
                bmp.UnlockBits(data);
            }

            return new CapturedFrame(pixels, w, h, stride);
        }
        catch (Exception ex)
        {
            _logger.Warn(nameof(ScreenCaptureOcrService), $"Monitor frame capture failed: {ex.Message}");
            return null;
        }
    }

    public unsafe byte[]? CropFrameToPng(CapturedFrame frame, ScreenRect cropPx)
    {
        try
        {
            if (frame.Width <= 0 || frame.Height <= 0 || frame.Stride <= 0 || frame.BgraPixels.Length == 0)
                return null;

            int x = Math.Clamp(cropPx.Left, 0, frame.Width - 1);
            int y = Math.Clamp(cropPx.Top, 0, frame.Height - 1);
            int w = Math.Clamp(cropPx.Width, 1, frame.Width - x);
            int h = Math.Clamp(cropPx.Height, 1, frame.Height - y);

            long rowBytes = (long)w * 4;
            long lastRowEnd = ((long)(y + h - 1) * frame.Stride) + ((long)(x + w) * 4);
            if (lastRowEnd > frame.BgraPixels.Length)
                return null;

            using var cropped = new Bitmap(w, h, PixelFormat.Format32bppRgb);
            var rect = new Rectangle(0, 0, w, h);
            BitmapData data = cropped.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            try
            {
                byte* dstBase = (byte*)data.Scan0;
                fixed (byte* srcBase = frame.BgraPixels)
                {
                    for (int row = 0; row < h; row++)
                    {
                        byte* srcRow = srcBase + ((long)(y + row) * frame.Stride) + ((long)x * 4);
                        byte* dstRow = dstBase + ((long)row * data.Stride);
                        System.Buffer.MemoryCopy(srcRow, dstRow, rowBytes, rowBytes);
                    }
                }
            }
            finally
            {
                cropped.UnlockBits(data);
            }

            using var outMs = new MemoryStream();
            cropped.Save(outMs, ImageFormat.Png);
            return outMs.ToArray();
        }
        catch (Exception ex)
        {
            _logger.Warn(nameof(ScreenCaptureOcrService), $"Frame crop failed: {ex.Message}");
            return null;
        }
    }

    public byte[]? CaptureMonitorPng(DisplayMonitorInfo monitor)
    {
        try
        {
            int w = monitor.BoundsPx.Width;
            int h = monitor.BoundsPx.Height;
            if (w <= 0 || h <= 0) return null;

            using var bmp = new Bitmap(w, h, PixelFormat.Format32bppRgb);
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
            using var ms = new MemoryStream(monitorPng, writable: false);
            using var src = new Bitmap(ms);

            int x = Math.Clamp(cropPx.Left, 0, src.Width - 1);
            int y = Math.Clamp(cropPx.Top, 0, src.Height - 1);
            int w = Math.Clamp(cropPx.Width, 1, src.Width - x);
            int h = Math.Clamp(cropPx.Height, 1, src.Height - y);

            using var cropped = new Bitmap(w, h, PixelFormat.Format32bppRgb);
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

    private OcrEngine? GetOrCreateOcrEngine()
    {
        var cached = Volatile.Read(ref _ocrEngine);
        if (cached is not null) return cached;

        lock (_ocrLock)
        {
            return _ocrEngine ??= OcrEngine.TryCreateFromUserProfileLanguages();
        }
    }

    public async Task<string> RecognizeTextAsync(byte[] pngBytes)
    {
        try
        {
            var engine = GetOrCreateOcrEngine();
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
            using var inMs = new MemoryStream(pngBytes, writable: false);
            using var bmp = new Bitmap(inMs);
            using var bmpMs = new MemoryStream();
            bmp.Save(bmpMs, ImageFormat.Bmp);
            if (!bmpMs.TryGetBuffer(out ArraySegment<byte> bmpSeg) || bmpSeg.Array is null || bmpSeg.Count <= 14)
                return;
            int dibLen = bmpSeg.Count - 14;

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
                            bool ownedByClipboard = false;
                            nint ptr = 0;
                            try
                            {
                                ptr = GlobalLock(hGlobal);
                                if (ptr != 0)
                                {
                                    Marshal.Copy(bmpSeg.Array, bmpSeg.Offset + 14, ptr, dibLen);
                                    GlobalUnlock(hGlobal);
                                    ptr = 0;
                                    ownedByClipboard = SetClipboardData(CF_DIB, hGlobal) != 0;
                                }
                            }
                            finally
                            {
                                if (ptr != 0)
                                    GlobalUnlock(hGlobal);
                                if (!ownedByClipboard)
                                    GlobalFree(hGlobal);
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
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Cove Captures");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, $"Cove_{DateTime.Now:yyyyMMdd_HHmmss}.png");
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
    [DllImport("kernel32.dll")] private static extern nint GlobalFree(nint hMem);
}
