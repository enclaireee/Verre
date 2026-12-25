using System.Runtime.InteropServices;
using Cove.Core.Contracts;
using Cove.Win32.Native;

namespace Cove.Win32.Shell;

/// <summary>
/// Event-driven detector for fullscreen games or videos covering the primary monitor so Cove can
/// gracefully hide and pause visual updates (~0% CPU overhead). Triggers immediately on
/// EVENT_SYSTEM_FOREGROUND and foreground EVENT_OBJECT_LOCATIONCHANGE with a low-frequency 2.5s fallback.
/// </summary>
public sealed class FullscreenDetector : IFullscreenDetector
{
    private static readonly int MonitorInfoSize = Marshal.SizeOf<Win32Interop.MONITORINFO>();
    private static readonly string[] IgnoredShellClasses =
    [
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow"
    ];

    private readonly int _ownProcessId = Environment.ProcessId;
    private readonly Win32Interop.WinEventDelegate _winEventDelegate;
    private nint _foregroundHook;
    private nint _locationHook;
    private Timer? _debounceTimer;
    private Timer? _pollTimer;
    private int _isChecking;
    private nint _lastFgHwnd;
    private bool _lastFgIgnored;
    private volatile bool _isFullscreen;
    private volatile bool _disposed;

    public bool IsFullscreenActive => _isFullscreen;
    public event EventHandler<bool>? FullscreenStateChanged;

    public FullscreenDetector()
    {
        _winEventDelegate = OnWinEvent;
    }

    public void Start()
    {
        if (_disposed || _pollTimer is not null) return;

        _debounceTimer = new Timer(_ => Check(), null, Timeout.Infinite, Timeout.Infinite);

        uint flags = Win32Interop.WINEVENT_OUTOFCONTEXT | Win32Interop.WINEVENT_SKIPOWNPROCESS;
        _foregroundHook = Win32Interop.SetWinEventHook(
            Win32Interop.EVENT_SYSTEM_FOREGROUND,
            Win32Interop.EVENT_SYSTEM_FOREGROUND,
            0, _winEventDelegate, 0, 0, flags);

        _locationHook = Win32Interop.SetWinEventHook(
            Win32Interop.EVENT_OBJECT_LOCATIONCHANGE,
            Win32Interop.EVENT_OBJECT_LOCATIONCHANGE,
            0, _winEventDelegate, 0, 0, flags);

        _pollTimer = new Timer(_ => Check(), null, TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(2500));
    }

    private void OnWinEvent(
        nint hWinEventHook,
        uint eventType,
        nint hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (_disposed || idObject != 0 || idChild != 0 || hwnd == 0)
            return;

        if (eventType == Win32Interop.EVENT_OBJECT_LOCATIONCHANGE)
        {
            nint fg = Win32Interop.GetForegroundWindow();
            if (hwnd != fg)
                return;
        }

        try { _debounceTimer?.Change(120, Timeout.Infinite); }
        catch (ObjectDisposedException) { }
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

        if (fg == _lastFgHwnd)
        {
            if (_lastFgIgnored)
                return false;
        }
        else
        {
            Win32Interop.GetWindowThreadProcessId(fg, out uint pid);
            bool ignored = pid == (uint)_ownProcessId ||
                           Win32Interop.WindowClassMatchesAny(fg, IgnoredShellClasses);
            _lastFgHwnd = fg;
            _lastFgIgnored = ignored;
            if (ignored)
                return false;
        }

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
        var info = new Win32Interop.MONITORINFO { cbSize = MonitorInfoSize };
        if (!Win32Interop.GetMonitorInfo(monitor, ref info))
            return false;

        // Only hide Cove when the primary monitor itself has a fullscreen window.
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
        if (_disposed) return;
        _disposed = true;
        _debounceTimer?.Dispose();
        _pollTimer?.Dispose();
        if (_foregroundHook != 0)
        {
            Win32Interop.UnhookWinEvent(_foregroundHook);
            _foregroundHook = 0;
        }
        if (_locationHook != 0)
        {
            Win32Interop.UnhookWinEvent(_locationHook);
            _locationHook = 0;
        }
    }
}
