using Microsoft.Win32;
using NAudio.CoreAudioApi;
using Verre.Core.Contracts;

namespace Verre.Win32.SystemInfo;

/// <summary>
/// Lightweight privacy indicator &amp; global microphone mute service.
/// Reads Windows 11's native CapabilityAccessManager ConsentStore (zero device hijacking)
/// to detect active microphone/webcam apps, and uses WASAPI Capture endpoint for instant mic mute.
/// </summary>
public sealed class PrivacyMonitorService : IPrivacyMonitorService
{
    private const string MicConsentPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
    private const string CamConsentPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\webcam";

    private readonly IOsdBus _osd;
    private readonly IShellLogger _logger;
    private readonly MMDeviceEnumerator _enumerator = new();
    private MMDevice? _captureDevice;
    private Timer? _pollTimer;
    private bool _disposed;

    public PrivacyStatusSnapshot Current { get; private set; } = PrivacyStatusSnapshot.Empty;
    public event EventHandler<PrivacyStatusSnapshot>? StatusChanged;

    public PrivacyMonitorService(IOsdBus osd, IShellLogger logger)
    {
        _osd = osd;
        _logger = logger;
    }

    public void Start()
    {
        if (_disposed || _pollTimer is not null) return;
        EnsureCaptureDevice();
        Refresh();
        _pollTimer = new Timer(_ => Refresh(), null, TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(1.5));
    }

    private void EnsureCaptureDevice()
    {
        try
        {
            if (_captureDevice is not null) return;
            _captureDevice = _enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
            _captureDevice.AudioEndpointVolume.OnVolumeNotification += OnCaptureVolumeNotification;
        }
        catch
        {
            try
            {
                _captureDevice = _enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
                _captureDevice.AudioEndpointVolume.OnVolumeNotification += OnCaptureVolumeNotification;
            }
            catch (Exception ex)
            {
                _logger.Warn(nameof(PrivacyMonitorService), $"No default capture device: {ex.Message}");
            }
        }
    }

    private void OnCaptureVolumeNotification(AudioVolumeNotificationData data) => Refresh();

    public void ToggleMicMute()
    {
        try
        {
            EnsureCaptureDevice();
            if (_captureDevice is null) return;
            bool nextMuted = !_captureDevice.AudioEndpointVolume.Mute;
            _captureDevice.AudioEndpointVolume.Mute = nextMuted;
            Refresh();
            _osd.Publish(new OsdNotification(
                OsdKind.Toast,
                nextMuted ? "\uEC54" : "\uE720",
                nextMuted ? "Microphone Muted" : "Microphone Live",
                DurationMs: 1200));
        }
        catch (Exception ex)
        {
            _logger.Warn(nameof(PrivacyMonitorService), $"ToggleMicMute failed: {ex.Message}");
        }
    }

    public void Refresh()
    {
        if (_disposed) return;

        string? micApp = FindActiveCapabilityApp(MicConsentPath);
        string? camApp = FindActiveCapabilityApp(CamConsentPath);

        bool micMuted = false;
        try
        {
            EnsureCaptureDevice();
            micMuted = _captureDevice?.AudioEndpointVolume.Mute ?? false;
        }
        catch { }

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
        _pollTimer?.Dispose();
        _pollTimer = null;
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
}
