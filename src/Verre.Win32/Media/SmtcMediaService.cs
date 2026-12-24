using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using Verre.Core.Contracts;
using Verre.Win32.Native;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace Verre.Win32.Media;

/// <summary>
/// Universal Windows 11 media integration via GlobalSystemMediaTransportControls (SMTC).
/// Automatically works with Spotify, YouTube/Chrome/Edge, Apple Music, VLC, and native players.
/// </summary>
public sealed class SmtcMediaService : IMediaService
{
    private readonly IShellLogger _logger;
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _activeSession;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private MediaSnapshot _current = MediaSnapshot.Empty;
    private string _lastTrackKey = string.Empty;
    private byte[]? _cachedThumbnail;

    public MediaSnapshot Current => _current;
    public event EventHandler<MediaSnapshot>? MediaChanged;

    public SmtcMediaService(IShellLogger logger)
    {
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken ct)
    {
        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            _manager.CurrentSessionChanged += OnCurrentSessionChanged;
            _manager.SessionsChanged += OnSessionsChanged;
            AttachSession(_manager.GetCurrentSession());
            await RefreshSnapshotAsync(forceThumb: true);
        }
        catch (Exception ex)
        {
            _logger.Warn(nameof(SmtcMediaService), $"SMTC unavailable: {ex.Message}");
        }
    }

    private void OnCurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender, CurrentSessionChangedEventArgs args)
    {
        AttachSession(sender.GetCurrentSession());
        _ = RefreshSnapshotAsync(forceThumb: true);
    }

    private void OnSessionsChanged(GlobalSystemMediaTransportControlsSessionManager sender, SessionsChangedEventArgs args)
    {
        if (_activeSession is null)
        {
            AttachSession(sender.GetCurrentSession());
            _ = RefreshSnapshotAsync(forceThumb: true);
        }
    }

    private void AttachSession(GlobalSystemMediaTransportControlsSession? session)
    {
        if (_activeSession is not null)
        {
            _activeSession.MediaPropertiesChanged -= OnSessionChanged;
            _activeSession.PlaybackInfoChanged -= OnSessionChanged;
            _activeSession.TimelinePropertiesChanged -= OnSessionChanged;
        }

        _activeSession = session;

        if (_activeSession is not null)
        {
            _activeSession.MediaPropertiesChanged += OnSessionChanged;
            _activeSession.PlaybackInfoChanged += OnSessionChanged;
            _activeSession.TimelinePropertiesChanged += OnSessionChanged;
        }
    }

    private void OnSessionChanged(GlobalSystemMediaTransportControlsSession sender, object args)
    {
        _ = RefreshSnapshotAsync(forceThumb: false);
    }

    private async Task RefreshSnapshotAsync(bool forceThumb)
    {
        if (!await _refreshLock.WaitAsync(0))
            return;

        try
        {
            var session = _activeSession;
            if (session is null)
            {
                Publish(MediaSnapshot.Empty);
                return;
            }

            var props = await session.TryGetMediaPropertiesAsync();
            var playback = session.GetPlaybackInfo();
            var timeline = session.GetTimelineProperties();

            string title = props?.Title?.Trim() ?? string.Empty;
            string artist = props?.Artist?.Trim() ?? string.Empty;
            string album = props?.AlbumTitle?.Trim() ?? string.Empty;
            string trackKey = $"{artist}||{title}||{album}";

            byte[]? thumbBytes = _cachedThumbnail;
            if (forceThumb || !string.Equals(trackKey, _lastTrackKey, StringComparison.Ordinal))
            {
                _lastTrackKey = trackKey;
                thumbBytes = await TryReadThumbnailAsync(props?.Thumbnail);
                _cachedThumbnail = thumbBytes;
            }

            bool isPlaying = playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            TimeSpan position = timeline?.Position ?? TimeSpan.Zero;
            TimeSpan duration = timeline?.EndTime ?? TimeSpan.Zero;
            if (duration < position) duration = position;

            var snapshot = new MediaSnapshot(
                HasSession: !string.IsNullOrWhiteSpace(title),
                IsPlaying: isPlaying,
                Title: title,
                Artist: artist,
                Album: album,
                SourceAppId: session.SourceAppUserModelId ?? string.Empty,
                Position: position,
                Duration: duration,
                ThumbnailBytes: thumbBytes,
                SampledAtUtc: DateTimeOffset.UtcNow);

            Publish(snapshot);
        }
        catch (Exception ex)
        {
            _logger.Warn(nameof(SmtcMediaService), $"Refresh media failed: {ex.Message}");
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private static async Task<byte[]?> TryReadThumbnailAsync(IRandomAccessStreamReference? thumbRef)
    {
        if (thumbRef is null) return null;
        try
        {
            using var stream = await thumbRef.OpenReadAsync();
            if (stream.Size == 0 || stream.Size > 8_000_000) return null;
            byte[] buffer = new byte[stream.Size];
            await stream.ReadAsync(buffer.AsBuffer(), (uint)stream.Size, InputStreamOptions.None);
            return buffer;
        }
        catch
        {
            return null;
        }
    }

    private void Publish(MediaSnapshot snapshot)
    {
        _current = snapshot;
        MediaChanged?.Invoke(this, snapshot);
    }

    public async Task TogglePlayPauseAsync()
    {
        if (_activeSession is null) return;
        try { await _activeSession.TryTogglePlayPauseAsync(); } catch { }
    }

    public async Task NextAsync()
    {
        if (_activeSession is null) return;
        try { await _activeSession.TrySkipNextAsync(); } catch { }
    }

    public async Task PreviousAsync()
    {
        if (_activeSession is null) return;
        try { await _activeSession.TrySkipPreviousAsync(); } catch { }
    }

    public async Task SeekAsync(TimeSpan position)
    {
        if (_activeSession is null) return;
        try { await _activeSession.TryChangePlaybackPositionAsync(position.Ticks); } catch { }
    }

    public IReadOnlyList<MediaSessionSummary> GetSessions()
    {
        var list = new List<MediaSessionSummary>();
        if (_manager is null) return list;

        try
        {
            var sessions = _manager.GetSessions();
            string? activeId = _activeSession?.SourceAppUserModelId;
            for (int i = 0; i < sessions.Count; i++)
            {
                var s = sessions[i];
                string id = s.SourceAppUserModelId ?? $"session-{i}";
                var playback = s.GetPlaybackInfo();
                bool playing = playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                bool isActive = _activeSession is not null && string.Equals(id, activeId, StringComparison.OrdinalIgnoreCase);

                string title = isActive ? _current.Title : string.Empty;
                string artist = isActive ? _current.Artist : string.Empty;
                if (string.IsNullOrWhiteSpace(title))
                {
                    try
                    {
                        var task = s.TryGetMediaPropertiesAsync().AsTask();
                        if (task.Wait(120) && task.Result is { } props)
                        {
                            title = props.Title?.Trim() ?? string.Empty;
                            artist = props.Artist?.Trim() ?? string.Empty;
                        }
                    }
                    catch { }
                }

                list.Add(new MediaSessionSummary(
                    Id: id,
                    AppName: FormatAppName(id),
                    Title: string.IsNullOrWhiteSpace(title) ? FormatAppName(id) : title,
                    Artist: artist,
                    IsPlaying: playing,
                    IsActive: isActive));
            }
        }
        catch { }

        return list;
    }

    public async Task SelectSessionAsync(string sessionId)
    {
        if (_manager is null || string.IsNullOrWhiteSpace(sessionId)) return;
        try
        {
            var sessions = _manager.GetSessions();
            var match = sessions.FirstOrDefault(s =>
                string.Equals(s.SourceAppUserModelId, sessionId, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                AttachSession(match);
                await RefreshSnapshotAsync(forceThumb: true);
            }
        }
        catch { }
    }

    public void FocusActiveMediaApp()
    {
        string appId = _current.SourceAppId;
        if (string.IsNullOrWhiteSpace(appId)) return;

        string hint = FormatAppName(appId).ToLowerInvariant();
        string rawExe = Path.GetFileNameWithoutExtension(appId).ToLowerInvariant();
        try
        {
            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    if (proc.MainWindowHandle == 0) continue;
                    string pname = proc.ProcessName.ToLowerInvariant();
                    if (pname.Contains(rawExe) || pname.Contains(hint) ||
                        (hint == "chrome" && pname == "chrome") ||
                        (hint == "edge" && pname == "msedge") ||
                        (hint == "zen" && pname == "zen"))
                    {
                        Win32Interop.ForceSetForegroundWindow(proc.MainWindowHandle);
                        return;
                    }
                }
                catch { }
                finally { proc.Dispose(); }
            }
        }
        catch { }
    }

    private static string FormatAppName(string sourceAppId)
    {
        if (string.IsNullOrWhiteSpace(sourceAppId)) return "Media";
        string lower = sourceAppId.ToLowerInvariant();
        if (lower.Contains("spotify")) return "Spotify";
        if (lower.Contains("chrome")) return "Chrome";
        if (lower.Contains("msedge") || lower.Contains("edge")) return "Edge";
        if (lower.Contains("firefox")) return "Firefox";
        if (lower.Contains("zen")) return "Zen";
        if (lower.Contains("applemusic")) return "Apple Music";
        if (lower.Contains("vlc")) return "VLC";
        if (lower.Contains("foobar")) return "Foobar2000";
        if (lower.Contains("tidal")) return "Tidal";
        if (lower.Contains("youtube")) return "YouTube";
        if (lower.Contains("discord")) return "Discord";

        string file = Path.GetFileNameWithoutExtension(sourceAppId);
        int excl = file.IndexOf('!');
        if (excl > 0) file = file[..excl];
        int under = file.IndexOf('_');
        if (under > 0) file = file[..under];
        string[] segs = file.Split('.', StringSplitOptions.RemoveEmptyEntries);
        string leaf = segs.Length > 0 ? segs[^1] : file;
        return string.IsNullOrWhiteSpace(leaf) ? "Media" : char.ToUpperInvariant(leaf[0]) + leaf[1..];
    }

    public void Dispose()
    {
        if (_manager is not null)
        {
            _manager.CurrentSessionChanged -= OnCurrentSessionChanged;
            _manager.SessionsChanged -= OnSessionsChanged;
        }
        AttachSession(null);
        _refreshLock.Dispose();
    }
}
