using System.Management;
using Verre.Core.Contracts;
using Verre.Win32.Native;

namespace Verre.Win32.Display;

/// <summary>
/// Controls display brightness via WMI (internal laptop panels) with automatic fallback
/// to DDC/CI (dxva2.dll) for external desktop monitors. Degrades gracefully when unsupported.
/// </summary>
public sealed class MonitorBrightnessService : IBrightnessService
{
    private readonly IShellLogger _logger;
    private bool _useWmi;
    private bool _useDdc;

    public bool IsSupported => _useWmi || _useDdc;
    public int CurrentPercent { get; private set; } = 80;
    public string StatusNote { get; private set; } = "Checking display...";

    public MonitorBrightnessService(IShellLogger logger)
    {
        _logger = logger;
        Refresh();
    }

    public void Refresh()
    {
        if (TryReadWmi(out int wmiVal))
        {
            _useWmi = true;
            _useDdc = false;
            CurrentPercent = wmiVal;
            StatusNote = "Built-in Display";
            return;
        }

        if (TryReadDdc(out int ddcVal))
        {
            _useWmi = false;
            _useDdc = true;
            CurrentPercent = ddcVal;
            StatusNote = "External Display (DDC/CI)";
            return;
        }

        _useWmi = false;
        _useDdc = false;
        StatusNote = "Brightness control unavailable on this monitor";
    }

    public bool SetBrightness(int percent0To100)
    {
        int clamped = Math.Clamp(percent0To100, 0, 100);
        bool ok = false;

        if (_useWmi)
            ok = TryWriteWmi(clamped);
        else if (_useDdc)
            ok = TryWriteDdc(clamped);

        if (ok)
            CurrentPercent = clamped;

        return ok;
    }

    private bool TryReadWmi(out int value)
    {
        value = 80;
        try
        {
            using var searcher = new ManagementObjectSearcher(new ManagementScope(@"\\.\root\WMI"), new ObjectQuery("SELECT CurrentBrightness FROM WmiMonitorBrightness"));
            foreach (ManagementObject obj in searcher.Get())
            {
                value = Convert.ToInt32(obj["CurrentBrightness"]);
                return true;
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
            foreach (ManagementObject obj in searcher.Get())
            {
                obj.InvokeMethod("WmiSetBrightness", new object[] { 1u, (byte)value });
                return true;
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
                if (Win32Interop.GetMonitorBrightness(monitors[0].hPhysicalMonitor, out uint min, out _, out uint max) && max > min)
                {
                    uint target = min + (uint)Math.Round((max - min) * (percent / 100.0));
                    return Win32Interop.SetMonitorBrightness(monitors[0].hPhysicalMonitor, target);
                }
            }
            finally
            {
                Win32Interop.DestroyPhysicalMonitors(count, monitors);
            }
        }
        catch (Exception ex)
        {
            _logger.Warn(nameof(MonitorBrightnessService), $"DDC/CI brightness write failed: {ex.Message}");
        }
        return false;
    }
}
