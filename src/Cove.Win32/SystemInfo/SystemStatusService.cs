using System.Diagnostics;
using System.Runtime.InteropServices;
using Cove.Core.Contracts;
using Cove.Win32.Native;
using Windows.Devices.Radios;
using Windows.Networking.Connectivity;

namespace Cove.Win32.SystemInfo;

/// <summary>
/// Queries and toggles Windows 11 Wi-Fi / Bluetooth radios (WinRT), reads battery status,
/// and provides clean system power actions (Lock, Sleep, Settings deep-links).
/// </summary>
public sealed class SystemStatusService : ISystemStatusService
{
    private static readonly Guid OverlayEfficiency = new("961cc777-2547-4f9d-8174-7d86181b8a7a");
    private static readonly Guid OverlayBalanced = Guid.Empty;
    private static readonly Guid OverlayPerformance = new("ded574b5-45a0-4f42-8737-46345c09c238");

    private readonly IShellLogger _logger;
    private readonly Timer _pollTimer;
    private readonly object _refreshGate = new();
    private Task? _inFlightRefresh;
    private Radio? _wifiRadio;
    private Radio? _btRadio;
    private bool _radiosProbed;
    private volatile bool _disposed;

    public SystemToggleSnapshot Current { get; private set; } = new(
        WifiAvailable: false, WifiEnabled: false,
        BluetoothAvailable: false, BluetoothEnabled: false,
        BatteryPresent: false, BatteryPercent: 100, IsCharging: false,
        NightLightEnabled: false, DoNotDisturbEnabled: false);

    public event EventHandler<SystemToggleSnapshot>? StatusChanged;

    public SystemStatusService(IShellLogger logger)
    {
        _logger = logger;
        _pollTimer = new Timer(_ => _ = RefreshAsync(), null, TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(10));
    }

    public Task RefreshAsync() => RefreshCoreAsync(forceNew: false);

    private Task RefreshCoreAsync(bool forceNew)
    {
        if (_disposed) return Task.CompletedTask;

        Task? existing;
        lock (_refreshGate)
        {
            if (_disposed) return Task.CompletedTask;
            if (!forceNew && _inFlightRefresh is { IsCompleted: false } inFlight)
                return inFlight;

            existing = _inFlightRefresh;
            var task = RunRefreshAfterAsync(forceNew ? existing : null);
            _inFlightRefresh = task;
            return task;
        }
    }

    private async Task RunRefreshAfterAsync(Task? prior)
    {
        if (prior is not null)
        {
            try { await prior.ConfigureAwait(false); } catch { }
        }
        if (_disposed) return;

        try
        {
            if (!_radiosProbed)
            {
                _radiosProbed = true;
                var access = await Radio.RequestAccessAsync();
                if (_disposed) return;
                if (access == RadioAccessStatus.Allowed)
                {
                    var radios = await Radio.GetRadiosAsync();
                    if (_disposed) return;
                    _wifiRadio = radios.FirstOrDefault(r => r.Kind == RadioKind.WiFi);
                    _btRadio = radios.FirstOrDefault(r => r.Kind == RadioKind.Bluetooth);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Warn(nameof(SystemStatusService), $"Radio query skipped: {ex.Message}");
        }

        if (_disposed) return;

        bool batteryPresent = false;
        int batteryPct = 100;
        bool charging = false;
        int batterySecRemaining = -1;
        if (Win32Interop.GetSystemPowerStatus(out var pwr))
        {
            batteryPresent = (pwr.BatteryFlag & 128) == 0 && pwr.BatteryLifePercent <= 100;
            batteryPct = Math.Clamp((int)pwr.BatteryLifePercent, 0, 100);
            charging = pwr.ACLineStatus == 1;
            batterySecRemaining = pwr.BatteryLifeTime;
        }

        string wifiSsid = ReadConnectedWifiName();
        WindowsPowerMode powerMode = ReadPowerMode();

        if (_disposed) return;

        var next = new SystemToggleSnapshot(
            WifiAvailable: _wifiRadio is not null,
            WifiEnabled: _wifiRadio?.State == RadioState.On,
            BluetoothAvailable: _btRadio is not null,
            BluetoothEnabled: _btRadio?.State == RadioState.On,
            BatteryPresent: batteryPresent,
            BatteryPercent: batteryPct,
            IsCharging: charging,
            NightLightEnabled: Current.NightLightEnabled,
            DoNotDisturbEnabled: Current.DoNotDisturbEnabled,
            BatterySecondsRemaining: batterySecRemaining,
            WifiSsid: wifiSsid,
            PowerMode: powerMode);

        if (next != Current)
        {
            Current = next;
            StatusChanged?.Invoke(this, next);
        }
    }

    public async Task ToggleWifiAsync()
    {
        if (_wifiRadio is null)
        {
            OpenWindowsNetworkSettings();
            return;
        }
        try
        {
            var nextState = _wifiRadio.State == RadioState.On ? RadioState.Off : RadioState.On;
            await _wifiRadio.SetStateAsync(nextState);
            await RefreshCoreAsync(forceNew: true);
        }
        catch
        {
            OpenWindowsNetworkSettings();
        }
    }

    public async Task ToggleBluetoothAsync()
    {
        if (_btRadio is null)
        {
            OpenWindowsBluetoothSettings();
            return;
        }
        try
        {
            var nextState = _btRadio.State == RadioState.On ? RadioState.Off : RadioState.On;
            await _btRadio.SetStateAsync(nextState);
            await RefreshCoreAsync(forceNew: true);
        }
        catch
        {
            OpenWindowsBluetoothSettings();
        }
    }

    public bool SetPowerMode(WindowsPowerMode mode)
    {
        try
        {
            Guid target = mode switch
            {
                WindowsPowerMode.Efficiency => OverlayEfficiency,
                WindowsPowerMode.Performance => OverlayPerformance,
                _ => OverlayBalanced
            };

            uint hr = PowerSetActiveOverlayScheme(target);
            if (hr == 0)
            {
                Current = Current with { PowerMode = mode };
                StatusChanged?.Invoke(this, Current);
                return true;
            }
        }
        catch { }

        return false;
    }

    private static WindowsPowerMode ReadPowerMode()
    {
        try
        {
            if (PowerGetEffectiveOverlayScheme(out Guid active) == 0)
            {
                if (active == OverlayEfficiency) return WindowsPowerMode.Efficiency;
                if (active == OverlayPerformance) return WindowsPowerMode.Performance;
            }
        }
        catch { }
        return WindowsPowerMode.Balanced;
    }

    private static string ReadConnectedWifiName()
    {
        try
        {
            var profile = NetworkInformation.GetInternetConnectionProfile();
            if (profile is null) return string.Empty;
            if (profile.IsWlanConnectionProfile)
                return profile.WlanConnectionProfileDetails?.GetConnectedSsid() ?? profile.ProfileName ?? string.Empty;
            return profile.ProfileName ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetEffectiveOverlayScheme(out Guid effectiveOverlayGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveOverlayScheme(Guid overlaySchemeGuid);

    public void OpenWindowsNetworkSettings() => LaunchUri("ms-settings:network-wifi");
    public void OpenWindowsBluetoothSettings() => LaunchUri("ms-settings:bluetooth");
    public void OpenWindowsDisplaySettings() => LaunchUri("ms-settings:nightlight");

    public void TriggerLock() => Win32Interop.LockWorkStation();

    public void TriggerSleep() => Win32Interop.SetSuspendState(hibernate: false, forceCritical: false, disableWakeEvent: false);

    public void TriggerRestart()
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo("shutdown.exe", "/r /t 0")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });
        }
        catch (Exception ex)
        {
            _logger.Error(nameof(SystemStatusService), "Failed to restart Windows", ex);
        }
    }

    public void TriggerShutdown()
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo("shutdown.exe", "/s /t 0")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });
        }
        catch (Exception ex)
        {
            _logger.Error(nameof(SystemStatusService), "Failed to shut down Windows", ex);
        }
    }

    public void TriggerRestartPrompt()
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo("shutdown", "/i") { UseShellExecute = true });
        }
        catch { }
    }

    private static void LaunchUri(string uri)
    {
        try { using var _ = Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pollTimer.Dispose();
    }
}
