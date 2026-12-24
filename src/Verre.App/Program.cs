using System.Runtime.CompilerServices;
using Verre.Watchdog;

namespace Verre.App;

/// <summary>
/// Dual-mode entry point:
/// - Normal mode: boots the WPF Verre Super Utility Shell.
/// - Recovery / fallback watchdog modes (--restore-taskbar, --recover, --watchdog):
///   delegates directly to the shared zero-WPF WatchdogRecovery engine without loading WPF.
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length >= 1 &&
            (string.Equals(args[0], "--restore-taskbar", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(args[0], "--recover", StringComparison.OrdinalIgnoreCase)))
        {
            WatchdogRecovery.RestoreAllNow();
            return 0;
        }

        if (args.Length >= 2 && string.Equals(args[0], "--watchdog", StringComparison.OrdinalIgnoreCase))
        {
            return WatchdogRecovery.RunWatchdog(args.AsSpan(1));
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
}
