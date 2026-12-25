using NAudio.CoreAudioApi;
using Cove.Core.Contracts;
using Cove.Win32.Native;

namespace Cove.Win32.Audio;

/// <summary>
/// Real Windows Core Audio (WASAPI) master volume and per-application audio session mixer.
/// </summary>
public sealed class WasapiAudioService : IAudioMixerService
{
    private readonly IShellLogger _logger;
    private readonly object _deviceLock = new();
    private readonly MMDeviceEnumerator _enumerator = new();
    private MMDevice? _defaultDevice;
    private volatile bool _disposed;

    public event EventHandler? AudioStateChanged;

    public float MasterVolume
    {
        get
        {
            lock (_deviceLock)
            {
                if (_disposed) return 0.5f;
                try
                {
                    EnsureDeviceLocked();
                    return _defaultDevice?.AudioEndpointVolume.MasterVolumeLevelScalar ?? 0.5f;
                }
                catch
                {
                    return 0.5f;
                }
            }
        }
    }

    public bool IsMasterMuted
    {
        get
        {
            lock (_deviceLock)
            {
                if (_disposed) return false;
                try
                {
                    EnsureDeviceLocked();
                    return _defaultDevice?.AudioEndpointVolume.Mute ?? false;
                }
                catch
                {
                    return false;
                }
            }
        }
    }

    public WasapiAudioService(IShellLogger logger)
    {
        _logger = logger;
        lock (_deviceLock)
            EnsureDeviceLocked();
    }

    private void EnsureDeviceLocked()
    {
        if (_disposed || _defaultDevice is not null)
            return;

        try
        {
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
        if (!_disposed)
            AudioStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetMasterVolume(float volume01)
    {
        bool changed = false;
        lock (_deviceLock)
        {
            if (_disposed) return;
            try
            {
                EnsureDeviceLocked();
                if (_defaultDevice is null) return;
                float clamped = Math.Clamp(volume01, 0f, 1f);
                _defaultDevice.AudioEndpointVolume.MasterVolumeLevelScalar = clamped;
                if (clamped > 0f && _defaultDevice.AudioEndpointVolume.Mute)
                    _defaultDevice.AudioEndpointVolume.Mute = false;
                changed = true;
            }
            catch { }
        }

        if (changed)
            AudioStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void AdjustMasterVolume(float delta01)
    {
        SetMasterVolume(MasterVolume + delta01);
    }

    public void ToggleMasterMute()
    {
        bool changed = false;
        lock (_deviceLock)
        {
            if (_disposed) return;
            try
            {
                EnsureDeviceLocked();
                if (_defaultDevice is null) return;
                _defaultDevice.AudioEndpointVolume.Mute = !_defaultDevice.AudioEndpointVolume.Mute;
                changed = true;
            }
            catch { }
        }

        if (changed)
            AudioStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyList<AudioSessionInfo> GetSessions()
    {
        var list = new List<AudioSessionInfo>();
        lock (_deviceLock)
        {
            if (_disposed) return list;
            try
            {
                EnsureDeviceLocked();
                if (_defaultDevice is null) return list;

                var mgr = _defaultDevice.AudioSessionManager;
                mgr.RefreshSessions();
                var sessions = mgr.Sessions;
                var seenPids = new HashSet<int>();

                for (int i = 0; i < sessions.Count; i++)
                {
                    using var s = sessions[i];
                    if (s.IsSystemSoundsSession) continue;
                    int pid = (int)s.GetProcessID;
                    if (pid <= 0 || !seenPids.Add(pid)) continue;

                    string? exePath = ProcessMetadataCache.TryGetExecutablePath((uint)pid);
                    string name = s.DisplayName;
                    if (string.IsNullOrWhiteSpace(name) || name.StartsWith('@'))
                    {
                        var resolved = ProcessMetadataCache.Resolve((uint)pid);
                        exePath ??= resolved.ExePath;
                        name = resolved.FriendlyName;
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
        }

        list.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.DisplayName, b.DisplayName));
        return list;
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
        bool changed = false;
        lock (_deviceLock)
        {
            if (_disposed) return;
            try
            {
                EnsureDeviceLocked();
                if (_defaultDevice is null) return;
                var sessions = _defaultDevice.AudioSessionManager.Sessions;
                for (int i = 0; i < sessions.Count; i++)
                {
                    using var s = sessions[i];
                    if ((int)s.GetProcessID == processId)
                    {
                        s.SimpleAudioVolume.Mute = !s.SimpleAudioVolume.Mute;
                        changed = true;
                    }
                }
            }
            catch { }
        }

        if (changed)
            AudioStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool IsProcessMuted(int processId)
    {
        lock (_deviceLock)
        {
            if (_disposed) return false;
            try
            {
                EnsureDeviceLocked();
                if (_defaultDevice is null) return false;
                var sessions = _defaultDevice.AudioSessionManager.Sessions;
                for (int i = 0; i < sessions.Count; i++)
                {
                    using var s = sessions[i];
                    if ((int)s.GetProcessID == processId)
                        return s.SimpleAudioVolume.Mute;
                }
            }
            catch { }
            return false;
        }
    }

    private void WithSession(string sessionId, Action<AudioSessionControl> action)
    {
        bool changed = false;
        lock (_deviceLock)
        {
            if (_disposed) return;
            try
            {
                EnsureDeviceLocked();
                if (_defaultDevice is null) return;
                var sessions = _defaultDevice.AudioSessionManager.Sessions;
                for (int i = 0; i < sessions.Count; i++)
                {
                    using var s = sessions[i];
                    if (string.Equals(s.GetSessionInstanceIdentifier, sessionId, StringComparison.Ordinal))
                    {
                        action(s);
                        changed = true;
                        break;
                    }
                }
            }
            catch { }
        }

        if (changed)
            AudioStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        lock (_deviceLock)
        {
            if (_disposed) return;
            _disposed = true;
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
}
