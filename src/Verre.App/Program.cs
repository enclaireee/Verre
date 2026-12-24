using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Verre.Win32.Native;

namespace Verre.App;

/// <summary>
/// Dual-mode entry point:
/// - Normal mode: boots the WPF Verre Super Utility Shell.
/// - Watchdog mode (--watchdog &lt;parentPid&gt; &lt;L&gt; &lt;T&gt; &lt;R&gt; &lt;B&gt;): sleeps at 0% CPU in kernel
///   WaitForSingleObject WITHOUT loading WPF. If Verre is closed OR force-killed via Task Manager,
///   immediately unhides the native Windows taskbar (when RestoreTaskbarOnExitOrKill is enabled)
///   and uncloaks all background workspace windows so nothing is ever stranded invisible.
/// </summary>
public static class Program
{
    private const string SingleInstanceMutexName = @"Local\Verre.Shell.SingleInstance";
    private const uint SYNCHRONIZE = 0x00100000;
    private const uint INFINITE = 0xFFFFFFFF;

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length >= 1 &&
            (string.Equals(args[0], "--restore-taskbar", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(args[0], "--recover", StringComparison.OrdinalIgnoreCase)))
        {
            RestoreStrandedWorkspaceWindows();
            RestoreNativeTaskbars(savedWorkArea: null);
            return 0;
        }

        if (args.Length >= 2 && string.Equals(args[0], "--watchdog", StringComparison.OrdinalIgnoreCase))
        {
            RunWatchdog(args);
            return 0;
        }

        return RunWpfShell();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunWpfShell()
    {
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }

    private static void RunWatchdog(string[] args)
    {
        if (!uint.TryParse(args[1], out uint parentPid) || parentPid == 0)
            return;

        Win32Interop.RECT? savedWorkArea = null;
        if (args.Length >= 6 &&
            int.TryParse(args[2], out int l) &&
            int.TryParse(args[3], out int t) &&
            int.TryParse(args[4], out int r) &&
            int.TryParse(args[5], out int b) &&
            r > l && b > t)
        {
            savedWorkArea = new Win32Interop.RECT { Left = l, Top = t, Right = r, Bottom = b };
        }

        nint hProcess = OpenProcess(SYNCHRONIZE, false, parentPid);
        if (hProcess == 0)
            return;

        try
        {
            // Zero-CPU kernel sleep until Verre exits cleanly OR is force-killed
            WaitForSingleObject(hProcess, INFINITE);
        }
        finally
        {
            CloseHandle(hProcess);
        }

        // Tiny grace pause so graceful OnExit finishes first if it wasn't a hard kill
        Thread.Sleep(150);

        // If a new Verre instance already holds the single-instance mutex, do not unhide over it
        try
        {
            if (Mutex.TryOpenExisting(SingleInstanceMutexName, out var existing))
            {
                existing.Dispose();
                return;
            }
        }
        catch { }

        // 1. Always restore any stranded cloaked/hidden workspace windows
        RestoreStrandedWorkspaceWindows();

        // 2. Restore native Windows taskbar + work area if optional RestoreTaskbarOnExitOrKill is enabled
        if (ShouldRestoreTaskbar())
        {
            RestoreNativeTaskbars(savedWorkArea);
        }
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
        catch { }

        return true;
    }

    private static void RestoreNativeTaskbars(Win32Interop.RECT? savedWorkArea)
    {
        nint primary = Win32Interop.FindWindow("Shell_TrayWnd", null);
        if (primary != 0)
            Win32Interop.ShowWindow(primary, Win32Interop.SW_SHOW);

        nint secondary = 0;
        while (true)
        {
            secondary = Win32Interop.FindWindowEx(0, secondary, "Shell_SecondaryTrayWnd", null);
            if (secondary == 0) break;
            Win32Interop.ShowWindow(secondary, Win32Interop.SW_SHOW);
        }

        Win32Interop.RECT restore;
        nint monitor = Win32Interop.MonitorFromWindow(0, Win32Interop.MONITOR_DEFAULTTOPRIMARY);
        var monInfo = new Win32Interop.MONITORINFO { cbSize = Marshal.SizeOf<Win32Interop.MONITORINFO>() };
        if (Win32Interop.GetMonitorInfo(monitor, ref monInfo))
        {
            restore = monInfo.rcMonitor;
        }
        else if (savedWorkArea is { } saved)
        {
            restore = saved;
        }
        else
        {
            return;
        }

        if (savedWorkArea is { } s && s.Bottom > restore.Top && s.Bottom < restore.Bottom)
            restore.Bottom = s.Bottom;

        if (primary != 0 && Win32Interop.GetWindowRect(primary, out var trayRect) && trayRect.Height > 0 && trayRect.Width > 0)
        {
            if (trayRect.Top > restore.Top && trayRect.Bottom >= restore.Bottom - 2)
                restore.Bottom = Math.Min(restore.Bottom, trayRect.Top);
            else if (trayRect.Top <= restore.Top + 2 && trayRect.Bottom < restore.Bottom)
                restore.Top = Math.Max(restore.Top, trayRect.Bottom);
        }

        if (Win32Interop.SystemParametersInfo(Win32Interop.SPI_SETWORKAREA, 0, ref restore, 0))
            Win32Interop.SendNotifyMessage(Win32Interop.HWND_BROADCAST, Win32Interop.WM_SETTINGCHANGE, (nint)Win32Interop.SPI_SETWORKAREA, 0);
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
                    if (hwnd != 0 && Win32Interop.IsWindow(hwnd))
                        Win32Interop.SetWindowCloak(hwnd, false);
                }
            }
            if (doc.RootElement.TryGetProperty("FallbackHiddenHandles", out var hidden))
            {
                foreach (var el in hidden.EnumerateArray())
                {
                    nint hwnd = (nint)el.GetInt64();
                    if (hwnd != 0 && Win32Interop.IsWindow(hwnd))
                        Win32Interop.ShowWindow(hwnd, Win32Interop.SW_SHOW);
                }
            }
            File.Delete(guardPath);
        }
        catch { }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);
}
