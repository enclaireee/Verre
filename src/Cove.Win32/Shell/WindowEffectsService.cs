using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Cove.Core.Contracts;
using Cove.Win32.Native;

namespace Cove.Win32.Shell;

/// <summary>
/// Exposes DWM Acrylic blur, Win11 rounded corners, live DwmRegisterThumbnail previews,
/// pre-cloak window thumbnail snapshots, and Per-Monitor DPI display enumeration to UI layers
/// via Cove.Core's IWindowEffectsService contract.
/// </summary>
public sealed class WindowEffectsService : IWindowEffectsService
{
    public void ApplyToolWindowStyle(nint hwnd, bool noActivate = false, bool clickThrough = false) =>
        Win32Interop.ApplyToolWindowStyle(hwnd, noActivate, clickThrough);

    public void SetRoundedCorners(nint hwnd, bool round = true) =>
        Win32Interop.SetRoundedCorners(hwnd, round);

    public void EnableAcrylicBlur(nint hwnd, byte alpha, byte r, byte g, byte b) =>
        Win32Interop.EnableAcrylicBlur(hwnd, alpha, r, g, b);

    public void DisableBlur(nint hwnd) =>
        Win32Interop.DisableBlur(hwnd);

    public void ForceFocusWindow(nint hwnd) =>
        Win32Interop.ForceSetForegroundWindow(hwnd);

    public DisplayMonitorInfo GetPrimaryMonitor()
    {
        nint hMon = Win32Interop.MonitorFromWindow(0, Win32Interop.MONITOR_DEFAULTTOPRIMARY);
        return BuildMonitorInfo(hMon);
    }

    public DisplayMonitorInfo GetMonitorForCursor()
    {
        if (Win32Interop.GetCursorPos(out var pt))
        {
            nint hMon = Win32Interop.MonitorFromPoint(pt, Win32Interop.MONITOR_DEFAULTTONEAREST);
            if (hMon != 0)
                return BuildMonitorInfo(hMon);
        }
        return GetPrimaryMonitor();
    }

    public DisplayMonitorInfo GetMonitorByHandle(nint monitorHandle) =>
        monitorHandle != 0 ? BuildMonitorInfo(monitorHandle) : GetPrimaryMonitor();

    public IReadOnlyList<DisplayMonitorInfo> GetAllMonitors()
    {
        var list = new List<DisplayMonitorInfo>();
        Win32Interop.EnumDisplayMonitors(0, 0, (nint hMon, nint _, ref Win32Interop.RECT _, nint _) =>
        {
            list.Add(BuildMonitorInfo(hMon));
            return true;
        }, 0);

        if (list.Count == 0)
            list.Add(GetPrimaryMonitor());

        return list;
    }

    private static DisplayMonitorInfo BuildMonitorInfo(nint hMon)
    {
        var info = new Win32Interop.MONITORINFOEX { cbSize = Marshal.SizeOf<Win32Interop.MONITORINFOEX>() };
        if (!Win32Interop.GetMonitorInfo(hMon, ref info))
        {
            return new DisplayMonitorInfo(hMon, "DISPLAY1", true, new ScreenRect(0, 0, 1920, 1080), new ScreenRect(0, 32, 1920, 1080), 1.0);
        }

        double scale = 1.0;
        try
        {
            if (Win32Interop.GetDpiForMonitor(hMon, 0, out uint dpiX, out _) == 0 && dpiX >= 48)
                scale = dpiX / 96.0;
        }
        catch { }

        return new DisplayMonitorInfo(
            hMon,
            info.szDevice ?? "DISPLAY",
            (info.dwFlags & Win32Interop.MONITOR_DEFAULTTOPRIMARY) != 0,
            new ScreenRect(info.rcMonitor.Left, info.rcMonitor.Top, info.rcMonitor.Right, info.rcMonitor.Bottom),
            new ScreenRect(info.rcWork.Left, info.rcWork.Top, info.rcWork.Right, info.rcWork.Bottom),
            scale);
    }

    public nint RegisterDwmThumbnail(nint destinationHwnd, nint sourceHwnd)
    {
        if (destinationHwnd == 0 || sourceHwnd == 0 || destinationHwnd == sourceHwnd)
            return 0;

        int hr = Win32Interop.DwmRegisterThumbnail(destinationHwnd, sourceHwnd, out nint thumbId);
        return hr == 0 ? thumbId : 0;
    }

    public bool UpdateDwmThumbnail(nint thumbnailHandle, ScreenRect destinationRectPx, byte opacity = 255, ScreenRect? sourceRectPx = null)
    {
        if (thumbnailHandle == 0 || destinationRectPx.IsEmpty)
            return false;

        uint flags = Win32Interop.DWM_TNP_RECTDESTINATION |
                     Win32Interop.DWM_TNP_VISIBLE |
                     Win32Interop.DWM_TNP_OPACITY |
                     Win32Interop.DWM_TNP_SOURCECLIENTAREAONLY;

        var rcSrc = default(Win32Interop.RECT);
        if (sourceRectPx is { IsEmpty: false } src)
        {
            flags |= Win32Interop.DWM_TNP_RECTSOURCE;
            rcSrc = new Win32Interop.RECT
            {
                Left = src.Left,
                Top = src.Top,
                Right = src.Right,
                Bottom = src.Bottom
            };
        }

        var props = new Win32Interop.DWM_THUMBNAIL_PROPERTIES
        {
            dwFlags = flags,
            rcDestination = new Win32Interop.RECT
            {
                Left = destinationRectPx.Left,
                Top = destinationRectPx.Top,
                Right = destinationRectPx.Right,
                Bottom = destinationRectPx.Bottom
            },
            rcSource = rcSrc,
            opacity = opacity,
            fVisible = opacity > 0,
            fSourceClientAreaOnly = false
        };

        return Win32Interop.DwmUpdateThumbnailProperties(thumbnailHandle, ref props) == 0;
    }

    public bool TryQueryDwmThumbnailSourceSize(nint thumbnailHandle, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (thumbnailHandle == 0) return false;
        if (Win32Interop.DwmQueryThumbnailSourceSize(thumbnailHandle, out var sz) != 0)
            return false;

        width = sz.cx;
        height = sz.cy;
        return width > 0 && height > 0;
    }

    public void UnregisterDwmThumbnail(nint thumbnailHandle)
    {
        if (thumbnailHandle != 0)
            Win32Interop.DwmUnregisterThumbnail(thumbnailHandle);
    }

    public byte[]? CaptureWindowThumbnailPng(nint sourceHwnd, int maxWidth = 360)
    {
        if (sourceHwnd == 0 || !Win32Interop.IsWindow(sourceHwnd) || Win32Interop.IsIconic(sourceHwnd))
            return null;

        try
        {
            if (!Win32Interop.GetWindowRect(sourceHwnd, out var rect))
                return null;

            int srcW = rect.Width;
            int srcH = rect.Height;
            if (srcW < 32 || srcH < 32)
                return null;

            using var fullBmp = new Bitmap(srcW, srcH, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(fullBmp))
            {
                nint hdc = g.GetHdc();
                try
                {
                    if (!Win32Interop.PrintWindow(sourceHwnd, hdc, Win32Interop.PW_RENDERFULLCONTENT))
                        return null;
                }
                finally
                {
                    g.ReleaseHdc(hdc);
                }
            }

            double scale = srcW > maxWidth ? (double)maxWidth / srcW : 1.0;
            int dstW = Math.Max(1, (int)Math.Round(srcW * scale));
            int dstH = Math.Max(1, (int)Math.Round(srcH * scale));

            using var scaled = new Bitmap(dstW, dstH, PixelFormat.Format32bppPArgb);
            using (var gs = Graphics.FromImage(scaled))
            {
                gs.InterpolationMode = InterpolationMode.HighQualityBicubic;
                gs.DrawImage(fullBmp, 0, 0, dstW, dstH);
            }

            using var ms = new MemoryStream();
            scaled.Save(ms, ImageFormat.Png);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }
}
