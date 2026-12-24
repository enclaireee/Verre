using System.Diagnostics;
using NAudio.CoreAudioApi;
using Verre.Core.Contracts;

namespace Verre.Win32.Audio;

/// <summary>
/// Real Windows Core Audio (WASAPI) master volume and per-application audio session mixer.
/// </summary>
public sealed class WasapiAudioService : IAudioMixerService
{
    private readonly IShellLogger _logger;
    private readonly MMDeviceEnumerator _enumerator = new();
    private MMDevice? _defaultDevice;

    public event EventHandler? AudioStateChanged;

    public float MasterVolume
    {
        get
        {
            try
            {
                EnsureDevice();
                return _defaultDevice?.AudioEndpointVolume.MasterVolumeLevelScalar ?? 0.5f;
            }
            catch
            {
                return 0.5f;
            }
        }
    }

    public bool IsMasterMuted
    {
        get
        {
            try
            {
                EnsureDevice();
                return _defaultDevice?.AudioEndpointVolume.Mute ?? false;
            }
            catch
            {
                return false;
            }
        }
    }

    public WasapiAudioService(IShellLogger logger)
    {
        _logger = logger;
        EnsureDevice();
    }

    private void EnsureDevice()
    {
        try
        {
            if (_defaultDevice is not null)
                return;

            _defaultDevice = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            _defaultDevice.AudioEndpointVolume.OnVolumeNotification += OnVolumeNotification;
        }
        catch (Exception ex)
        {
            _logger.Warn(nameof(WasapiAudioService), $"No default audio endpoint: {ex.Message}");
        }
    }

    private void OnVolumeNotification(AudioVolumeNotificationData data)
    {
        AudioStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetMasterVolume(float volume01)
    {
        try
        {
            EnsureDevice();
            if (_defaultDevice is null) return;
            float clamped = Math.Clamp(volume01, 0f, 1f);
            _defaultDevice.AudioEndpointVolume.MasterVolumeLevelScalar = clamped;
            if (clamped > 0f && _defaultDevice.AudioEndpointVolume.Mute)
                _defaultDevice.AudioEndpointVolume.Mute = false;
            AudioStateChanged?.Invoke(this, EventArgs.Empty);
        }
        catch { }
    }

    public void AdjustMasterVolume(float delta01)
    {
        SetMasterVolume(MasterVolume + delta01);
    }

    public void ToggleMasterMute()
    {
        try
        {
            EnsureDevice();
            if (_defaultDevice is null) return;
            _defaultDevice.AudioEndpointVolume.Mute = !_defaultDevice.AudioEndpointVolume.Mute;
            AudioStateChanged?.Invoke(this, EventArgs.Empty);
        }
        catch { }
    }

    public IReadOnlyList<AudioSessionInfo> GetSessions()
    {
        var list = new List<AudioSessionInfo>();
        try
        {
            EnsureDevice();
            if (_defaultDevice is null) return list;

            var mgr = _defaultDevice.AudioSessionManager;
            mgr.RefreshSessions();
            var sessions = mgr.Sessions;
            var seenPids = new HashSet<int>();

            for (int i = 0; i < sessions.Count; i++)
            {
                var s = sessions[i];
                if (s.IsSystemSoundsSession) continue;
                int pid = (int)s.GetProcessID;
                if (pid <= 0 || !seenPids.Add(pid)) continue;

                string? exePath = null;
                string name = s.DisplayName;
                try
                {
                    using var proc = Process.GetProcessById(pid);
                    exePath = proc.MainModule?.FileName;
                    if (string.IsNullOrWhiteSpace(name) || name.StartsWith("@"))
                    {
                        var ver = exePath is not null ? FileVersionInfo.GetVersionInfo(exePath) : null;
                        name = !string.IsNullOrWhiteSpace(ver?.FileDescription) && ver.FileDescription.Length <= 28
                            ? ver.FileDescription.Trim()
                            : char.ToUpperInvariant(proc.ProcessName[0]) + proc.ProcessName[1..];
                    }
                }
                catch
                {
                    if (string.IsNullOrWhiteSpace(name))
                        name = $"App #{pid}";
                }

                list.Add(new AudioSessionInfo(
                    SessionId: s.GetSessionInstanceIdentifier ?? pid.ToString(),
                    ProcessId: pid,
                    DisplayName: name,
                    ExecutablePath: exePath,
                    Volume: s.SimpleAudioVolume.Volume,
                    IsMuted: s.SimpleAudioVolume.Mute));
            }
        }
        catch (Exception ex)
        {
            _logger.Warn(nameof(WasapiAudioService), $"Failed listing audio sessions: {ex.Message}");
        }

        return list.OrderBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public void SetSessionVolume(string sessionId, float volume01)
    {
        WithSession(sessionId, s =>
        {
            float clamped = Math.Clamp(volume01, 0f, 1f);
            s.SimpleAudioVolume.Volume = clamped;
            if (clamped > 0f && s.SimpleAudioVolume.Mute)
                s.SimpleAudioVolume.Mute = false;
        });
    }

    public void ToggleSessionMute(string sessionId)
    {
        WithSession(sessionId, s => s.SimpleAudioVolume.Mute = !s.SimpleAudioVolume.Mute);
    }

    public void ToggleProcessMute(int processId)
    {
        try
        {
            EnsureDevice();
            if (_defaultDevice is null) return;
            var sessions = _defaultDevice.AudioSessionManager.Sessions;
            for (int i = 0; i < sessions.Count; i++)
            {
                var s = sessions[i];
                if ((int)s.GetProcessID == processId)
                {
                    s.SimpleAudioVolume.Mute = !s.SimpleAudioVolume.Mute;
                }
            }
            AudioStateChanged?.Invoke(this, EventArgs.Empty);
        }
        catch { }
    }

    public bool IsProcessMuted(int processId)
    {
        try
        {
            EnsureDevice();
            if (_defaultDevice is null) return false;
            var sessions = _defaultDevice.AudioSessionManager.Sessions;
            for (int i = 0; i < sessions.Count; i++)
            {
                var s = sessions[i];
                if ((int)s.GetProcessID == processId)
                    return s.SimpleAudioVolume.Mute;
            }
        }
        catch { }
        return false;
    }

    private void WithSession(string sessionId, Action<AudioSessionControl> action)
    {
        try
        {
            EnsureDevice();
            if (_defaultDevice is null) return;
            var sessions = _defaultDevice.AudioSessionManager.Sessions;
            for (int i = 0; i < sessions.Count; i++)
            {
                var s = sessions[i];
                if (string.Equals(s.GetSessionInstanceIdentifier, sessionId, StringComparison.Ordinal))
                {
                    action(s);
                    AudioStateChanged?.Invoke(this, EventArgs.Empty);
                    break;
                }
            }
        }
        catch { }
    }

    public void Dispose()
    {
        try
        {
            if (_defaultDevice is not null)
            {
                _defaultDevice.AudioEndpointVolume.OnVolumeNotification -= OnVolumeNotification;
                _defaultDevice.Dispose();
                _defaultDevice = null;
            }
            _enumerator.Dispose();
        }
        catch { }
    }
}
