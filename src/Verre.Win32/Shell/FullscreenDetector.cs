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
    private bool _isFullscreen;

    public bool IsFullscreenActive => _isFullscreen;
    public event EventHandler<bool>? FullscreenStateChanged;

    public void Start()
    {
        _pollTimer ??= new Timer(_ => Check(), null, TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(600));
    }

    private void Check()
    {
        bool detected = EvaluateFullscreen();
        if (detected != _isFullscreen)
        {
            _isFullscreen = detected;
            FullscreenStateChanged?.Invoke(this, detected);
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

        if (!Win32Interop.GetWindowRect(fg, out var rect))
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
        _pollTimer?.Dispose();
    }
}
