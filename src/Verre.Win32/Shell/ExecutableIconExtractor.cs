using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Verre.Win32.Shell;

/// <summary>
/// Extracts crisp high-res PNG icon bytes from live window handles (WM_GETICON / GCL_HICON)
/// with SHGetFileInfo fallback so UWP, Electron, Terminal, and classic Win32 apps all render cleanly.
/// </summary>
public static class ExecutableIconExtractor
{
    private const uint WM_GETICON = 0x007F;
    private const nint ICON_BIG = 1;
    private const nint ICON_SMALL2 = 2;
    private const int GCLP_HICON = -14;
    private const uint SHGFI_ICON = 0x000000100;
    private const uint SHGFI_LARGEICON = 0x000000000;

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

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern nint SendMessageTimeout(
        nint hWnd, uint Msg, nint wParam, nint lParam, uint fuFlags, uint uTimeout, out nint lpdwResult);

    [DllImport("user32.dll", EntryPoint = "GetClassLongPtr")]
    private static extern nint GetClassLongPtr(nint hWnd, int nIndex);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SHGetFileInfo(string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(nint hIcon);

    private static readonly ConcurrentDictionary<string, byte[]?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static byte[]? TryExtractIconPng(string? exePath, nint hwnd = 0)
    {
        string cacheKey = !string.IsNullOrWhiteSpace(exePath) ? exePath : $"hwnd:{hwnd}";

        if (Cache.TryGetValue(cacheKey, out var cached) && cached is not null)
            return cached;

        byte[]? bytes = null;

        // 1. Prefer live window icon (gives crisp icons for Electron, browsers, UWP, Terminal)
        if (hwnd != 0)
            bytes = TryExtractFromWindow(hwnd);

        // 2. Fallback to SHGetFileInfo on resolved executable path
        if (bytes is null && !string.IsNullOrWhiteSpace(exePath))
            bytes = TryExtractFromFile(exePath);

        if (bytes is not null)
            Cache[cacheKey] = bytes;

        return bytes;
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

    private static byte[]? TryExtractFromFile(string rawPath)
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
