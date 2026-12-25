namespace Cove.Watchdog;

/// <summary>
/// Standalone, zero-UI detached crash/kill watchdog executable for Cove.
/// Broken away from Cove's process group/job so force-killing Cove.exe by name
/// (Stop-Process -Name Cove, taskkill /IM Cove.exe /F, or Task Manager "End task")
/// never terminates this watchdog.
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args) => WatchdogRecovery.RunWatchdog(args);
}
