using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Verre.Win32.Shell;

/// <summary>
/// Extracts crisp high-resolution (up to 256x256) PNG icon bytes using Windows Shell
/// IShellItemImageFactory (with full 32-bit ARGB alpha preservation via GetDIBits),
/// live WM_GETICON for UWP/PWA/dynamic windows, and SHGetFileInfo fallback.
/// </summary>
public static class ExecutableIconExtractor
{
    private const uint WM_GETICON = 0x007F;
    private const nint ICON_BIG = 1;
    private const nint ICON_SMALL2 = 2;
    private const int GCLP_HICON = -14;
    private const uint SHGFI_ICON = 0x000000100;
    private const uint SHGFI_LARGEICON = 0x000000000;
    private const uint BI_RGB = 0;
    private const uint DIB_RGB_COLORS = 0;

    [Flags]
    private enum SIIGBF : uint
    {
        ResizeToFit = 0x00,
        BiggerSizeOk = 0x01,
        MemoryOnly = 0x02,
        IconOnly = 0x04,
        ThumbnailOnly = 0x08,
        InCacheOnly = 0x10
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int cx;
        public int cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public nint bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public nint hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [ComImport]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(SIZE size, SIIGBF flags, out nint phbm);
    }

    private static readonly Guid IidShellItemImageFactory = new("bcc18b79-ba16-442f-80c4-8a59c30c463b");

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
        nint pbc,
        [In] ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory ppv);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern nint SendMessageTimeout(
        nint hWnd, uint Msg, nint wParam, nint lParam, uint fuFlags, uint uTimeout, out nint lpdwResult);

    [DllImport("user32.dll", EntryPoint = "GetClassLongPtr")]
    private static extern nint GetClassLongPtr(nint hWnd, int nIndex);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SHGetFileInfo(string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(nint hIcon);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteObject(nint hObject);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int GetObject(nint hObject, int nCount, out BITMAP lpObject);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern nint CreateCompatibleDC(nint hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteDC(nint hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int GetDIBits(
        nint hdc, nint hbm, uint start, uint cLines, [Out] byte[] lpvBits, ref BITMAPINFO lpbmi, uint usage);

    private static readonly ConcurrentDictionary<string, byte[]?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static byte[]? TryExtractIconPng(string? exePath, nint hwnd = 0)
    {
        bool preferWindowIcon = IsHostProxyExecutable(exePath);
        string cacheKey = !string.IsNullOrWhiteSpace(exePath) && !preferWindowIcon
            ? exePath
            : $"hwnd:{hwnd}:{exePath}";

        if (Cache.TryGetValue(cacheKey, out var cached) && cached is not null)
            return cached;

        byte[]? bytes = null;

        if (preferWindowIcon && hwnd != 0)
            bytes = TryExtractFromWindow(hwnd);

        // 1. High-res 256x256 Shell Icon via IShellItemImageFactory (razor-sharp at 1.45x HiDPI magnification!)
        if (bytes is null && !string.IsNullOrWhiteSpace(exePath))
            bytes = TryExtractHighResFromFile(exePath, targetSizePx: 256);

        // 2. Fallback to live window icon (useful for UWP, Electron PWAs, or virtual processes)
        if (bytes is null && hwnd != 0)
            bytes = TryExtractFromWindow(hwnd);

        // 3. Final fallback to SHGetFileInfo
        if (bytes is null && !string.IsNullOrWhiteSpace(exePath))
            bytes = TryExtractLegacyFromFile(exePath);

        if (bytes is not null)
        {
            if (Cache.Count > 256)
                Cache.Clear();
            Cache[cacheKey] = bytes;
        }

        return bytes;
    }

    private static bool IsHostProxyExecutable(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath))
            return true;

        string name = Path.GetFileNameWithoutExtension(exePath);
        return name.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("chrome_proxy", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("msedge_proxy", StringComparison.OrdinalIgnoreCase);
    }

    private static byte[]? TryExtractHighResFromFile(string rawPath, int targetSizePx)
    {
        try
        {
            string? resolved = ResolveExecutablePath(rawPath);
            if (resolved is null || !File.Exists(resolved))
                return null;

            Guid iid = IidShellItemImageFactory;
            int hr = SHCreateItemFromParsingName(resolved, 0, ref iid, out var factory);
            if (hr != 0 || factory is null)
                return null;

            nint hBitmap = 0;
            try
            {
                hr = factory.GetImage(
                    new SIZE { cx = targetSizePx, cy = targetSizePx },
                    SIIGBF.IconOnly | SIIGBF.BiggerSizeOk,
                    out hBitmap);

                if (hr != 0 || hBitmap == 0)
                    return null;

                return HBitmapToArgbPng(hBitmap);
            }
            finally
            {
                if (hBitmap != 0)
                    DeleteObject(hBitmap);
                Marshal.ReleaseComObject(factory);
            }
        }
        catch
        {
            return null;
        }
    }

    private static byte[]? HBitmapToArgbPng(nint hBitmap)
    {
        if (GetObject(hBitmap, Marshal.SizeOf<BITMAP>(), out var bm) == 0 || bm.bmWidth <= 0 || bm.bmHeight <= 0)
            return null;

        int width = bm.bmWidth;
        int height = bm.bmHeight;
        int byteCount = width * height * 4;
        var pixels = new byte[byteCount];

        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height, // Top-down DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = BI_RGB
            }
        };

        nint hdc = CreateCompatibleDC(0);
        if (hdc == 0)
            return null;

        try
        {
            int lines = GetDIBits(hdc, hBitmap, 0, (uint)height, pixels, ref bmi, DIB_RGB_COLORS);
            if (lines == 0)
                return null;
        }
        finally
        {
            DeleteDC(hdc);
        }

        // Verify alpha channel isn't completely zeroed (some legacy 24-bit icons have all-0 alpha)
        bool hasAnyAlpha = false;
        for (int i = 3; i < pixels.Length; i += 4)
        {
            if (pixels[i] != 0)
            {
                hasAnyAlpha = true;
                break;
            }
        }

        if (!hasAnyAlpha)
        {
            for (int i = 3; i < pixels.Length; i += 4)
                pixels[i] = 255;
        }

        using var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        var rect = new Rectangle(0, 0, width, height);
        var data = bmp.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            Marshal.Copy(pixels, 0, data.Scan0, pixels.Length);
        }
        finally
        {
            bmp.UnlockBits(data);
        }

        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    private static byte[]? TryExtractFromWindow(nint hwnd)
    {
        try
        {
            nint hIcon = 0;
            SendMessageTimeout(hwnd, WM_GETICON, ICON_BIG, 0, 0x0002, 120, out hIcon);
            if (hIcon == 0)
                SendMessageTimeout(hwnd, WM_GETICON, ICON_SMALL2, 0, 0x0002, 120, out hIcon);
            if (hIcon == 0)
                hIcon = GetClassLongPtr(hwnd, GCLP_HICON);

            if (hIcon == 0)
                return null;

            using var icon = Icon.FromHandle(hIcon);
            return IconToPng(icon);
        }
        catch
        {
            return null;
        }
    }

    private static byte[]? TryExtractLegacyFromFile(string rawPath)
    {
        try
        {
            string? resolved = ResolveExecutablePath(rawPath);
            if (resolved is null || !File.Exists(resolved))
                return null;

            var shfi = new SHFILEINFO();
            nint res = SHGetFileInfo(resolved, 0, ref shfi, (uint)Marshal.SizeOf<SHFILEINFO>(), SHGFI_ICON | SHGFI_LARGEICON);
            if (res != 0 && shfi.hIcon != 0)
            {
                try
                {
                    using var icon = Icon.FromHandle(shfi.hIcon);
                    return IconToPng(icon);
                }
                finally
                {
                    DestroyIcon(shfi.hIcon);
                }
            }

            using var fallback = Icon.ExtractAssociatedIcon(resolved);
            return fallback is null ? null : IconToPng(fallback);
        }
        catch
        {
            return null;
        }
    }

    private static byte[] IconToPng(Icon icon)
    {
        using var bmp = icon.ToBitmap();
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    private static string? ResolveExecutablePath(string rawPath)
    {
        if (File.Exists(rawPath))
            return rawPath;

        string? envPath = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(envPath))
            return null;

        foreach (string dir in envPath.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(dir.Trim(), rawPath);
                if (File.Exists(candidate))
                    return candidate;
            }
            catch { }
        }

        return null;
    }
}
