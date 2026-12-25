using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.Core.Focus;
using Cove.Core.Lyrics;

namespace Cove.Modules.MediaNotch;

/// <summary>
/// Top-Bar coordinator for Cove's single-surface spring-morphing macOS Notch &amp; Dynamic Island.
/// Reserves clean center spacing in the Top Bar while hosting the continuous morphing DynamicIslandWindow
/// anchored flush to the top center of the primary monitor.
/// </summary>
public sealed class MediaNotchWidget : ITopBarWidget
{
    private readonly IMediaService _media;
    private readonly IAudioMixerService _audio;
    private readonly IPrivacyMonitorService _privacy;
    private readonly IScreenCaptureService _capture;
    private readonly IShellActions _actions;
    private readonly ILyricsProvider _lyrics;
    private readonly IOsdBus _osd;
    private readonly IFullscreenDetector _fullscreen;
    private readonly FocusTimerEngine _focusTimer;
    private readonly ISettingsStore _settingsStore;

    private readonly Border _centerSpacer;
    private readonly DispatcherTimer _osdHideTimer;
    private readonly DispatcherTimer _focusTickTimer;
    private readonly List<string> _shelfFiles = new();

    private DynamicIslandWindow? _island;
    private MediaSnapshot _snapshot = MediaSnapshot.Empty;
    private LyricsDocument _lyricsDoc = LyricsDocument.NotFound;
    private string _lyricsTrackKey = string.Empty;
    private CancellationTokenSource? _lyricsCts;
    private readonly EventHandler<FocusPhase> _phaseCompletedHandler;
    private readonly EventHandler _focusStateChangedHandler;
    private bool _disposed;

    public string Id => "media-notch";
    public string DisplayName => "Dynamic Island (Notch · Media · Privacy · Shelf · Focus)";
    public TopBarZone Zone => TopBarZone.Center;
    public int Order => 0;

    public MediaNotchWidget(
        IMediaService media,
        IAudioMixerService audio,
        IPrivacyMonitorService privacy,
        IScreenCaptureService capture,
        IShellActions actions,
        ILyricsProvider lyrics,
        IOsdBus osd,
        IFullscreenDetector fullscreen,
        FocusTimerEngine focusTimer,
        ISettingsStore settingsStore)
    {
        _media = media;
        _audio = audio;
        _privacy = privacy;
        _capture = capture;
        _actions = actions;
        _lyrics = lyrics;
        _osd = osd;
        _fullscreen = fullscreen;
        _focusTimer = focusTimer;
        _settingsStore = settingsStore;

        // Clean spacer inside TopBarWindow so left/right clusters never visually collide with the top-center notch
        _centerSpacer = new Border
        {
            Width = 148,
            Height = 20,
            IsHitTestVisible = false
        };

        _osdHideTimer = new DispatcherTimer();
        _osdHideTimer.Tick += (_, _) =>
        {
            _osdHideTimer.Stop();
            _island?.SetActiveOsd(null);
        };

        _focusTickTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _focusTickTimer.Tick += (_, _) =>
        {
            if (_focusTimer.IsRunning)
            {
                _focusTimer.Tick(TimeSpan.FromSeconds(1));
                _island?.RefreshFocus();
            }
            else
            {
                _focusTickTimer.Stop();
            }
        };

        _focusStateChangedHandler = (_, _) =>
        {
            if (_disposed) return;
            _centerSpacer.Dispatcher.BeginInvoke(() =>
            {
                if (_disposed) return;
                SyncFocusTickTimer();
            });
        };
        _focusTimer.StateChanged += _focusStateChangedHandler;

        _phaseCompletedHandler = (_, finishedPhase) =>
        {
            if (_disposed) return;
            _centerSpacer.Dispatcher.BeginInvoke(() =>
            {
                if (_disposed) return;
                System.Media.SystemSounds.Asterisk.Play();
                _osd.Publish(new OsdNotification(
                    OsdKind.Toast,
                    "\uE823",
                    finishedPhase == FocusPhase.Focus ? "Focus complete · Break time" : "Break finished · Ready",
                    DurationMs: 2600));
                SyncFocusTickTimer();
                _island?.RefreshFocus();
            });
        };
        _focusTimer.PhaseCompleted += _phaseCompletedHandler;
    }

    private void SyncFocusTickTimer()
    {
        bool shouldRun = !_disposed && _focusTimer.IsRunning;
        if (shouldRun && !_focusTickTimer.IsEnabled)
            _focusTickTimer.Start();
        else if (!shouldRun && _focusTickTimer.IsEnabled)
            _focusTickTimer.Stop();
    }

    public object CreateView() => _centerSpacer;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _media.MediaChanged += OnMediaChanged;
        _privacy.StatusChanged += OnPrivacyChanged;
        _settingsStore.SettingsChanged += OnSettingsChanged;
        _osd.Notified += OnOsdNotified;
        _fullscreen.FullscreenStateChanged += OnFullscreenChanged;

        _privacy.Start();
        await _media.StartAsync(cancellationToken);

        _centerSpacer.Dispatcher.Invoke(() =>
        {
            _island = new DynamicIslandWindow(
                _media, _audio, _privacy, _capture, _actions,
                _osd, _focusTimer, _settingsStore, _shelfFiles)
            {
                ShowActivated = false
            };

            var topBar = Application.Current?.Windows
                .OfType<Window>()
                .FirstOrDefault(w => w.IsVisible && w.GetType().Name == "TopBarWindow");
            if (topBar is not null)
                _island.Owner = topBar;

            bool enabled = _settingsStore.Current.IsWidgetEnabled(Id);
            if (enabled)
                _island.Show();

            ApplyMediaSnapshot(_media.Current);
            _island.UpdatePrivacy(_privacy.Current);
            _island.RefreshFocus();
            SyncFocusTickTimer();
        });
    }

    private void OnFullscreenChanged(object? sender, bool isFullscreen) =>
        _island?.SetFullscreenHidden(isFullscreen);

    private void OnOsdNotified(object? sender, OsdNotification notification)
    {
        if (!_settingsStore.Current.Osd.Enabled) return;

        _centerSpacer.Dispatcher.BeginInvoke(() =>
        {
            _island?.SetActiveOsd(notification);
            _osdHideTimer.Stop();
            _osdHideTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(notification.DurationMs, 500, 4000));
            _osdHideTimer.Start();
        });
    }

    private void OnSettingsChanged(object? sender, ShellSettings settings)
    {
        _centerSpacer.Dispatcher.BeginInvoke(() =>
        {
            if (_island is null) return;
            bool enabled = settings.IsWidgetEnabled(Id);
            if (enabled && !_island.IsVisible && !_fullscreen.IsFullscreenActive)
                _island.Show();
            else if (!enabled && _island.IsVisible)
                _island.Hide();

            _island.RepositionAndStyle();
        });
    }

    private void OnMediaChanged(object? sender, MediaSnapshot snapshot) =>
        _centerSpacer.Dispatcher.BeginInvoke(() => ApplyMediaSnapshot(snapshot));

    private void OnPrivacyChanged(object? sender, PrivacyStatusSnapshot snapshot) =>
        _centerSpacer.Dispatcher.BeginInvoke(() => _island?.UpdatePrivacy(snapshot));

    private void ApplyMediaSnapshot(MediaSnapshot snap)
    {
        _snapshot = snap;
        if (snap.HasSession)
            TriggerLyricsFetchIfNeeded(snap);

        _island?.UpdateMedia(snap, _lyricsDoc);
    }

    private void TriggerLyricsFetchIfNeeded(MediaSnapshot snap)
    {
        if (!_settingsStore.Current.Notch.EnableSyncedLyrics || !snap.HasSession)
            return;

        string key = $"{snap.Artist}||{snap.Title}";
        if (string.Equals(key, _lyricsTrackKey, StringComparison.OrdinalIgnoreCase))
            return;

        _lyricsTrackKey = key;
        _lyricsDoc = LyricsDocument.NotFound;
        _lyricsCts?.Cancel();
        _lyricsCts?.Dispose();
        _lyricsCts = new CancellationTokenSource();
        var ct = _lyricsCts.Token;

        _ = Task.Run(async () =>
        {
            var doc = await _lyrics.GetLyricsAsync(snap.Title, snap.Artist, snap.Album, snap.Duration, ct);
            if (ct.IsCancellationRequested) return;
            _lyricsDoc = doc;
            _ = _centerSpacer.Dispatcher.BeginInvoke(() => _island?.UpdateMedia(_snapshot, _lyricsDoc));
        }, ct);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _osdHideTimer.Stop();
        _focusTickTimer.Stop();
        try { _lyricsCts?.Cancel(); } catch { }
        _lyricsCts?.Dispose();
        _lyricsCts = null;

        _focusTimer.StateChanged -= _focusStateChangedHandler;
        _focusTimer.PhaseCompleted -= _phaseCompletedHandler;
        _media.MediaChanged -= OnMediaChanged;
        _privacy.StatusChanged -= OnPrivacyChanged;
        _settingsStore.SettingsChanged -= OnSettingsChanged;
        _osd.Notified -= OnOsdNotified;
        _fullscreen.FullscreenStateChanged -= OnFullscreenChanged;

        if (_island is { } island && !island.Dispatcher.HasShutdownStarted && !island.Dispatcher.HasShutdownFinished)
        {
            try { island.Dispatcher.Invoke(() => { if (island.IsLoaded) island.Close(); }); } catch { }
        }
        _island = null;
    }
}
