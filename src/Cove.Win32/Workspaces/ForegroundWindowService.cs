using Cove.Core.Contracts;
using Cove.Win32.Native;

namespace Cove.Win32.Workspaces;

/// <summary>
/// Watches the active foreground window using SetWinEventHook (zero-polling on idle)
/// and provides Always-on-Top / Minimize / Close actions for the Left Top Bar pill.
/// </summary>
public sealed class ForegroundWindowService : IForegroundWindowService
{
    private static readonly string[] ShellClasses =
    [
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd"
    ];

    private readonly int _ownProcessId = Environment.ProcessId;
    private Win32Interop.WinEventDelegate? _hookDelegate;
    private nint _hookHandle;
    private bool _started;
    private bool _disposed;
    private ActiveAppSnapshot _current = new(0, 0, "Desktop", "Desktop", null, false, true);

    public ActiveAppSnapshot Current => _current;
    public event EventHandler<ActiveAppSnapshot>? ForegroundChanged;

    public void Start()
    {
        if (_started || _disposed) return;
        _started = true;

        _hookDelegate = OnWinEvent;
        _hookHandle = Win32Interop.SetWinEventHook(
            Win32Interop.EVENT_SYSTEM_FOREGROUND,
            Win32Interop.EVENT_SYSTEM_FOREGROUND,
            0,
            _hookDelegate,
            0,
            0,
            Win32Interop.WINEVENT_OUTOFCONTEXT | Win32Interop.WINEVENT_SKIPOWNPROCESS);

        UpdateFromHandle(Win32Interop.GetForegroundWindow());
    }

    private void OnWinEvent(nint hWinEventHook, uint eventType, nint hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (!_disposed)
            UpdateFromHandle(hwnd);
    }

    private void UpdateFromHandle(nint hwnd)
    {
        if (hwnd == 0)
            return;

        Win32Interop.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == (uint)_ownProcessId)
            return; // Keep previous user app active when clicking Cove's own bar/flyout!

        if (Win32Interop.WindowClassMatchesAny(hwnd, ShellClasses))
        {
            Publish(new ActiveAppSnapshot(hwnd, (int)pid, "Desktop", "Desktop", null, false, true));
            return;
        }

        string title = Win32Interop.GetWindowTitle(hwnd);
        string? exePath = ProcessMetadataCache.TryGetExecutablePath(pid);
        string appName;
        if (!string.IsNullOrWhiteSpace(exePath))
        {
            appName = ProcessMetadataCache.GetFriendlyName(exePath);
        }
        else if (!string.IsNullOrWhiteSpace(title))
        {
            appName = title.Length > 24 ? title[..24] + "…" : title;
        }
        else
        {
            appName = "Windows";
        }

        int exStyle = Win32Interop.GetWindowLong(hwnd, Win32Interop.GWL_EXSTYLE);
        bool isTopmost = (exStyle & Win32Interop.WS_EX_TOPMOST) != 0;

        Publish(new ActiveAppSnapshot(hwnd, (int)pid, appName, title, exePath, isTopmost, false));
    }

    private void Publish(ActiveAppSnapshot snapshot)
    {
        _current = snapshot;
        ForegroundChanged?.Invoke(this, snapshot);
    }

    public void ToggleAlwaysOnTop(nint hwnd)
    {
        if (hwnd == 0) return;
        int exStyle = Win32Interop.GetWindowLong(hwnd, Win32Interop.GWL_EXSTYLE);
        bool currentlyTopmost = (exStyle & Win32Interop.WS_EX_TOPMOST) != 0;
        nint insertAfter = currentlyTopmost ? Win32Interop.HWND_NOTOPMOST : Win32Interop.HWND_TOPMOST;
        Win32Interop.SetWindowPos(hwnd, insertAfter, 0, 0, 0, 0, Win32Interop.SWP_NOMOVE | Win32Interop.SWP_NOSIZE | Win32Interop.SWP_NOACTIVATE);
        UpdateFromHandle(hwnd);
    }

    public void CloseWindow(nint hwnd)
    {
        if (hwnd != 0)
            Win32Interop.PostMessage(hwnd, Win32Interop.WM_CLOSE, 0, 0);
    }

    public void MinimizeWindow(nint hwnd)
    {
        if (hwnd != 0)
            Win32Interop.ShowWindow(hwnd, Win32Interop.SW_MINIMIZE);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _started = false;
        if (_hookHandle != 0)
        {
            Win32Interop.UnhookWinEvent(_hookHandle);
            _hookHandle = 0;
        }
        _hookDelegate = null;
    }
}
