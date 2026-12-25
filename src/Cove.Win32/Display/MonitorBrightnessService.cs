using System.Management;
using Cove.Core.Contracts;
using Cove.Win32.Native;

namespace Cove.Win32.Display;

/// <summary>
/// Controls display brightness via WMI (internal laptop panels) with automatic fallback
/// to DDC/CI (dxva2.dll) for external desktop monitors. Degrades gracefully when unsupported.
/// </summary>
public sealed class MonitorBrightnessService : IBrightnessService
{
    private readonly IShellLogger _logger;
    private readonly object _ioLock = new();
    private readonly object _refreshGate = new();
    private Task? _inFlightRefresh;
    private volatile bool _useWmi;
    private volatile bool _useDdc;
    private bool _hasDdcRange;
    private uint _ddcMin;
    private uint _ddcMax;
    private volatile int _currentPercent = 80;
    private volatile string _statusNote = "Checking display...";

    public bool IsSupported => _useWmi || _useDdc;
    public int CurrentPercent => _currentPercent;
    public string StatusNote => _statusNote;

    public MonitorBrightnessService(IShellLogger logger)
    {
        _logger = logger;
    }

    public Task RefreshAsync()
    {
        lock (_refreshGate)
        {
            if (_inFlightRefresh is { IsCompleted: false } existing)
                return existing;

            var task = Task.Run(Refresh);
            _inFlightRefresh = task;
            return task;
        }
    }

    public void Refresh()
    {
        lock (_ioLock)
        {
            if (TryReadWmi(out int wmiVal))
            {
                _useWmi = true;
                _useDdc = false;
                _currentPercent = wmiVal;
                _statusNote = "Built-in Display";
                return;
            }

            if (TryReadDdc(out int ddcVal))
            {
                _useWmi = false;
                _useDdc = true;
                _currentPercent = ddcVal;
                _statusNote = "External Display (DDC/CI)";
                return;
            }

            _useWmi = false;
            _useDdc = false;
            _hasDdcRange = false;
            _statusNote = "Brightness control unavailable on this monitor";
        }
    }

    public bool SetBrightness(int percent0To100)
    {
        int clamped = Math.Clamp(percent0To100, 0, 100);
        lock (_ioLock)
        {
            bool ok = false;

            if (_useWmi)
                ok = TryWriteWmi(clamped);
            else if (_useDdc)
                ok = TryWriteDdc(clamped);

            if (ok)
                _currentPercent = clamped;

            return ok;
        }
    }

    private bool TryReadWmi(out int value)
    {
        value = 80;
        try
        {
            using var searcher = new ManagementObjectSearcher(new ManagementScope(@"\\.\root\WMI"), new ObjectQuery("SELECT CurrentBrightness FROM WmiMonitorBrightness"));
            using var results = searcher.Get();
            foreach (ManagementBaseObject rawObj in results)
            {
                using (rawObj)
                {
                    if (rawObj is ManagementObject obj)
                    {
                        value = Convert.ToInt32(obj["CurrentBrightness"]);
                        return true;
                    }
                }
            }
        }
        catch { }
        return false;
    }

    private bool TryWriteWmi(int value)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(new ManagementScope(@"\\.\root\WMI"), new ObjectQuery("SELECT * FROM WmiMonitorBrightnessMethods"));
            using var results = searcher.Get();
            foreach (ManagementBaseObject rawObj in results)
            {
                using (rawObj)
                {
                    if (rawObj is ManagementObject obj)
                    {
                        obj.InvokeMethod("WmiSetBrightness", new object[] { 1u, (byte)value });
                        return true;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Warn(nameof(MonitorBrightnessService), $"WMI brightness write failed: {ex.Message}");
        }
        return false;
    }

    private bool TryReadDdc(out int value)
    {
        value = 80;
        try
        {
            nint hMonitor = Win32Interop.MonitorFromWindow(0, Win32Interop.MONITOR_DEFAULTTOPRIMARY);
            if (!Win32Interop.GetNumberOfPhysicalMonitorsFromHMONITOR(hMonitor, out uint count) || count == 0)
                return false;

            var monitors = new Win32Interop.PHYSICAL_MONITOR[count];
            if (!Win32Interop.GetPhysicalMonitorsFromHMONITOR(hMonitor, count, monitors))
                return false;

            try
            {
                if (Win32Interop.GetMonitorBrightness(monitors[0].hPhysicalMonitor, out uint min, out uint cur, out uint max) && max > min)
                {
                    _ddcMin = min;
                    _ddcMax = max;
                    _hasDdcRange = true;
                    value = (int)Math.Round((cur - min) * 100.0 / (max - min));
                    return true;
                }
            }
            finally
            {
                Win32Interop.DestroyPhysicalMonitors(count, monitors);
            }
        }
        catch { }
        return false;
    }

    private bool TryWriteDdc(int percent)
    {
        try
        {
            nint hMonitor = Win32Interop.MonitorFromWindow(0, Win32Interop.MONITOR_DEFAULTTOPRIMARY);
            if (!Win32Interop.GetNumberOfPhysicalMonitorsFromHMONITOR(hMonitor, out uint count) || count == 0)
                return false;

            var monitors = new Win32Interop.PHYSICAL_MONITOR[count];
            if (!Win32Interop.GetPhysicalMonitorsFromHMONITOR(hMonitor, count, monitors))
                return false;

            try
            {
                uint min, max;
                if (_hasDdcRange && _ddcMax > _ddcMin)
                {
                    min = _ddcMin;
                    max = _ddcMax;
                }
                else if (Win32Interop.GetMonitorBrightness(monitors[0].hPhysicalMonitor, out min, out _, out max) && max > min)
                {
                    _ddcMin = min;
                    _ddcMax = max;
                    _hasDdcRange = true;
                }
                else
                {
                    return false;
                }

                uint target = min + (uint)Math.Round((max - min) * (percent / 100.0));
                bool ok = Win32Interop.SetMonitorBrightness(monitors[0].hPhysicalMonitor, target);
                if (!ok)
                    _hasDdcRange = false;
                return ok;
            }
            finally
            {
                Win32Interop.DestroyPhysicalMonitors(count, monitors);
            }
        }
        catch (Exception ex)
        {
            _hasDdcRange = false;
            _logger.Warn(nameof(MonitorBrightnessService), $"DDC/CI brightness write failed: {ex.Message}");
        }
        return false;
    }
}
