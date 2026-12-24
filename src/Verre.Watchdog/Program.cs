namespace Verre.Watchdog;

/// <summary>
/// Standalone, zero-UI detached crash/kill watchdog executable for Verre.
/// Broken away from Verre's process group/job so force-killing Verre.exe by name
/// (Stop-Process -Name Verre, taskkill /IM Verre.exe /F, or Task Manager "End task")
/// never terminates this watchdog.
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args) => WatchdogRecovery.RunWatchdog(args);
}
