using System.Runtime.InteropServices;
using Verre.Core.Contracts;
using Verre.Win32.Native;

namespace Verre.Win32.Shell;

/// <summary>
/// Detects when a fullscreen game or video covers the primary monitor so Verre can
/// gracefully hide and pause all visual updates (~0% CPU overhead).
/// </summary>
public sealed class FullscreenDetector : IFullscreenDetector
{
    private static readonly HashSet<string> IgnoredShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow"
    };

    private readonly int _ownProcessId = Environment.ProcessId;
    private Timer? _pollTimer;
    private int _isChecking;
    private volatile bool _isFullscreen;
    private volatile bool _disposed;

    public bool IsFullscreenActive => _isFullscreen;
    public event EventHandler<bool>? FullscreenStateChanged;

    public void Start()
    {
        if (_disposed) return;
        _pollTimer ??= new Timer(_ => Check(), null, TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(600));
    }

    private void Check()
    {
        if (_disposed || Interlocked.Exchange(ref _isChecking, 1) != 0)
            return;

        try
        {
            bool detected = EvaluateFullscreen();
            if (detected != _isFullscreen)
            {
                _isFullscreen = detected;
                try { FullscreenStateChanged?.Invoke(this, detected); }
                catch { }
            }
        }
        catch
        {
            // Ignore transient window destruction races.
        }
        finally
        {
            Interlocked.Exchange(ref _isChecking, 0);
        }
    }

    private bool EvaluateFullscreen()
    {
        nint fg = Win32Interop.GetForegroundWindow();
        if (fg == 0 || !Win32Interop.IsWindowVisible(fg) || Win32Interop.IsIconic(fg))
            return false;

        Win32Interop.GetWindowThreadProcessId(fg, out uint pid);
        if (pid == (uint)_ownProcessId)
            return false;

        string cls = Win32Interop.GetWindowClassName(fg);
        if (IgnoredShellClasses.Contains(cls))
            return false;

        // A normal maximized desktop app with standard frame (caption + resize border) is NOT fullscreen,
        // even when AppBar space reservation is disabled and the taskbar work area is expanded to monitor bottom.
        int style = Win32Interop.GetWindowLong(fg, Win32Interop.GWL_STYLE);
        if (Win32Interop.IsZoomed(fg) &&
            (style & Win32Interop.WS_CAPTION) == Win32Interop.WS_CAPTION &&
            (style & Win32Interop.WS_THICKFRAME) != 0)
        {
            return false;
        }

        // Use DWM extended frame bounds so Windows 11's invisible 8px maximized resize border
        // does not falsely inflate a window's rectangle to match the monitor bounds.
        if (!Win32Interop.TryGetExtendedFrameBounds(fg, out var rect) &&
            !Win32Interop.GetWindowRect(fg, out rect))
            return false;

        nint monitor = Win32Interop.MonitorFromWindow(fg, Win32Interop.MONITOR_DEFAULTTONEAREST);
        var info = new Win32Interop.MONITORINFO { cbSize = Marshal.SizeOf<Win32Interop.MONITORINFO>() };
        if (!Win32Interop.GetMonitorInfo(monitor, ref info))
            return false;

        // Only hide Verre when the primary monitor itself has a fullscreen window.
        if ((info.dwFlags & Win32Interop.MONITOR_DEFAULTTOPRIMARY) == 0)
            return false;

        const int tolerance = 2;
        return rect.Left <= info.rcMonitor.Left + tolerance &&
               rect.Top <= info.rcMonitor.Top + tolerance &&
               rect.Right >= info.rcMonitor.Right - tolerance &&
               rect.Bottom >= info.rcMonitor.Bottom - tolerance;
    }

    public void Dispose()
    {
        _disposed = true;
        _pollTimer?.Dispose();
    }
}
