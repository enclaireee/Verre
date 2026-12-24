using System.Runtime.InteropServices;
using Verre.Core.Contracts;
using Verre.Win32.Native;

namespace Verre.Win32.Shell;

/// <summary>
/// Triple-safe native Windows taskbar visibility guard.
/// Never touches explorer.exe or registry — only toggles Shell_TrayWnd visibility
/// and expands/restores the primary monitor work area so maximized apps fill all the way down.
/// Guarantees unconditional restoration on Dispose, ProcessExit, and UnhandledException.
/// </summary>
public sealed class TaskbarGuard : ITaskbarGuard
{
    private readonly IShellLogger _logger;
    private readonly object _sync = new();
    private Win32Interop.RECT? _savedWorkArea;
    private bool _hidden;
    private bool _disposed;

    public bool IsNativeTaskbarHidden => _hidden;

    public TaskbarGuard(IShellLogger logger)
    {
        _logger = logger;
        AppDomain.CurrentDomain.ProcessExit += OnEmergencyExit;
        AppDomain.CurrentDomain.UnhandledException += OnEmergencyExit;
    }

    public void HideNativeTaskbar()
    {
        lock (_sync)
        {
            if (_disposed) return;

            if (_savedWorkArea is null && TryGetWorkArea(out var currentWork))
                _savedWorkArea = currentWork;

            SetAllTaskbarsVisible(false);
            _hidden = true;
            ExpandPrimaryWorkAreaToMonitorBottom();
            _logger.Info(nameof(TaskbarGuard), "Native Windows taskbar hidden cleanly and work area expanded to bottom edge.");
        }
    }

    public void RestoreNativeTaskbar()
    {
        lock (_sync)
        {
            SetAllTaskbarsVisible(true);
            RestorePrimaryWorkAreaBottom();
            _hidden = false;
            _logger.Info(nameof(TaskbarGuard), "Native Windows taskbar and work area restored.");
        }
    }

    public void ToggleNativeTaskbar()
    {
        if (_hidden)
            RestoreNativeTaskbar();
        else
            HideNativeTaskbar();
    }

    public void ReapplyWorkAreaIfHidden()
    {
        lock (_sync)
        {
            if (_disposed || !_hidden) return;
            ExpandPrimaryWorkAreaToMonitorBottom();
        }
    }

    private static void SetAllTaskbarsVisible(bool visible)
    {
        int cmd = visible ? Win32Interop.SW_SHOW : Win32Interop.SW_HIDE;

        nint primary = Win32Interop.FindWindow("Shell_TrayWnd", null);
        if (primary != 0)
            Win32Interop.ShowWindow(primary, cmd);

        nint secondary = 0;
        while (true)
        {
            secondary = Win32Interop.FindWindowEx(0, secondary, "Shell_SecondaryTrayWnd", null);
            if (secondary == 0)
                break;
            Win32Interop.ShowWindow(secondary, cmd);
        }
    }

    private static bool TryGetWorkArea(out Win32Interop.RECT rect)
    {
        rect = default;
        return Win32Interop.SystemParametersInfo(Win32Interop.SPI_GETWORKAREA, 0, ref rect, 0);
    }

    private void ExpandPrimaryWorkAreaToMonitorBottom()
    {
        nint monitor = Win32Interop.MonitorFromWindow(0, Win32Interop.MONITOR_DEFAULTTOPRIMARY);
        var info = new Win32Interop.MONITORINFO { cbSize = Marshal.SizeOf<Win32Interop.MONITORINFO>() };
        if (!Win32Interop.GetMonitorInfo(monitor, ref info))
            return;

        if (!TryGetWorkArea(out var work))
            return;

        // Only expand the bottom edge so any reserved top bar (AppBar) space stays intact.
        if (work.Bottom < info.rcMonitor.Bottom)
        {
            work.Bottom = info.rcMonitor.Bottom;
            // Important: use fWinIni = 0 and do NOT broadcast WM_SETTINGCHANGE(SPI_SETWORKAREA).
            // Windows 11 Explorer responds to that broadcast by immediately recalculating AppBars
            // and snapping work.Bottom right back above the hidden taskbar.
            bool ok = Win32Interop.SystemParametersInfo(Win32Interop.SPI_SETWORKAREA, 0, ref work, 0);
            TryGetWorkArea(out var after);
            _logger.Info(
                nameof(TaskbarGuard),
                $"WorkArea expanded: ok={ok} after=({after.Left},{after.Top},{after.Right},{after.Bottom})");
        }
    }

    private void RestorePrimaryWorkAreaBottom()
    {
        if (_savedWorkArea is not { } saved)
            return;

        Win32Interop.RECT restore;
        if (TryGetWorkArea(out var current))
        {
            // Keep current Top (in case Verre's TopBar is still registered) while restoring the taskbar's bottom reservation.
            restore = current;
            restore.Bottom = Math.Min(current.Bottom, saved.Bottom);
        }
        else
        {
            restore = saved;
        }

        if (Win32Interop.SystemParametersInfo(Win32Interop.SPI_SETWORKAREA, 0, ref restore, 0))
            Win32Interop.SendNotifyMessage(Win32Interop.HWND_BROADCAST, Win32Interop.WM_SETTINGCHANGE, (nint)Win32Interop.SPI_SETWORKAREA, 0);

        _savedWorkArea = null;
    }

    private void OnEmergencyExit(object? sender, EventArgs e)
    {
        if (_hidden)
        {
            SetAllTaskbarsVisible(true);
            RestorePrimaryWorkAreaBottom();
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            if (_hidden)
            {
                SetAllTaskbarsVisible(true);
                RestorePrimaryWorkAreaBottom();
            }
            _hidden = false;
        }
        AppDomain.CurrentDomain.ProcessExit -= OnEmergencyExit;
        AppDomain.CurrentDomain.UnhandledException -= OnEmergencyExit;
    }
}
