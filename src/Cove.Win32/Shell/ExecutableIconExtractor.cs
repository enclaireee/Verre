using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Cove.Win32.Shell;

/// <summary>
/// Extracts crisp high-resolution (128x128, strictly off-LOH) PNG icon bytes using Windows Shell
/// IShellItemImageFactory (with zero-intermediate-buffer GetDIBits directly into LockBits.Scan0),
/// live WM_GETICON for UWP/PWA/dynamic windows, and SHGetFileInfo fallback.
/// Backed by a thread-safe bounded LRU cache with negative-lookup caching and PATH directory caching.
/// </summary>
public static class ExecutableIconExtractor
{
    private const int DefaultIconSizePx = 128; // 128x128x4 = 64 KB (strictly < 85 KB LOH threshold)
    private const int MaxCacheEntries = 192;

    private const uint WM_GETICON = 0x007F;
    private const nint ICON_BIG = 1;
    private const nint ICON_SMALL2 = 2;
    private const int GCLP_HICON = -14;
    private const uint SHGFI_ICON = 0x000000100;
    private const uint SHGFI_LARGEICON = 0x000000000;
    private const uint SHGFI_USEFILEATTRIBUTES = 0x000000010;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;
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
    private static readonly int BitmapStructSize = Marshal.SizeOf<BITMAP>();
    private static readonly uint BitmapInfoHeaderSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>();
    private static readonly uint ShFileInfoSize = (uint)Marshal.SizeOf<SHFILEINFO>();

    private static readonly Lazy<string[]> CachedPathDirs = new(() =>
    {
        string? envPath = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(envPath))
            return Array.Empty<string>();
        return envPath.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    });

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
        nint hdc, nint hbm, uint start, uint cLines, nint lpvBits, ref BITMAPINFO lpbmi, uint usage);

    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, LinkedListNode<CacheEntry>> CacheMap = new(StringComparer.OrdinalIgnoreCase);
    private static readonly LinkedList<CacheEntry> CacheLru = new();

    private readonly record struct CacheEntry(string Key, nint Hwnd, byte[]? Bytes);

    public static byte[]? TryExtractIconPng(string? exePath, nint hwnd = 0)
    {
        bool isExtLookup = !string.IsNullOrWhiteSpace(exePath) &&
                           exePath.StartsWith("ext:", StringComparison.OrdinalIgnoreCase);
        bool preferWindowIcon = !isExtLookup && IsHostProxyExecutable(exePath);
        string cacheKey = !string.IsNullOrWhiteSpace(exePath) && !preferWindowIcon
            ? exePath
            : $"hwnd:{hwnd}:{exePath}";

        if (TryGetCached(cacheKey, out var cachedBytes))
            return cachedBytes;

        byte[]? bytes = null;

        if (isExtLookup)
        {
            string ext = exePath!["ext:".Length..];
            bytes = TryExtractByExtension(ext);
        }
        else
        {
            if (preferWindowIcon && hwnd != 0)
                bytes = TryExtractFromWindow(hwnd);

            string? resolved = !string.IsNullOrWhiteSpace(exePath) ? ResolveExecutablePath(exePath) : null;

            // 1. Crisp 128x128 Shell Icon via IShellItemImageFactory (off-LOH & sharp at HiDPI magnification)
            if (bytes is null && resolved is not null)
                bytes = TryExtractHighResFromFile(resolved, targetSizePx: DefaultIconSizePx);

            // 2. Fallback to live window icon (useful for UWP, Electron PWAs, or virtual processes)
            if (bytes is null && hwnd != 0)
                bytes = TryExtractFromWindow(hwnd);

            // 3. Final fallback to SHGetFileInfo
            if (bytes is null && resolved is not null)
                bytes = TryExtractLegacyFromFile(resolved);
        }

        // Cache both hits and negative misses (avoids repeated COM/SHGetFileInfo/PATH scans on missing icons)
        PutCached(cacheKey, preferWindowIcon || string.IsNullOrWhiteSpace(exePath) ? hwnd : 0, bytes);
        return bytes;
    }

    private static bool TryGetCached(string key, out byte[]? bytes)
    {
        lock (CacheLock)
        {
            if (CacheMap.TryGetValue(key, out var node))
            {
                CacheLru.Remove(node);
                CacheLru.AddFirst(node);
                bytes = node.Value.Bytes;
                return true;
            }
        }
        bytes = null;
        return false;
    }

    private static void PutCached(string key, nint hwnd, byte[]? bytes)
    {
        lock (CacheLock)
        {
            if (CacheMap.TryGetValue(key, out var existing))
            {
                CacheLru.Remove(existing);
                existing.Value = new CacheEntry(key, hwnd, bytes);
                CacheLru.AddFirst(existing);
                return;
            }

            // Prune stale window-handle entries first when approaching capacity
            if (CacheMap.Count >= MaxCacheEntries)
            {
                var cur = CacheLru.Last;
                while (cur is not null && CacheMap.Count >= MaxCacheEntries)
                {
                    var prev = cur.Previous;
                    if (cur.Value.Hwnd != 0 && !Cove.Win32.Native.Win32Interop.IsWindow(cur.Value.Hwnd))
                    {
                        CacheMap.Remove(cur.Value.Key);
                        CacheLru.Remove(cur);
                    }
                    cur = prev;
                }

                while (CacheMap.Count >= MaxCacheEntries && CacheLru.Last is { } oldest)
                {
                    CacheMap.Remove(oldest.Value.Key);
                    CacheLru.RemoveLast();
                }
            }

            var node = new LinkedListNode<CacheEntry>(new CacheEntry(key, hwnd, bytes));
            CacheLru.AddFirst(node);
            CacheMap[key] = node;
        }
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

    private static byte[]? TryExtractByExtension(string extension)
    {
        try
        {
            string fakeFile = extension.StartsWith('.') ? $"file{extension}" : $"file.{extension}";
            var shfi = new SHFILEINFO();
            nint res = SHGetFileInfo(
                fakeFile,
                FILE_ATTRIBUTE_NORMAL,
                ref shfi,
                ShFileInfoSize,
                SHGFI_ICON | SHGFI_LARGEICON | SHGFI_USEFILEATTRIBUTES);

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
        }
        catch { }

        return null;
    }

    private static byte[]? TryExtractHighResFromFile(string resolvedPath, int targetSizePx)
    {
        try
        {
            Guid iid = IidShellItemImageFactory;
            int hr = SHCreateItemFromParsingName(resolvedPath, 0, ref iid, out var factory);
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

    private static unsafe byte[]? HBitmapToArgbPng(nint hBitmap)
    {
        if (GetObject(hBitmap, BitmapStructSize, out var bm) == 0 || bm.bmWidth <= 0 || bm.bmHeight <= 0)
            return null;

        int width = bm.bmWidth;
        int height = bm.bmHeight;

        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = BitmapInfoHeaderSize,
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
            using var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            var rect = new Rectangle(0, 0, width, height);
            var data = bmp.LockBits(rect, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            try
            {
                // Copy DIB bits directly into Bitmap.Scan0 (zero intermediate pixel byte[] allocation!)
                int lines = GetDIBits(hdc, hBitmap, 0, (uint)height, data.Scan0, ref bmi, DIB_RGB_COLORS);
                if (lines == 0)
                    return null;

                // Verify alpha channel isn't completely zeroed (some legacy 24-bit icons have all-0 alpha)
                byte* ptr = (byte*)data.Scan0;
                int totalBytes = Math.Abs(data.Stride) * height;
                bool hasAnyAlpha = false;
                for (int i = 3; i < totalBytes; i += 4)
                {
                    if (ptr[i] != 0)
                    {
                        hasAnyAlpha = true;
                        break;
                    }
                }

                if (!hasAnyAlpha)
                {
                    for (int i = 3; i < totalBytes; i += 4)
                        ptr[i] = 255;
                }
            }
            finally
            {
                bmp.UnlockBits(data);
            }

            using var ms = new MemoryStream(8192);
            bmp.Save(ms, ImageFormat.Png);
            return ms.ToArray();
        }
        finally
        {
            DeleteDC(hdc);
        }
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

    private static byte[]? TryExtractLegacyFromFile(string resolvedPath)
    {
        try
        {
            var shfi = new SHFILEINFO();
            nint res = SHGetFileInfo(resolvedPath, 0, ref shfi, ShFileInfoSize, SHGFI_ICON | SHGFI_LARGEICON);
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

            using var fallback = Icon.ExtractAssociatedIcon(resolvedPath);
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
        using var ms = new MemoryStream(4096);
        bmp.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    private static string? ResolveExecutablePath(string rawPath)
    {
        if (File.Exists(rawPath) || Directory.Exists(rawPath))
            return rawPath;

        string[] dirs = CachedPathDirs.Value;
        for (int i = 0; i < dirs.Length; i++)
        {
            try
            {
                string candidate = Path.Combine(dirs[i], rawPath);
                if (File.Exists(candidate))
                    return candidate;
            }
            catch { }
        }

        return null;
    }
}
