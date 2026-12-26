using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using Cove.Core.Contracts;
using Cove.Core.Ipc;

namespace Cove.Win32.Shell;

/// <summary>
/// Launches or sends Named-Pipe commands to the on-demand WPF helper process (Cove.UI.exe).
/// When Cove.UI.exe is closed, 0 MB of WPF/D3D9 memory remains resident in the system.
/// </summary>
public sealed class UiHelperClient : IUiHelperService
{
    private readonly IShellLogger _logger;

    public UiHelperClient(IShellLogger logger)
    {
        _logger = logger;
    }

    public void OpenSettings(string? section = null)
    {
        string cmd = string.IsNullOrWhiteSpace(section)
            ? CoveIpcProtocol.CmdOpenSettings
            : $"{CoveIpcProtocol.CmdOpenSettings}|{section}";
        SendOrLaunch(cmd, string.IsNullOrWhiteSpace(section) ? "--settings" : $"--settings \"{section}\"");
    }

    public void CloseSettings() => TrySendToRunningHelper(CoveIpcProtocol.CmdCloseSettings);

    public void OpenScratchpad() => SendOrLaunch(CoveIpcProtocol.CmdOpenScratchpad, "--scratchpad");

    public void OpenScreenshotMarkup(string imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath)) return;
        SendOrLaunch(
            CoveIpcProtocol.CmdOpenMarkupPrefix + imagePath,
            $"--markup \"{imagePath}\"");
    }

    public void StartOcrCapture() => SendOrLaunch(CoveIpcProtocol.CmdStartOcr, "--ocr");
    public void StartColorPicker() => SendOrLaunch(CoveIpcProtocol.CmdStartColorPicker, "--color-picker");
    public void StartRegionCapture() => SendOrLaunch(CoveIpcProtocol.CmdStartRegionCapture, "--region-capture");
    public void CloseAll() => TrySendToRunningHelper(CoveIpcProtocol.CmdCloseAll);

    private void SendOrLaunch(string pipePayload, string cliArguments)
    {
        if (TrySendToRunningHelper(pipePayload))
            return;

        string? helperPath = ResolveHelperExePath();
        if (string.IsNullOrEmpty(helperPath))
        {
            _logger.Warn(nameof(UiHelperClient), "Cove.UI.exe was not found beside Cove.exe.");
            return;
        }

        try
        {
            using var _ = Process.Start(new ProcessStartInfo
            {
                FileName = helperPath,
                Arguments = cliArguments,
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(helperPath) ?? AppContext.BaseDirectory
            });
        }
        catch (Exception ex)
        {
            _logger.Error(nameof(UiHelperClient), $"Failed to spawn Cove.UI.exe ({cliArguments})", ex);
        }
    }

    private static bool TrySendToRunningHelper(string message)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", CoveIpcProtocol.UiHelperPipeName, PipeDirection.Out);
            client.Connect(timeout: 120);
            byte[] bytes = Encoding.UTF8.GetBytes(message);
            client.Write(bytes, 0, bytes.Length);
            client.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TrySendToShell(string message, int timeoutMs = 250)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", CoveIpcProtocol.ShellPipeName, PipeDirection.Out);
            client.Connect(timeout: timeoutMs);
            byte[] bytes = Encoding.UTF8.GetBytes(message);
            client.Write(bytes, 0, bytes.Length);
            client.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string? ResolveHelperExePath()
    {
        string baseDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        string candidate = Path.Combine(baseDir, "Cove.UI.exe");
        if (File.Exists(candidate))
            return candidate;

        string fallback = Path.Combine(AppContext.BaseDirectory, "Cove.UI.exe");
        return File.Exists(fallback) ? fallback : null;
    }
}
