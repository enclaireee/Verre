using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Cove.Core.Updates;
using Cove.Watchdog;

namespace Cove.App;

/// <summary>
/// Multi-mode zero-WPF entry point:
/// - Normal mode: boots the Windows.UI.Composition + D2D1 WARP Cove Super Utility Shell.
/// - --try: safe preview mode beside the native Windows taskbar (no taskbar hiding, no AppBar, no hotkey hijacking).
/// - --version: prints "Cove &lt;version&gt;" and exits 0 (used by the atomic self-updater smoke check).
/// - --handover &lt;newExe&gt; &lt;oldExe&gt; &lt;parentPid&gt;: waits for prior instance, launches updated Cove, monitors 15s, rolls back on crash.
/// - --restore-taskbar / --recover / --watchdog: zero-WPF WatchdogRecovery engine.
/// </summary>
public static class Program
{
    private static readonly nint DpiAwarenessContextPerMonitorAwareV2 = new(-4);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessDpiAwarenessContext(nint value);

    [STAThread]
    public static int Main(string[] args)
    {
        try { SetProcessDpiAwarenessContext(DpiAwarenessContextPerMonitorAwareV2); } catch { }
        if (args.Length >= 1 && string.Equals(args[0], "--version", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine($"Cove {GitHubReleaseParser.CurrentAppVersion}");
            return 0;
        }

        if (args.Length >= 4 && string.Equals(args[0], "--handover", StringComparison.OrdinalIgnoreCase))
        {
            return RunUpdateHandover(args[1], args[2], args[3]);
        }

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

        return RunComposeShell(args);
    }

    private static int RunUpdateHandover(string newExePath, string oldExePath, string parentPidText)
    {
        if (int.TryParse(parentPidText, out int priorPid) && priorPid > 0)
        {
            try
            {
                using var prior = Process.GetProcessById(priorPid);
                prior.WaitForExit(10_000);
            }
            catch { }
        }

        Thread.Sleep(250);

        try
        {
            using var launched = Process.Start(new ProcessStartInfo
            {
                FileName = newExePath,
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(newExePath) ?? AppContext.BaseDirectory
            });

            if (launched is null)
                throw new InvalidOperationException("Updated Cove failed to spawn.");

            bool exitedEarly = launched.WaitForExit(15_000);
            if (!exitedEarly || launched.ExitCode == 0)
                return 0;

            throw new InvalidOperationException($"Updated Cove exited early with code {launched.ExitCode}.");
        }
        catch
        {
            try
            {
                if (File.Exists(oldExePath))
                {
                    File.Copy(oldExePath, newExePath, overwrite: true);
                    using var _ = Process.Start(new ProcessStartInfo
                    {
                        FileName = newExePath,
                        UseShellExecute = false,
                        WorkingDirectory = Path.GetDirectoryName(newExePath) ?? AppContext.BaseDirectory
                    });
                }
            }
            catch { }

            return 1;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunComposeShell(string[] args)
    {
        using var app = new ComposeShellApp(args);
        return app.Run();
    }
}
