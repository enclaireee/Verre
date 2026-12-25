using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using Cove.Core.Contracts;
using Cove.Win32.Native;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace Cove.Win32.Media;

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
    private volatile bool _disposed;

    public MediaSnapshot Current => _current;
    public event EventHandler<MediaSnapshot>? MediaChanged;

    public SmtcMediaService(IShellLogger logger)
    {
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken ct)
    {
        if (_disposed) return;
        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            if (_disposed) return;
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
        if (_disposed) return;
        AttachSession(sender.GetCurrentSession());
        _ = RefreshSnapshotAsync(forceThumb: true);
    }

    private void OnSessionsChanged(GlobalSystemMediaTransportControlsSessionManager sender, SessionsChangedEventArgs args)
    {
        if (_disposed) return;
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
            _activeSession.MediaPropertiesChanged -= OnMediaPropertiesChanged;
            _activeSession.PlaybackInfoChanged -= OnPlaybackInfoChanged;
            _activeSession.TimelinePropertiesChanged -= OnTimelinePropertiesChanged;
        }

        _activeSession = session;

        if (_activeSession is not null)
        {
            _activeSession.MediaPropertiesChanged += OnMediaPropertiesChanged;
            _activeSession.PlaybackInfoChanged += OnPlaybackInfoChanged;
            _activeSession.TimelinePropertiesChanged += OnTimelinePropertiesChanged;
        }
    }

    private void OnMediaPropertiesChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args)
    {
        if (!_disposed && ReferenceEquals(sender, _activeSession))
            _ = RefreshSnapshotAsync(forceThumb: false);
    }

    private void OnPlaybackInfoChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
    {
        if (_disposed || !ReferenceEquals(sender, _activeSession))
            return;

        var cur = _current;
        if (!cur.HasSession)
        {
            _ = RefreshSnapshotAsync(forceThumb: false);
            return;
        }

        try
        {
            var playback = sender.GetPlaybackInfo();
            var timeline = sender.GetTimelineProperties();
            bool isPlaying = playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            TimeSpan position = timeline?.Position ?? cur.Position;
            TimeSpan duration = timeline?.EndTime ?? cur.Duration;
            if (duration < position) duration = position;

            Publish(cur with
            {
                IsPlaying = isPlaying,
                Position = position,
                Duration = duration,
                SampledAtUtc = DateTimeOffset.UtcNow
            });
        }
        catch
        {
            _ = RefreshSnapshotAsync(forceThumb: false);
        }
    }

    private void OnTimelinePropertiesChanged(GlobalSystemMediaTransportControlsSession sender, TimelinePropertiesChangedEventArgs args)
    {
        if (_disposed || !ReferenceEquals(sender, _activeSession))
            return;

        var cur = _current;
        if (!cur.HasSession)
        {
            _ = RefreshSnapshotAsync(forceThumb: false);
            return;
        }

        try
        {
            var timeline = sender.GetTimelineProperties();
            if (timeline is null) return;

            TimeSpan position = timeline.Position;
            TimeSpan duration = timeline.EndTime;
            if (duration < position) duration = position;

            Publish(cur with
            {
                Position = position,
                Duration = duration,
                SampledAtUtc = DateTimeOffset.UtcNow
            });
        }
        catch { }
    }

    private async Task RefreshSnapshotAsync(bool forceThumb)
    {
        if (_disposed) return;
        bool acquired = false;
        try
        {
            acquired = await _refreshLock.WaitAsync(0);
            if (!acquired || _disposed)
                return;

            var session = _activeSession;
            if (session is null)
            {
                _cachedThumbnail = null;
                _lastTrackKey = string.Empty;
                Publish(MediaSnapshot.Empty);
                return;
            }

            var props = await session.TryGetMediaPropertiesAsync();
            if (_disposed) return;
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
                if (_disposed) return;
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
        catch (ObjectDisposedException)
        {
            // Service disposed while refresh was in flight.
        }
        catch (Exception ex)
        {
            _logger.Warn(nameof(SmtcMediaService), $"Refresh media failed: {ex.Message}");
        }
        finally
        {
            if (acquired)
            {
                try { _refreshLock.Release(); }
                catch (ObjectDisposedException) { }
            }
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
        if (_manager is null || _disposed) return list;

        try
        {
            var sessions = _manager.GetSessions();
            string? activeId = _activeSession?.SourceAppUserModelId;
            var cur = _current;
            for (int i = 0; i < sessions.Count; i++)
            {
                var s = sessions[i];
                string id = s.SourceAppUserModelId ?? $"session-{i}";
                var playback = s.GetPlaybackInfo();
                bool playing = playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                bool isActive = _activeSession is not null && string.Equals(id, activeId, StringComparison.OrdinalIgnoreCase);

                string appName = FormatAppName(id);
                string title = isActive && !string.IsNullOrWhiteSpace(cur.Title) ? cur.Title : appName;
                string artist = isActive ? cur.Artist : string.Empty;

                list.Add(new MediaSessionSummary(
                    Id: id,
                    AppName: appName,
                    Title: title,
                    Artist: artist,
                    IsPlaying: playing,
                    IsActive: isActive));
            }
        }
        catch { }

        return list;
    }

    public async Task<IReadOnlyList<MediaSessionSummary>> GetSessionsAsync(CancellationToken ct = default)
    {
        var list = new List<MediaSessionSummary>();
        var manager = _manager;
        if (manager is null || _disposed) return list;

        try
        {
            var sessions = manager.GetSessions();
            string? activeId = _activeSession?.SourceAppUserModelId;
            var cur = _current;
            for (int i = 0; i < sessions.Count; i++)
            {
                if (ct.IsCancellationRequested || _disposed)
                    break;

                var s = sessions[i];
                string id = s.SourceAppUserModelId ?? $"session-{i}";
                var playback = s.GetPlaybackInfo();
                bool playing = playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                bool isActive = _activeSession is not null && string.Equals(id, activeId, StringComparison.OrdinalIgnoreCase);

                string title = isActive ? cur.Title : string.Empty;
                string artist = isActive ? cur.Artist : string.Empty;
                if (string.IsNullOrWhiteSpace(title))
                {
                    try
                    {
                        var props = await s.TryGetMediaPropertiesAsync()
                            .AsTask()
                            .WaitAsync(TimeSpan.FromMilliseconds(150), ct)
                            .ConfigureAwait(false);
                        if (props is not null)
                        {
                            title = props.Title?.Trim() ?? string.Empty;
                            artist = props.Artist?.Trim() ?? string.Empty;
                        }
                    }
                    catch { }
                }

                string appName = FormatAppName(id);
                list.Add(new MediaSessionSummary(
                    Id: id,
                    AppName: appName,
                    Title: string.IsNullOrWhiteSpace(title) ? appName : title,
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
        int ownPid = Environment.ProcessId;
        nint matchedHwnd = 0;

        try
        {
            Win32Interop.EnumWindows((hwnd, _) =>
            {
                if (!Win32Interop.IsWindowVisible(hwnd))
                    return true;

                Win32Interop.GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid == 0 || pid == (uint)ownPid)
                    return true;

                string? exePath = ProcessMetadataCache.TryGetExecutablePath(pid);
                if (string.IsNullOrWhiteSpace(exePath))
                    return true;

                string pname = Path.GetFileNameWithoutExtension(exePath).ToLowerInvariant();
                if ((!string.IsNullOrEmpty(rawExe) && pname.Contains(rawExe, StringComparison.Ordinal)) ||
                    (!string.IsNullOrEmpty(hint) && pname.Contains(hint, StringComparison.Ordinal)) ||
                    (hint == "chrome" && pname == "chrome") ||
                    (hint == "edge" && pname == "msedge") ||
                    (hint == "zen" && pname == "zen"))
                {
                    matchedHwnd = hwnd;
                    return false;
                }
                return true;
            }, 0);

            if (matchedHwnd != 0)
                Win32Interop.ForceSetForegroundWindow(matchedHwnd);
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
        if (_disposed) return;
        _disposed = true;
        if (_manager is not null)
        {
            _manager.CurrentSessionChanged -= OnCurrentSessionChanged;
            _manager.SessionsChanged -= OnSessionsChanged;
        }
        AttachSession(null);
        _cachedThumbnail = null;
        _lastTrackKey = string.Empty;
        _refreshLock.Dispose();
    }
}
