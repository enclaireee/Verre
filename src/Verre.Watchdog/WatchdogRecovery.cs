using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Verre.Watchdog;

/// <summary>
/// Shared zero-UI, zero-WPF crash/kill recovery engine compiled into both Verre.Watchdog.exe
/// and Verre.exe (--watchdog / --restore-taskbar / --recover fallback modes).
/// Sleeps at 0% CPU in kernel WaitForSingleObject until Verre exits or is force-killed, then guarantees:
///   1. All cloaked/hidden workspace windows persisted in workspace-guard.json are restored.
///   2. Native Windows taskbars (Shell_TrayWnd + Shell_SecondaryTrayWnd) and primary monitor work area
///      are cleanly restored (unless a new Verre instance already owns the single-instance mutex or user opted out).
/// </summary>
internal static class WatchdogRecovery
{
    private const string SingleInstanceMutexName = @"Local\Verre.Shell.SingleInstance";
    private const uint SYNCHRONIZE = 0x00100000;
    private const uint INFINITE = 0xFFFFFFFF;
    private const int SW_SHOW = 5;
    private const uint SPI_SETWORKAREA = 0x002F;
    private const uint SPI_GETWORKAREA = 0x0030;
    private const uint WM_SETTINGCHANGE = 0x001A;
    private const uint MONITOR_DEFAULTTOPRIMARY = 1;
    private const int WCA_CLOAK = 17;
    private static readonly nint HWND_BROADCAST = new(0xFFFF);

    /// <summary>
    /// Waits for <paramref name="args"/>[0] (parentPid) to exit, then restores stranded workspace windows
    /// and the native taskbar if no new Verre instance is active and RestoreTaskbarOnExitOrKill is enabled.
    /// Optional args[1..4]: saved work area Left, Top, Right, Bottom.
    /// </summary>
    public static int RunWatchdog(ReadOnlySpan<string> args)
    {
        if (args.Length < 1 || !uint.TryParse(args[0], out uint parentPid) || parentPid == 0)
            return 0;

        RECT? savedWorkArea = null;
        if (args.Length >= 5 &&
            int.TryParse(args[1], out int l) &&
            int.TryParse(args[2], out int t) &&
            int.TryParse(args[3], out int r) &&
            int.TryParse(args[4], out int b) &&
            r > l && b > t)
        {
            savedWorkArea = new RECT { Left = l, Top = t, Right = r, Bottom = b };
        }

        nint hProcess = OpenProcess(SYNCHRONIZE, false, parentPid);
        if (hProcess != 0)
        {
            try
            {
                // Zero-CPU kernel sleep until Verre exits cleanly OR is force-killed
                WaitForSingleObject(hProcess, INFINITE);
            }
            finally
            {
                CloseHandle(hProcess);
            }
        }

        // Brief grace period so graceful App.OnExit finishes first if it wasn't a hard kill
        Thread.Sleep(150);

        // If a new Verre instance already holds the single-instance mutex,
        // do not fight it by unhiding the taskbar over the newly launched shell.
        if (IsAnotherVerreInstanceRunning())
            return 0;

        // 1. Always restore any stranded cloaked/hidden workspace windows
        RestoreStrandedWorkspaceWindows();

        // 2. Restore native Windows taskbar + work area if RestoreTaskbarOnExitOrKill is enabled
        if (ShouldRestoreTaskbar())
            RestoreNativeTaskbars(savedWorkArea);

        return 0;
    }

    /// <summary>
    /// Unconditionally restores stranded workspace windows and native Windows taskbars.
    /// Used by CLI recovery flags (--restore-taskbar / --recover).
    /// </summary>
    public static void RestoreAllNow()
    {
        RestoreStrandedWorkspaceWindows();
        RestoreNativeTaskbars(savedWorkArea: null);
    }

    private static bool IsAnotherVerreInstanceRunning()
    {
        try
        {
            if (Mutex.TryOpenExisting(SingleInstanceMutexName, out var existing))
            {
                existing.Dispose();
                return true;
            }
        }
        catch
        {
            // Ignore; proceed with restoration.
        }
        return false;
    }

    private static bool ShouldRestoreTaskbar()
    {
        try
        {
            string settingsPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Verre",
                "settings.json");

            if (!File.Exists(settingsPath))
                return true;

            using var doc = JsonDocument.Parse(File.ReadAllText(settingsPath));
            if (doc.RootElement.TryGetProperty("dock", out var dockEl) &&
                dockEl.TryGetProperty("restoreTaskbarOnExitOrKill", out var flagEl) &&
                flagEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                return flagEl.GetBoolean();
            }
        }
        catch
        {
            // Default to safe restoration.
        }

        return true;
    }

    private static void RestoreNativeTaskbars(RECT? savedWorkArea)
    {
        nint primary = FindWindow("Shell_TrayWnd", null);
        if (primary != 0)
            ShowWindow(primary, SW_SHOW);

        nint secondary = 0;
        while (true)
        {
            secondary = FindWindowEx(0, secondary, "Shell_SecondaryTrayWnd", null);
            if (secondary == 0) break;
            ShowWindow(secondary, SW_SHOW);
        }

        RECT restore = default;
        nint monitor = MonitorFromWindow(0, MONITOR_DEFAULTTOPRIMARY);
        var monInfo = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (GetMonitorInfo(monitor, ref monInfo))
        {
            restore = monInfo.rcMonitor;
        }
        else if (savedWorkArea is { } saved)
        {
            restore = saved;
        }
        else if (!SystemParametersInfo(SPI_GETWORKAREA, 0, ref restore, 0))
        {
            return;
        }

        // Respect saved work area bounds if narrower than monitor, but always ensure
        // Top resets to monitor Top (since Verre's TopBar is gone) and Bottom respects Shell_TrayWnd.
        if (savedWorkArea is { } s && s.Bottom > restore.Top && s.Bottom < restore.Bottom)
            restore.Bottom = s.Bottom;

        if (primary != 0 && GetWindowRect(primary, out var trayRect) && trayRect.Height > 0 && trayRect.Width > 0)
        {
            // Standard bottom-docked taskbar
            if (trayRect.Top > restore.Top && trayRect.Bottom >= restore.Bottom - 2)
                restore.Bottom = Math.Min(restore.Bottom, trayRect.Top);
            // Top-docked taskbar
            else if (trayRect.Top <= restore.Top + 2 && trayRect.Bottom < restore.Bottom)
                restore.Top = Math.Max(restore.Top, trayRect.Bottom);
        }

        if (SystemParametersInfo(SPI_SETWORKAREA, 0, ref restore, 0))
            SendNotifyMessage(HWND_BROADCAST, WM_SETTINGCHANGE, (nint)SPI_SETWORKAREA, 0);
    }

    private static void RestoreStrandedWorkspaceWindows()
    {
        try
        {
            string guardPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Verre",
                "workspace-guard.json");

            if (!File.Exists(guardPath))
                return;

            using var doc = JsonDocument.Parse(File.ReadAllText(guardPath));
            if (doc.RootElement.TryGetProperty("CloakedHandles", out var cloaked))
            {
                foreach (var el in cloaked.EnumerateArray())
                {
                    nint hwnd = (nint)el.GetInt64();
                    if (hwnd != 0 && IsWindow(hwnd))
                        SetWindowCloak(hwnd, false);
                }
            }
            if (doc.RootElement.TryGetProperty("FallbackHiddenHandles", out var hidden))
            {
                foreach (var el in hidden.EnumerateArray())
                {
                    nint hwnd = (nint)el.GetInt64();
                    if (hwnd != 0 && IsWindow(hwnd))
                        ShowWindow(hwnd, SW_SHOW);
                }
            }
            File.Delete(guardPath);
        }
        catch
        {
            // Best-effort recovery.
        }
    }

    private static void SetWindowCloak(nint hwnd, bool cloak)
    {
        int value = cloak ? 1 : 0;
        nint ptr = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            Marshal.WriteInt32(ptr, value);
            var data = new WINDOWCOMPOSITIONATTRIBDATA
            {
                Attribute = WCA_CLOAK,
                Data = ptr,
                SizeOfData = sizeof(int)
            };
            SetWindowCompositionAttribute(hwnd, ref data);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWCOMPOSITIONATTRIBDATA
    {
        public int Attribute;
        public nint Data;
        public int SizeOfData;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowEx(nint hWndParent, nint hWndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(nint hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, ref RECT pvParam, uint fWinIni);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SendNotifyMessage(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(nint hwnd, ref WINDOWCOMPOSITIONATTRIBDATA data);
}
