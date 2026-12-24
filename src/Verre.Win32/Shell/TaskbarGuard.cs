using Verre.Core.Contracts;
using Verre.Win32.Native;

namespace Verre.Win32.Shell;

/// <summary>
/// Triple-safe native Windows taskbar visibility guard.
/// Never touches explorer.exe or registry — only toggles Shell_TrayWnd visibility
/// and guarantees unconditional restoration on Dispose, ProcessExit, and UnhandledException.
/// </summary>
public sealed class TaskbarGuard : ITaskbarGuard
{
    private readonly IShellLogger _logger;
    private readonly object _sync = new();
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
            SetAllTaskbarsVisible(false);
            _hidden = true;
            _logger.Info(nameof(TaskbarGuard), "Native Windows taskbar hidden cleanly.");
        }
    }

    public void RestoreNativeTaskbar()
    {
        lock (_sync)
        {
            SetAllTaskbarsVisible(true);
            _hidden = false;
            _logger.Info(nameof(TaskbarGuard), "Native Windows taskbar restored.");
        }
    }

    public void ToggleNativeTaskbar()
    {
        if (_hidden)
            RestoreNativeTaskbar();
        else
            HideNativeTaskbar();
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

    private void OnEmergencyExit(object? sender, EventArgs e)
    {
        if (_hidden)
            SetAllTaskbarsVisible(true);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            if (_hidden)
                SetAllTaskbarsVisible(true);
            _hidden = false;
        }
        AppDomain.CurrentDomain.ProcessExit -= OnEmergencyExit;
        AppDomain.CurrentDomain.UnhandledException -= OnEmergencyExit;
    }
}
