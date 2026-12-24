using System.Diagnostics;
using Verre.Core.Contracts;
using Verre.Win32.Native;
using Windows.Devices.Radios;

namespace Verre.Win32.SystemInfo;

/// <summary>
/// Queries and toggles Windows 11 Wi-Fi / Bluetooth radios (WinRT), reads battery status,
/// and provides clean system power actions (Lock, Sleep, Settings deep-links).
/// </summary>
public sealed class SystemStatusService : ISystemStatusService
{
    private readonly IShellLogger _logger;
    private readonly Timer _pollTimer;
    private Radio? _wifiRadio;
    private Radio? _btRadio;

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

    public async Task RefreshAsync()
    {
        try
        {
            if (_wifiRadio is null && _btRadio is null)
            {
                var access = await Radio.RequestAccessAsync();
                if (access == RadioAccessStatus.Allowed)
                {
                    var radios = await Radio.GetRadiosAsync();
                    _wifiRadio = radios.FirstOrDefault(r => r.Kind == RadioKind.WiFi);
                    _btRadio = radios.FirstOrDefault(r => r.Kind == RadioKind.Bluetooth);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Warn(nameof(SystemStatusService), $"Radio query skipped: {ex.Message}");
        }

        bool batteryPresent = false;
        int batteryPct = 100;
        bool charging = false;
        if (Win32Interop.GetSystemPowerStatus(out var pwr))
        {
            batteryPresent = (pwr.BatteryFlag & 128) == 0 && pwr.BatteryLifePercent <= 100;
            batteryPct = Math.Clamp((int)pwr.BatteryLifePercent, 0, 100);
            charging = pwr.ACLineStatus == 1;
        }

        var next = new SystemToggleSnapshot(
            WifiAvailable: _wifiRadio is not null,
            WifiEnabled: _wifiRadio?.State == RadioState.On,
            BluetoothAvailable: _btRadio is not null,
            BluetoothEnabled: _btRadio?.State == RadioState.On,
            BatteryPresent: batteryPresent,
            BatteryPercent: batteryPct,
            IsCharging: charging,
            NightLightEnabled: Current.NightLightEnabled,
            DoNotDisturbEnabled: Current.DoNotDisturbEnabled);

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
            await RefreshAsync();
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
            await RefreshAsync();
        }
        catch
        {
            OpenWindowsBluetoothSettings();
        }
    }

    public void OpenWindowsNetworkSettings() => LaunchUri("ms-settings:network-wifi");
    public void OpenWindowsBluetoothSettings() => LaunchUri("ms-settings:bluetooth");
    public void OpenWindowsDisplaySettings() => LaunchUri("ms-settings:nightlight");

    public void TriggerLock() => Win32Interop.LockWorkStation();

    public void TriggerSleep() => Win32Interop.SetSuspendState(hibernate: false, forceCritical: false, disableWakeEvent: false);

    public void TriggerRestartPrompt()
    {
        try
        {
            Process.Start(new ProcessStartInfo("shutdown", "/i") { UseShellExecute = true });
        }
        catch { }
    }

    private static void LaunchUri(string uri)
    {
        try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); } catch { }
    }

    public void Dispose()
    {
        _pollTimer.Dispose();
    }
}
