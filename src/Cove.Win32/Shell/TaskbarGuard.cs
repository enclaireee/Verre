using System.Diagnostics;
using System.Runtime.InteropServices;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.Win32.Native;

namespace Cove.Win32.Shell;

/// <summary>
/// Multi-layered native Windows taskbar visibility &amp; work-area guard.
/// Never touches explorer.exe or registry — only toggles Shell_TrayWnd visibility
/// and expands/restores the primary monitor work area so maximized apps fill all the way down.
/// Guarantees restoration on graceful exit, SessionEnding, ProcessExit, UnhandledException, AND
/// an independent detached Cove.Watchdog.exe process that survives force-kills by image name
/// (Stop-Process -Name Cove, taskkill /IM Cove.exe /F, or Task Manager "End task").
/// </summary>
public sealed class TaskbarGuard : ITaskbarGuard
{
    private const uint CREATE_NO_WINDOW = 0x08000000;
    private const uint DETACHED_PROCESS = 0x00000008;
    private const uint CREATE_NEW_PROCESS_GROUP = 0x00000200;
    private const uint CREATE_BREAKAWAY_FROM_JOB = 0x01000000;

    private readonly ISettingsStore _settingsStore;
    private readonly IShellLogger _logger;
    private readonly object _sync = new();
    private Win32Interop.RECT? _savedWorkArea;
    private int _watchdogPid;
    private bool _hidden;
    private bool _disposed;

    public bool IsNativeTaskbarHidden => _hidden;

    public TaskbarGuard(ISettingsStore settingsStore, IShellLogger logger)
    {
        _settingsStore = settingsStore;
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
            EnsureWatchdogStartedUnsafe();
            _logger.Info(nameof(TaskbarGuard), "Native Windows taskbar hidden cleanly and work area expanded to bottom edge.");
        }
    }

    private void EnsureWatchdogStartedUnsafe()
    {
        if (!_settingsStore.Current.Dock.RestoreTaskbarOnExitOrKill)
            return;

        if (_watchdogPid > 0 && IsProcessAlive(_watchdogPid))
            return;

        try
        {
            string? processPath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(processPath) || !File.Exists(processPath))
                return;

            string dir = Path.GetDirectoryName(processPath) ?? AppContext.BaseDirectory;
            string watchdogExe = Path.Combine(dir, "Cove.Watchdog.exe");

            var rect = _savedWorkArea ?? GetDefaultRestoredWorkArea();
            string fileName;
            string arguments;

            if (File.Exists(watchdogExe))
            {
                fileName = watchdogExe;
                arguments = $"{Environment.ProcessId} {rect.Left} {rect.Top} {rect.Right} {rect.Bottom}";
            }
            else
            {
                // Fallback if standalone watchdog binary isn't present beside Cove.exe
                fileName = processPath;
                arguments = $"--watchdog {Environment.ProcessId} {rect.Left} {rect.Top} {rect.Right} {rect.Bottom}";
            }

            if (TryStartDetachedProcess(fileName, arguments, out int pid))
            {
                _watchdogPid = pid;
                _logger.Info(nameof(TaskbarGuard), $"Detached crash/kill taskbar watchdog started ({Path.GetFileName(fileName)}, PID={pid}).");
            }
            else
            {
                using var fallbackProc = Process.Start(new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                _watchdogPid = fallbackProc?.Id ?? 0;
                _logger.Info(nameof(TaskbarGuard), $"Crash/kill taskbar watchdog started ({Path.GetFileName(fileName)}, PID={_watchdogPid}).");
            }
        }
        catch (Exception ex)
        {
            _logger.Warn(nameof(TaskbarGuard), $"Watchdog could not start: {ex.Message}");
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryStartDetachedProcess(string exePath, string arguments, out int pid)
    {
        pid = 0;
        string commandLine = $"\"{exePath}\" {arguments}";
        uint baseFlags = CREATE_NO_WINDOW | DETACHED_PROCESS | CREATE_NEW_PROCESS_GROUP;

        // First try with CREATE_BREAKAWAY_FROM_JOB so terminating Cove's job/process tree
        // (e.g., Task Manager "End task" or IDE stop) cannot kill Cove.Watchdog.exe.
        if (CreateDetached(exePath, commandLine, baseFlags | CREATE_BREAKAWAY_FROM_JOB, out pid))
            return true;

        // If the parent job doesn't permit breakaway, still launch detached in a new process group.
        return CreateDetached(exePath, commandLine, baseFlags, out pid);
    }

    private static bool CreateDetached(string exePath, string commandLine, uint flags, out int pid)
    {
        pid = 0;
        var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>() };
        if (!CreateProcessW(exePath, commandLine, 0, 0, false, flags, 0, null, ref si, out var pi))
            return false;

        pid = (int)pi.dwProcessId;
        if (pi.hThread != 0) CloseHandle(pi.hThread);
        if (pi.hProcess != 0) CloseHandle(pi.hProcess);
        return true;
    }

    public void RestoreNativeTaskbar()
    {
        lock (_sync)
        {
            // Flip _hidden BEFORE broadcasting SPI_SETWORKAREA so TopBarWindow's
            // WM_SETTINGCHANGE listener never mistakes our own restore for an Explorer reset.
            _hidden = false;
            SetAllTaskbarsVisible(true);
            RestorePrimaryWorkAreaBottom();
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

    public void ReapplyWorkAreaIfHidden(bool refreshClippedMaximized = false)
    {
        lock (_sync)
        {
            if (_disposed || !_hidden) return;
            EnsureAllTaskbarsHidden();
            ExpandPrimaryWorkAreaToMonitorBottom(refreshClippedMaximized);
        }
    }

    public void ResyncAfterExplorerRestart()
    {
        lock (_sync)
        {
            if (_disposed || !_hidden) return;
            SetAllTaskbarsVisible(false);
            ExpandPrimaryWorkAreaToMonitorBottom();
            EnsureWatchdogStartedUnsafe();
            _logger.Info(nameof(TaskbarGuard), "Re-hid native taskbar and work area after Explorer restart.");
        }
    }

    private static nint FindExplorerTrayWindow()
    {
        uint selfPid = (uint)Environment.ProcessId;
        nint hwnd = 0;
        while (true)
        {
            hwnd = Win32Interop.FindWindowEx(0, hwnd, "Shell_TrayWnd", null);
            if (hwnd == 0) return 0;
            Win32Interop.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid != selfPid)
                return hwnd;
        }
    }

    private static void SetAllTaskbarsVisible(bool visible)
    {
        int cmd = visible ? Win32Interop.SW_SHOW : Win32Interop.SW_HIDE;

        nint primary = FindExplorerTrayWindow();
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

    private static void EnsureAllTaskbarsHidden()
    {
        nint primary = FindExplorerTrayWindow();
        if (primary != 0 && Win32Interop.IsWindowVisible(primary))
            Win32Interop.ShowWindow(primary, Win32Interop.SW_HIDE);

        nint secondary = 0;
        while (true)
        {
            secondary = Win32Interop.FindWindowEx(0, secondary, "Shell_SecondaryTrayWnd", null);
            if (secondary == 0)
                break;
            if (Win32Interop.IsWindowVisible(secondary))
                Win32Interop.ShowWindow(secondary, Win32Interop.SW_HIDE);
        }
    }

    private static bool TryGetWorkArea(out Win32Interop.RECT rect)
    {
        rect = default;
        return Win32Interop.SystemParametersInfo(Win32Interop.SPI_GETWORKAREA, 0, ref rect, 0);
    }

    private static Win32Interop.RECT GetDefaultRestoredWorkArea()
    {
        nint monitor = Win32Interop.MonitorFromWindow(0, Win32Interop.MONITOR_DEFAULTTOPRIMARY);
        var info = new Win32Interop.MONITORINFO { cbSize = Marshal.SizeOf<Win32Interop.MONITORINFO>() };
        Win32Interop.RECT rect = Win32Interop.GetMonitorInfo(monitor, ref info)
            ? info.rcMonitor
            : new Win32Interop.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1032 };

        nint primary = FindExplorerTrayWindow();
        if (primary != 0 && Win32Interop.GetWindowRect(primary, out var trayRect) && trayRect.Height > 0 && trayRect.Top > rect.Top)
            rect.Bottom = Math.Min(rect.Bottom, trayRect.Top);

        return rect;
    }

    private void ExpandPrimaryWorkAreaToMonitorBottom(bool refreshClippedMaximized = false)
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
            int oldBottom = work.Bottom;
            work.Bottom = info.rcMonitor.Bottom;
            // Important: use fWinIni = 0 and do NOT broadcast WM_SETTINGCHANGE(SPI_SETWORKAREA).
            // Windows 11 Explorer responds to that broadcast by immediately recalculating AppBars
            // and snapping work.Bottom right back above the hidden taskbar.
            bool ok = Win32Interop.SystemParametersInfo(Win32Interop.SPI_SETWORKAREA, 0, ref work, 0);
            TryGetWorkArea(out var after);
            _logger.Info(
                nameof(TaskbarGuard),
                $"WorkArea expanded: ok={ok} after=({after.Left},{after.Top},{after.Right},{after.Bottom})");

            if (ok && after.Bottom > oldBottom)
                RefreshMaximizedWindowsToWorkArea(monitor, oldBottom, after);
        }
        else if (refreshClippedMaximized)
        {
            // During post-wake settle, a slow maximized window (e.g., Chromium/Electron) may have
            // finished shrinking to Shell_TrayWnd.Top after work.Bottom was already re-expanded.
            nint primary = FindExplorerTrayWindow();
            if (primary != 0 &&
                Win32Interop.GetWindowRect(primary, out var trayRect) &&
                trayRect.Height > 0 &&
                trayRect.Top > info.rcMonitor.Top &&
                trayRect.Top < work.Bottom)
            {
                RefreshMaximizedWindowsToWorkArea(monitor, trayRect.Top, work);
            }
        }
    }

    /// <summary>
    /// Because SPI_SETWORKAREA is called without WM_SETTINGCHANGE (to prevent Explorer from
    /// snapping the work area back above the hidden taskbar), already-maximized windows on the
    /// primary monitor stay clipped at the old taskbar top edge. Gently expand those maximized
    /// windows down to the new work area bottom.
    /// </summary>
    private static void RefreshMaximizedWindowsToWorkArea(nint primaryMonitor, int oldWorkBottom, Win32Interop.RECT newWork)
    {
        uint selfPid = (uint)Environment.ProcessId;

        Win32Interop.EnumWindows((hwnd, _) =>
        {
            if (hwnd == 0 || !Win32Interop.IsWindowVisible(hwnd) || !Win32Interop.IsZoomed(hwnd))
                return true;

            Win32Interop.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == selfPid)
                return true;

            if (Win32Interop.MonitorFromWindow(hwnd, Win32Interop.MONITOR_DEFAULTTONEAREST) != primaryMonitor)
                return true;

            int exStyle = Win32Interop.GetWindowLong(hwnd, Win32Interop.GWL_EXSTYLE);
            if ((exStyle & Win32Interop.WS_EX_TOOLWINDOW) != 0)
                return true;

            if (!Win32Interop.GetWindowRect(hwnd, out var rect))
                return true;

            // Only touch maximized windows whose bottom edge is sitting right at the old taskbar boundary
            // (accounting for the ~8px invisible maximized resize border on Windows 11).
            if (rect.Bottom >= oldWorkBottom - 4 && rect.Bottom <= oldWorkBottom + 16)
            {
                int borderSlack = Math.Max(0, rect.Bottom - oldWorkBottom);
                int targetBottom = newWork.Bottom + borderSlack;
                int targetHeight = targetBottom - rect.Top;
                if (targetHeight > rect.Height)
                {
                    Win32Interop.SetWindowPos(
                        hwnd,
                        0,
                        rect.Left,
                        rect.Top,
                        rect.Width,
                        targetHeight,
                        Win32Interop.SWP_NOZORDER | Win32Interop.SWP_NOACTIVATE | Win32Interop.SWP_FRAMECHANGED | Win32Interop.SWP_ASYNCWINDOWPOS);
                }
            }

            return true;
        }, 0);
    }

    private void RestorePrimaryWorkAreaBottom()
    {
        nint monitor = Win32Interop.MonitorFromWindow(0, Win32Interop.MONITOR_DEFAULTTOPRIMARY);
        var info = new Win32Interop.MONITORINFO { cbSize = Marshal.SizeOf<Win32Interop.MONITORINFO>() };
        bool hasMonitor = Win32Interop.GetMonitorInfo(monitor, ref info);

        Win32Interop.RECT restore;
        if (TryGetWorkArea(out var current))
        {
            restore = current;
        }
        else if (_savedWorkArea is { } saved)
        {
            restore = saved;
        }
        else if (hasMonitor)
        {
            restore = info.rcMonitor;
        }
        else
        {
            return;
        }

        if (_savedWorkArea is { } savedRect && savedRect.Bottom > restore.Top && savedRect.Bottom < restore.Bottom)
            restore.Bottom = savedRect.Bottom;

        // Always cross-check the real Shell_TrayWnd rect so even if Cove launched while the taskbar
        // was already hidden (making _savedWorkArea.Bottom == monitorBottom), the bottom reservation
        // is still accurately restored.
        nint primary = FindExplorerTrayWindow();
        if (primary != 0 && Win32Interop.GetWindowRect(primary, out var trayRect) && trayRect.Height > 0 && trayRect.Width > 0)
        {
            int monTop = hasMonitor ? info.rcMonitor.Top : 0;
            int monBottom = hasMonitor ? info.rcMonitor.Bottom : restore.Bottom;
            if (trayRect.Top > monTop && trayRect.Bottom >= monBottom - 2)
                restore.Bottom = Math.Min(restore.Bottom, trayRect.Top);
            else if (trayRect.Top <= monTop + 2 && trayRect.Bottom < monBottom)
                restore.Top = Math.Max(restore.Top, trayRect.Bottom);
        }

        if (Win32Interop.SystemParametersInfo(Win32Interop.SPI_SETWORKAREA, 0, ref restore, 0))
            Win32Interop.SendNotifyMessage(Win32Interop.HWND_BROADCAST, Win32Interop.WM_SETTINGCHANGE, (nint)Win32Interop.SPI_SETWORKAREA, 0);

        _savedWorkArea = null;
    }

    private void OnEmergencyExit(object? sender, EventArgs e)
    {
        if (_hidden && _settingsStore.Current.Dock.RestoreTaskbarOnExitOrKill)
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
            bool wasHidden = _hidden;
            _hidden = false;
            if (wasHidden && _settingsStore.Current.Dock.RestoreTaskbarOnExitOrKill)
            {
                SetAllTaskbarsVisible(true);
                RestorePrimaryWorkAreaBottom();
            }
        }
        AppDomain.CurrentDomain.ProcessExit -= OnEmergencyExit;
        AppDomain.CurrentDomain.UnhandledException -= OnEmergencyExit;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public nint lpReserved2;
        public nint hStdInput;
        public nint hStdOutput;
        public nint hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public nint hProcess;
        public nint hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(
        string? lpApplicationName,
        string? lpCommandLine,
        nint lpProcessAttributes,
        nint lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        nint lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);
}
