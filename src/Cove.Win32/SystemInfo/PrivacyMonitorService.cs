using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using Cove.Core.Contracts;

namespace Cove.Win32.SystemInfo;

/// <summary>
/// Event-driven privacy indicator &amp; global microphone mute service.
/// Watches Windows 11's native CapabilityAccessManager ConsentStore via RegNotifyChangeKeyValue
/// (0% idle CPU, zero 1.5s Registry storms) and probes the WASAPI Capture endpoint once,
/// refreshing only when IMMNotificationClient reports audio device changes.
/// </summary>
public sealed class PrivacyMonitorService : IPrivacyMonitorService
{
    private const string MicConsentPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
    private const string CamConsentPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\webcam";

    private const int REG_NOTIFY_CHANGE_NAME = 0x00000001;
    private const int REG_NOTIFY_CHANGE_LAST_SET = 0x00000004;
    private const int WatchFilter = REG_NOTIFY_CHANGE_NAME | REG_NOTIFY_CHANGE_LAST_SET;

    private readonly IOsdBus _osd;
    private readonly IShellLogger _logger;
    private readonly object _deviceLock = new();
    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly CaptureDeviceNotificationClient _notificationClient;
    private readonly ManualResetEvent _stopEvent = new(false);

    private MMDevice? _captureDevice;
    private bool _captureDeviceProbed;
    private bool _notificationRegistered;
    private Thread? _watchThread;
    private int _refreshQueued;
    private volatile bool _disposed;

    public PrivacyStatusSnapshot Current { get; private set; } = PrivacyStatusSnapshot.Empty;
    public event EventHandler<PrivacyStatusSnapshot>? StatusChanged;

    public PrivacyMonitorService(IOsdBus osd, IShellLogger logger)
    {
        _osd = osd;
        _logger = logger;
        _notificationClient = new CaptureDeviceNotificationClient(this);
    }

    public void Start()
    {
        if (_disposed || _watchThread is not null) return;

        lock (_deviceLock)
        {
            if (_disposed) return;
            try
            {
                _enumerator.RegisterEndpointNotificationCallback(_notificationClient);
                _notificationRegistered = true;
            }
            catch (Exception ex)
            {
                _logger.Warn(nameof(PrivacyMonitorService), $"Endpoint notification registration skipped: {ex.Message}");
            }
            EnsureCaptureDeviceLocked(forceReprobe: false);
        }

        Refresh();

        _watchThread = new Thread(WatchConsentStoreLoop)
        {
            IsBackground = true,
            Name = "Cove.PrivacyRegistryWatch"
        };
        _watchThread.Start();
    }

    private void WatchConsentStoreLoop()
    {
        using var micEvent = new AutoResetEvent(false);
        using var camEvent = new AutoResetEvent(false);

        RegistryKey? micKey = null;
        RegistryKey? camKey = null;

        try
        {
            while (!_disposed)
            {
                micKey ??= TryOpenConsentKey(MicConsentPath);
                camKey ??= TryOpenConsentKey(CamConsentPath);

                bool micArmed = micKey is not null && ArmRegistryWatch(micKey, micEvent);
                bool camArmed = camKey is not null && ArmRegistryWatch(camKey, camEvent);

                int waitResult;
                if (micArmed && camArmed)
                {
                    waitResult = WaitHandle.WaitAny([_stopEvent, micEvent, camEvent]);
                }
                else if (micArmed)
                {
                    waitResult = WaitHandle.WaitAny([_stopEvent, micEvent], TimeSpan.FromSeconds(30));
                }
                else if (camArmed)
                {
                    waitResult = WaitHandle.WaitAny([_stopEvent, camEvent], TimeSpan.FromSeconds(30));
                }
                else
                {
                    // Neither ConsentStore key exists yet; wait cleanly with zero busy-looping
                    if (_stopEvent.WaitOne(TimeSpan.FromSeconds(30)))
                        break;
                    continue;
                }

                if (waitResult == 0 || _disposed)
                    break;

                // Coalesce rapid bursts of ConsentStore writes (e.g., mic + cam activating together)
                if (_stopEvent.WaitOne(80))
                    break;

                if (waitResult == WaitHandle.WaitTimeout)
                {
                    // Retry opening whichever key was missing earlier
                    continue;
                }

                Refresh();
            }
        }
        catch (Exception ex)
        {
            if (!_disposed)
                _logger.Warn(nameof(PrivacyMonitorService), $"Privacy watch loop ended: {ex.Message}");
        }
        finally
        {
            micKey?.Dispose();
            camKey?.Dispose();
        }
    }

    private static RegistryKey? TryOpenConsentKey(string path)
    {
        try { return Registry.CurrentUser.OpenSubKey(path, writable: false); }
        catch { return null; }
    }

    private static bool ArmRegistryWatch(RegistryKey key, AutoResetEvent signal)
    {
        try
        {
            int status = RegNotifyChangeKeyValue(key.Handle, bWatchSubtree: true, WatchFilter, signal.SafeWaitHandle, fAsynchronous: true);
            return status == 0;
        }
        catch
        {
            return false;
        }
    }

    private void EnsureCaptureDeviceLocked(bool forceReprobe)
    {
        if (_disposed) return;
        if (!forceReprobe && (_captureDevice is not null || _captureDeviceProbed))
            return;

        if (_captureDevice is not null)
        {
            try
            {
                _captureDevice.AudioEndpointVolume.OnVolumeNotification -= OnCaptureVolumeNotification;
                _captureDevice.Dispose();
            }
            catch { }
            _captureDevice = null;
        }

        _captureDeviceProbed = true;

        try
        {
            _captureDevice = _enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
            _captureDevice.AudioEndpointVolume.OnVolumeNotification += OnCaptureVolumeNotification;
            return;
        }
        catch { }

        try
        {
            _captureDevice = _enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
            _captureDevice.AudioEndpointVolume.OnVolumeNotification += OnCaptureVolumeNotification;
        }
        catch (Exception ex)
        {
            // Logged once per hardware topology change instead of every 1.5s on mic-less desktops
            _logger.Info(nameof(PrivacyMonitorService), $"No default capture device available: {ex.Message}");
        }
    }

    private void OnCaptureVolumeNotification(AudioVolumeNotificationData data) => QueueRefresh();

    private void OnAudioDevicesChanged()
    {
        if (_disposed) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            if (_disposed) return;
            lock (_deviceLock)
            {
                EnsureCaptureDeviceLocked(forceReprobe: true);
            }
            Refresh();
        });
    }

    private void QueueRefresh()
    {
        if (_disposed || Interlocked.Exchange(ref _refreshQueued, 1) != 0)
            return;

        ThreadPool.QueueUserWorkItem(_ =>
        {
            Interlocked.Exchange(ref _refreshQueued, 0);
            Refresh();
        });
    }

    public void ToggleMicMute()
    {
        if (_disposed) return;

        bool? toggledToMuted = null;
        try
        {
            lock (_deviceLock)
            {
                if (_disposed) return;
                if (_captureDevice is null)
                    EnsureCaptureDeviceLocked(forceReprobe: true);
                if (_captureDevice is null) return;

                bool nextMuted = !_captureDevice.AudioEndpointVolume.Mute;
                _captureDevice.AudioEndpointVolume.Mute = nextMuted;
                toggledToMuted = nextMuted;
            }
        }
        catch (Exception ex)
        {
            _logger.Warn(nameof(PrivacyMonitorService), $"ToggleMicMute failed: {ex.Message}");
        }

        if (toggledToMuted is bool muted)
        {
            Refresh();
            _osd.Publish(new OsdNotification(
                OsdKind.Toast,
                muted ? "\uEC54" : "\uE720",
                muted ? "Microphone Muted" : "Microphone Live",
                DurationMs: 1200));
        }
    }

    public void Refresh()
    {
        if (_disposed) return;

        string? micApp = FindActiveCapabilityApp(MicConsentPath);
        string? camApp = FindActiveCapabilityApp(CamConsentPath);

        bool micMuted = false;
        lock (_deviceLock)
        {
            if (_disposed) return;
            try
            {
                if (_captureDevice is not null)
                    micMuted = _captureDevice.AudioEndpointVolume.Mute;
            }
            catch
            {
                // Device went stale; re-probe once on next audio endpoint event or user action
                try
                {
                    _captureDevice?.Dispose();
                }
                catch { }
                _captureDevice = null;
            }
        }

        var next = new PrivacyStatusSnapshot(
            IsMicInUse: !string.IsNullOrWhiteSpace(micApp),
            MicAppName: micApp,
            IsCameraInUse: !string.IsNullOrWhiteSpace(camApp),
            CameraAppName: camApp,
            IsMicMuted: micMuted);

        if (next != Current)
        {
            Current = next;
            StatusChanged?.Invoke(this, next);
        }
    }

    private static string? FindActiveCapabilityApp(string regPath)
    {
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(regPath, writable: false);
            if (root is null) return null;

            foreach (string subName in root.GetSubKeyNames())
            {
                if (string.Equals(subName, "NonPackaged", StringComparison.OrdinalIgnoreCase))
                {
                    using var np = root.OpenSubKey(subName, writable: false);
                    if (np is null) continue;
                    foreach (string appKeyName in np.GetSubKeyNames())
                    {
                        using var appKey = np.OpenSubKey(appKeyName, writable: false);
                        if (IsActiveConsentKey(appKey))
                            return FormatNonPackagedName(appKeyName);
                    }
                }
                else
                {
                    using var appKey = root.OpenSubKey(subName, writable: false);
                    if (IsActiveConsentKey(appKey))
                        return FormatPackagedName(subName);
                }
            }
        }
        catch { }

        return null;
    }

    private static bool IsActiveConsentKey(RegistryKey? key)
    {
        if (key is null) return false;
        object? startObj = key.GetValue("LastUsedTimeStart");
        object? stopObj = key.GetValue("LastUsedTimeStop");
        if (startObj is long start && stopObj is long stop)
            return start > 0 && stop == 0;
        return false;
    }

    private static string FormatNonPackagedName(string encodedPath)
    {
        // ConsentStore encodes path separators as '#'
        string normalized = encodedPath.Replace('#', '\\');
        string file = Path.GetFileNameWithoutExtension(normalized);
        if (string.IsNullOrWhiteSpace(file)) return "App";
        return char.ToUpperInvariant(file[0]) + file[1..];
    }

    private static string FormatPackagedName(string familyName)
    {
        int idx = familyName.IndexOf('_');
        string raw = idx > 0 ? familyName[..idx] : familyName;
        string[] parts = raw.Split('.', StringSplitOptions.RemoveEmptyEntries);
        string leaf = parts.Length > 0 ? parts[^1] : raw;
        return string.IsNullOrWhiteSpace(leaf) ? "App" : leaf;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _stopEvent.Set(); } catch { }
        try { _watchThread?.Join(500); } catch { }
        _watchThread = null;

        lock (_deviceLock)
        {
            try
            {
                if (_notificationRegistered)
                {
                    _enumerator.UnregisterEndpointNotificationCallback(_notificationClient);
                    _notificationRegistered = false;
                }
            }
            catch { }

            try
            {
                if (_captureDevice is not null)
                {
                    _captureDevice.AudioEndpointVolume.OnVolumeNotification -= OnCaptureVolumeNotification;
                    _captureDevice.Dispose();
                    _captureDevice = null;
                }
                _enumerator.Dispose();
            }
            catch { }
        }

        _stopEvent.Dispose();
    }

    [DllImport("advapi32.dll", SetLastError = false)]
    private static extern int RegNotifyChangeKeyValue(
        SafeRegistryHandle hKey,
        [MarshalAs(UnmanagedType.Bool)] bool bWatchSubtree,
        int dwNotifyFilter,
        SafeWaitHandle hEvent,
        [MarshalAs(UnmanagedType.Bool)] bool fAsynchronous);

    private sealed class CaptureDeviceNotificationClient(PrivacyMonitorService owner) : IMMNotificationClient
    {
        public void OnDeviceStateChanged(string deviceId, DeviceState newState) => owner.OnAudioDevicesChanged();
        public void OnDeviceAdded(string pwstrDeviceId) => owner.OnAudioDevicesChanged();
        public void OnDeviceRemoved(string deviceId) => owner.OnAudioDevicesChanged();
        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            if (flow == DataFlow.Capture)
                owner.OnAudioDevicesChanged();
        }
        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
    }
}
