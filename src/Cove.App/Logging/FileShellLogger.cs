using System.IO;
using Cove.Core.Contracts;

namespace Cove.App.Logging;

public sealed class FileShellLogger : IShellLogger
{
    private readonly string _logPath;
    private readonly object _sync = new();

    public FileShellLogger()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Cove");
        Directory.CreateDirectory(dir);
        _logPath = Path.Combine(dir, "cove.log");
    }

    public void Info(string source, string message) => Write("INFO", source, message);
    public void Warn(string source, string message) => Write("WARN", source, message);
    public void Error(string source, string message, Exception? ex = null) =>
        Write("ERROR", source, ex is null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}");

    private void Write(string level, string source, string message)
    {
        try
        {
            lock (_sync)
            {
                File.AppendAllText(_logPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] [{source}] {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never throw.
        }
    }
}
