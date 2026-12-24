using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Verre.Core.Contracts;
using Verre.Win32.Native;

namespace Verre.Win32.SystemInfo;

/// <summary>
/// Keep-Awake (Caffeine) toggle backed by SetThreadExecutionState with optional auto-expiry timer
/// and guaranteed restoration on Dispose/exit.
/// </summary>
public sealed class CaffeineService : ICaffeineService
{
    private readonly IOsdBus _osd;
    private readonly object _sync = new();
    private Timer? _expiryTimer;
    private DateTimeOffset? _expiresAtUtc;
    private bool _active;

    public bool IsActive => _active;
    public event EventHandler? StateChanged;

    public string StatusLabel
    {
        get
        {
            if (!_active) return "Off";
            if (_expiresAtUtc is not { } exp) return "Awake ∞";
            var rem = exp - DateTimeOffset.UtcNow;
            if (rem <= TimeSpan.Zero) return "Off";
            return rem.TotalHours >= 1 ? $"{(int)rem.TotalHours}h {rem.Minutes:D2}m" : $"{Math.Max(1, (int)Math.Ceiling(rem.TotalMinutes))}m";
        }
    }

    public CaffeineService(IOsdBus osd)
    {
        _osd = osd;
    }

    public void Toggle()
    {
        if (_active) Disable();
        else SetDuration(null);
    }

    public void SetDuration(TimeSpan? duration)
    {
        if (duration is { } d && d <= TimeSpan.Zero)
        {
            Disable();
            return;
        }

        lock (_sync)
        {
            _expiryTimer?.Dispose();
            _expiryTimer = null;
            _active = true;
            _expiresAtUtc = duration is { } span ? DateTimeOffset.UtcNow + span : null;

            Win32Interop.SetThreadExecutionState(
                Win32Interop.ES_CONTINUOUS | Win32Interop.ES_DISPLAY_REQUIRED | Win32Interop.ES_SYSTEM_REQUIRED);

            if (duration is { } timerSpan)
            {
                _expiryTimer = new Timer(_ => Disable(), null, timerSpan, Timeout.InfiniteTimeSpan);
            }
        }

        _osd.Publish(new OsdNotification(OsdKind.Caffeine, "\uEC32", $"Keep Awake · {StatusLabel}", DurationMs: 1200));
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Disable()
    {
        bool wasActive;
        lock (_sync)
        {
            wasActive = _active;
            _active = false;
            _expiresAtUtc = null;
            _expiryTimer?.Dispose();
            _expiryTimer = null;
            Win32Interop.SetThreadExecutionState(Win32Interop.ES_CONTINUOUS);
        }

        if (wasActive)
        {
            _osd.Publish(new OsdNotification(OsdKind.Caffeine, "\uEC32", "Keep Awake Off", DurationMs: 1000));
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _expiryTimer?.Dispose();
            _expiryTimer = null;
            if (_active)
                Win32Interop.SetThreadExecutionState(Win32Interop.ES_CONTINUOUS);
            _active = false;
        }
    }
}

/// <summary>
/// Zero-idle-CPU telemetry sampler queried ONLY while Control Center is open.
/// Reads Win32 GetSystemTimes (CPU %), GlobalMemoryStatusEx (RAM GB), and NIC byte counters (KB/s).
/// </summary>
public sealed class SystemTelemetryService : ISystemTelemetryService
{
    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private long _prevBytesIn;
    private long _prevBytesOut;
    private DateTime _prevSampleUtc = DateTime.MinValue;
    private bool _primed;

    public SystemTelemetrySnapshot Sample()
    {
        int cpuPct = SampleCpuPercent();
        var (usedGb, totalGb) = SampleMemoryGb();
        var (downKbps, upKbps) = SampleNetworkKbps();
        return new SystemTelemetrySnapshot(cpuPct, usedGb, totalGb, downKbps, upKbps);
    }

    public IReadOnlyList<TopProcessInfo> GetTopProcesses(int count = 6)
    {
        var results = new List<TopProcessInfo>();
        try
        {
            int ownPid = Environment.ProcessId;
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    if (p.Id == 0 || p.Id == 4 || p.Id == ownPid) continue;
                    double mb = p.WorkingSet64 / (1024.0 * 1024.0);
                    if (mb < 12) continue;
                    results.Add(new TopProcessInfo(p.Id, p.ProcessName, mb));
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }

        return results
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var top = g.OrderByDescending(x => x.MemoryMb).First();
                return new TopProcessInfo(top.ProcessId, top.Name, g.Sum(x => x.MemoryMb));
            })
            .OrderByDescending(p => p.MemoryMb)
            .Take(Math.Clamp(count, 1, 12))
            .ToList();
    }

    public bool TryKillProcess(int processId)
    {
        try
        {
            using var proc = Process.GetProcessById(processId);
            proc.Kill(entireProcessTree: false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private int SampleCpuPercent()
    {
        if (!GetSystemTimes(out ulong idle, out ulong kernel, out ulong user))
            return 0;

        if (!_primed)
        {
            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;
            return 0;
        }

        ulong dIdle = idle - _prevIdle;
        ulong dKernel = kernel - _prevKernel;
        ulong dUser = user - _prevUser;
        _prevIdle = idle;
        _prevKernel = kernel;
        _prevUser = user;

        ulong total = dKernel + dUser;
        if (total == 0) return 0;
        double busy = (double)(total - dIdle) / total * 100.0;
        return Math.Clamp((int)Math.Round(busy), 0, 100);
    }

    private static (double UsedGb, double TotalGb) SampleMemoryGb()
    {
        var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref status))
            return (0, 0);

        double total = status.ullTotalPhys / (1024.0 * 1024 * 1024);
        double avail = status.ullAvailPhys / (1024.0 * 1024 * 1024);
        return (Math.Max(0, total - avail), total);
    }

    private (double DownKbps, double UpKbps) SampleNetworkKbps()
    {
        long bytesIn = 0;
        long bytesOut = 0;
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;
                var stats = nic.GetIPStatistics();
                bytesIn += stats.BytesReceived;
                bytesOut += stats.BytesSent;
            }
        }
        catch { }

        DateTime now = DateTime.UtcNow;
        if (!_primed || _prevSampleUtc == DateTime.MinValue)
        {
            _prevBytesIn = bytesIn;
            _prevBytesOut = bytesOut;
            _prevSampleUtc = now;
            _primed = true;
            return (0, 0);
        }

        double dt = Math.Max(0.2, (now - _prevSampleUtc).TotalSeconds);
        double down = Math.Max(0, (bytesIn - _prevBytesIn) / 1024.0 / dt);
        double up = Math.Max(0, (bytesOut - _prevBytesOut) / 1024.0 / dt);

        _prevBytesIn = bytesIn;
        _prevBytesOut = bytesOut;
        _prevSampleUtc = now;
        return (down, up);
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out ulong lpIdleTime, out ulong lpKernelTime, out ulong lpUserTime);

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);
}

/// <summary>
/// Clean opt-in HKCU Run registry helper for "Start Verre on Windows Login".
/// </summary>
public sealed class StartupRegistryService : IStartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Verre";

    public bool IsLaunchOnLoginEnabled
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
                return key?.GetValue(ValueName) is string s && !string.IsNullOrWhiteSpace(s);
            }
            catch { return false; }
        }
    }

    public void SetLaunchOnLogin(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key is null) return;

            if (enabled)
            {
                string? exe = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exe))
                    key.SetValue(ValueName, $"\"{exe}\"");
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }
        }
        catch { }
    }
}
