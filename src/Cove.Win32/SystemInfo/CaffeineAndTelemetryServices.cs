using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Cove.Core.Contracts;
using Cove.Win32.Native;

namespace Cove.Win32.SystemInfo;

/// <summary>
/// Keep-Awake (Caffeine) toggle backed by process-wide Win32 Power Availability Requests
/// (PowerCreateRequest/PowerSetRequest/PowerClearRequest) so timed auto-expiry on a background
/// timer thread always clears sleep inhibition reliably, with guaranteed cleanup on Dispose/exit.
/// </summary>
public sealed class CaffeineService : ICaffeineService
{
    private const uint POWER_REQUEST_CONTEXT_VERSION = 0;
    private const uint POWER_REQUEST_CONTEXT_SIMPLE_STRING = 0x1;
    private const int PowerRequestDisplayRequired = 0;
    private const int PowerRequestSystemRequired = 1;
    private static readonly nint InvalidHandleValue = new(-1);

    private readonly IOsdBus _osd;
    private readonly object _sync = new();
    private Timer? _expiryTimer;
    private DateTimeOffset? _expiresAtUtc;
    private nint _powerRequestHandle;
    private bool _requestsHeld;
    private bool _active;
    private bool _disposed;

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
            if (_disposed) return;

            _expiryTimer?.Dispose();
            _expiryTimer = null;
            _active = true;
            _expiresAtUtc = duration is { } span ? DateTimeOffset.UtcNow + span : null;

            AcquirePowerRequestLocked();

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
            ReleasePowerRequestLocked();
        }

        if (wasActive)
        {
            _osd.Publish(new OsdNotification(OsdKind.Caffeine, "\uEC32", "Keep Awake Off", DurationMs: 1000));
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void AcquirePowerRequestLocked()
    {
        if (_powerRequestHandle == 0 || _powerRequestHandle == InvalidHandleValue)
        {
            var ctx = new POWER_REQUEST_CONTEXT
            {
                Version = POWER_REQUEST_CONTEXT_VERSION,
                Flags = POWER_REQUEST_CONTEXT_SIMPLE_STRING,
                SimpleReasonString = "Cove Keep Awake"
            };
            nint handle = PowerCreateRequest(ref ctx);
            if (handle != 0 && handle != InvalidHandleValue)
                _powerRequestHandle = handle;
        }

        if (!_requestsHeld && _powerRequestHandle != 0 && _powerRequestHandle != InvalidHandleValue)
        {
            PowerSetRequest(_powerRequestHandle, PowerRequestSystemRequired);
            PowerSetRequest(_powerRequestHandle, PowerRequestDisplayRequired);
            _requestsHeld = true;
        }
    }

    private void ReleasePowerRequestLocked()
    {
        if (_requestsHeld && _powerRequestHandle != 0 && _powerRequestHandle != InvalidHandleValue)
        {
            PowerClearRequest(_powerRequestHandle, PowerRequestDisplayRequired);
            PowerClearRequest(_powerRequestHandle, PowerRequestSystemRequired);
            _requestsHeld = false;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;

            _expiryTimer?.Dispose();
            _expiryTimer = null;
            _active = false;
            ReleasePowerRequestLocked();

            if (_powerRequestHandle != 0 && _powerRequestHandle != InvalidHandleValue)
            {
                Win32Interop.CloseHandle(_powerRequestHandle);
                _powerRequestHandle = 0;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct POWER_REQUEST_CONTEXT
    {
        public uint Version;
        public uint Flags;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string SimpleReasonString;
        private nint _pad1;
        private nint _pad2;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint PowerCreateRequest(ref POWER_REQUEST_CONTEXT context);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PowerSetRequest(nint powerRequest, int requestType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PowerClearRequest(nint powerRequest, int requestType);
}

/// <summary>
/// Zero-idle-CPU telemetry sampler queried ONLY while Control Center is open.
/// Reads Win32 GetSystemTimes (CPU %), GlobalMemoryStatusEx (RAM GB), and NIC byte counters (KB/s).
/// </summary>
public sealed class SystemTelemetryService : ISystemTelemetryService, IDisposable
{
    private const long SampleCacheMs = 750;
    private const long NicCacheRefreshMs = 30_000;
    private static readonly uint MemoryStatusSize = (uint)Marshal.SizeOf<MEMORYSTATUSEX>();

    private readonly object _sampleLock = new();
    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private long _prevBytesIn;
    private long _prevBytesOut;
    private DateTime _prevSampleUtc = DateTime.MinValue;
    private bool _primed;

    private SystemTelemetrySnapshot? _cachedSnapshot;
    private long _cachedSnapshotTickMs;
    private NetworkInterface[]? _cachedActiveNics;
    private long _nicCacheTickMs;
    private bool _disposed;

    public SystemTelemetryService()
    {
        try
        {
            NetworkChange.NetworkAddressChanged += OnNetworkChanged;
            NetworkChange.NetworkAvailabilityChanged += OnNetworkChanged;
        }
        catch { }
    }

    private void OnNetworkChanged(object? sender, EventArgs e)
    {
        Volatile.Write(ref _cachedActiveNics, null);
    }

    public SystemTelemetrySnapshot Sample()
    {
        lock (_sampleLock)
        {
            long nowMs = Environment.TickCount64;
            if (_cachedSnapshot is not null && (nowMs - _cachedSnapshotTickMs) < SampleCacheMs)
                return _cachedSnapshot;

            int cpuPct = SampleCpuPercent();
            var (usedGb, totalGb) = SampleMemoryGb();
            var (downKbps, upKbps) = SampleNetworkKbps(nowMs);
            var snapshot = new SystemTelemetrySnapshot(cpuPct, usedGb, totalGb, downKbps, upKbps);
            _cachedSnapshot = snapshot;
            _cachedSnapshotTickMs = nowMs;
            return snapshot;
        }
    }

    public IReadOnlyList<TopProcessInfo> GetTopProcesses(int count = 6)
    {
        int clampedCount = Math.Clamp(count, 1, 12);
        var byName = new Dictionary<string, (int TopPid, double TopMb, double TotalMb)>(64, StringComparer.OrdinalIgnoreCase);

        try
        {
            int ownPid = Environment.ProcessId;
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    int pid = p.Id;
                    if (pid == 0 || pid == 4 || pid == ownPid) continue;
                    double mb = p.WorkingSet64 / (1024.0 * 1024.0);
                    if (mb < 12) continue;

                    string name = p.ProcessName;
                    if (byName.TryGetValue(name, out var existing))
                    {
                        int topPid = mb > existing.TopMb ? pid : existing.TopPid;
                        double topMb = mb > existing.TopMb ? mb : existing.TopMb;
                        byName[name] = (topPid, topMb, existing.TotalMb + mb);
                    }
                    else
                    {
                        byName[name] = (pid, mb, mb);
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }

        if (byName.Count == 0)
            return Array.Empty<TopProcessInfo>();

        var results = new List<TopProcessInfo>(byName.Count);
        foreach (var kv in byName)
            results.Add(new TopProcessInfo(kv.Value.TopPid, kv.Key, kv.Value.TotalMb));

        results.Sort((a, b) => b.MemoryMb.CompareTo(a.MemoryMb));
        if (results.Count > clampedCount)
            results.RemoveRange(clampedCount, results.Count - clampedCount);
        return results;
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
        var status = new MEMORYSTATUSEX { dwLength = MemoryStatusSize };
        if (!GlobalMemoryStatusEx(ref status))
            return (0, 0);

        double total = status.ullTotalPhys / (1024.0 * 1024 * 1024);
        double avail = status.ullAvailPhys / (1024.0 * 1024 * 1024);
        return (Math.Max(0, total - avail), total);
    }

    private NetworkInterface[] GetActiveNics(long nowMs)
    {
        var cached = Volatile.Read(ref _cachedActiveNics);
        if (cached is not null && (nowMs - _nicCacheTickMs) < NicCacheRefreshMs)
            return cached;

        var active = new List<NetworkInterface>(4);
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus == OperationalStatus.Up &&
                    nic.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                {
                    active.Add(nic);
                }
            }
        }
        catch { }

        var arr = active.ToArray();
        _nicCacheTickMs = nowMs;
        Volatile.Write(ref _cachedActiveNics, arr);
        return arr;
    }

    private (double DownKbps, double UpKbps) SampleNetworkKbps(long nowMs)
    {
        long bytesIn = 0;
        long bytesOut = 0;
        try
        {
            var nics = GetActiveNics(nowMs);
            for (int i = 0; i < nics.Length; i++)
            {
                try
                {
                    var stats = nics[i].GetIPStatistics();
                    bytesIn += stats.BytesReceived;
                    bytesOut += stats.BytesSent;
                }
                catch
                {
                    // Adapter may have disconnected before NetworkAvailabilityChanged fired.
                    Volatile.Write(ref _cachedActiveNics, null);
                }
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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
            NetworkChange.NetworkAvailabilityChanged -= OnNetworkChanged;
        }
        catch { }
        Volatile.Write(ref _cachedActiveNics, null);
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
/// Clean opt-in HKCU Run registry helper for "Start Cove on Windows Login".
/// </summary>
public sealed class StartupRegistryService : IStartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Cove";
    private const string LegacyValueName = "Verre";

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

            // Clean up any pre-rebrand legacy Verre startup entry so old binaries don't launch on reboot
            key.DeleteValue(LegacyValueName, throwOnMissingValue: false);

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
