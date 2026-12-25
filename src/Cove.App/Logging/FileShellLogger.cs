using System.IO;
using System.Text;
using System.Threading.Channels;
using Cove.Core.Contracts;

namespace Cove.App.Logging;

public sealed class FileShellLogger : IShellLogger, IDisposable
{
    private const long MaxLogBytes = 2L * 1024 * 1024;
    private const int ChannelCapacity = 512;

    private readonly string _logPath;
    private readonly string _rotatedLogPath;
    private readonly Channel<string> _channel;
    private readonly Task _drainTask;
    private volatile bool _disposed;

    public FileShellLogger()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Cove");
        Directory.CreateDirectory(dir);
        _logPath = Path.Combine(dir, "cove.log");
        _rotatedLogPath = Path.Combine(dir, "cove.log.1");

        _channel = Channel.CreateBounded<string>(new BoundedChannelOptions(ChannelCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });

        _drainTask = Task.Run(DrainLoopAsync);
    }

    public void Info(string source, string message) => Enqueue("INFO", source, message);
    public void Warn(string source, string message) => Enqueue("WARN", source, message);
    public void Error(string source, string message, Exception? ex = null) =>
        Enqueue("ERROR", source, ex is null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}");

    private void Enqueue(string level, string source, string message)
    {
        if (_disposed) return;
        try
        {
            string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] [{source}] {message}";
            _channel.Writer.TryWrite(line);
        }
        catch
        {
            // Logging must never throw.
        }
    }

    private async Task DrainLoopAsync()
    {
        StreamWriter? writer = null;
        long bytesWritten = 0;

        try
        {
            while (await _channel.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                bool wroteAny = false;
                while (_channel.Reader.TryRead(out string? line))
                {
                    try
                    {
                        if (writer is null)
                            (writer, bytesWritten) = OpenWriter();

                        if (bytesWritten >= MaxLogBytes)
                        {
                            writer.Dispose();
                            writer = null;
                            RotateLogFile();
                            (writer, bytesWritten) = OpenWriter();
                        }

                        writer.WriteLine(line);
                        bytesWritten += Encoding.UTF8.GetByteCount(line) + Environment.NewLine.Length;
                        wroteAny = true;
                    }
                    catch
                    {
                        writer?.Dispose();
                        writer = null;
                    }
                }

                if (wroteAny && writer is not null)
                {
                    try { writer.Flush(); }
                    catch
                    {
                        writer.Dispose();
                        writer = null;
                    }
                }
            }
        }
        catch
        {
            // Logging drain must never crash the process.
        }
        finally
        {
            try
            {
                writer?.Flush();
                writer?.Dispose();
            }
            catch { }
        }
    }

    private (StreamWriter Writer, long Length) OpenWriter()
    {
        var fs = new FileStream(_logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, bufferSize: 4096);
        long len = fs.Length;
        var sw = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), bufferSize: 4096, leaveOpen: false);
        return (sw, len);
    }

    private void RotateLogFile()
    {
        try
        {
            if (File.Exists(_logPath))
                File.Move(_logPath, _rotatedLogPath, overwrite: true);
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _channel.Writer.TryComplete();
        try { _drainTask.Wait(1500); } catch { }
    }
}
