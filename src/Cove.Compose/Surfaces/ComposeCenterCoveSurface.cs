using System.Diagnostics;
using System.IO.Compression;
using Cove.Compose.Host;
using Cove.Compose.Primitives;
using Cove.Compose.Rendering;
using Cove.Core.Compose;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.Core.Focus;
using Cove.Core.Icons;
using Cove.Core.Lyrics;
using Cove.Core.Physics;
using Cove.Core.Theme;

namespace Cove.Compose.Surfaces;

/// <summary>
/// Cove's signature move: single-surface interruptible damped-spring Center Cove hosted on
/// Windows.UI.Composition + Direct2D WARP. Always obsidian (#09090C) regardless of wallpaper polarity.
/// Integrates Media + Synced LRCLIB Lyrics, Privacy Mic/Cam dots, Unified OSD, 2FA OTP Copy Chip,
/// Screenshot Landing Chip (with Cove.UI.exe Quick Markup launch), OLE File Drop Shelf, and Focus Timer.
/// </summary>
public sealed class ComposeCenterCoveSurface : IDisposable
{
    public const string HitPrefix = "notch.";
    private const float ExpandedWidth = 432f;
    private const float ExpandedMediaHeight = 204f;
    private const float ExpandedToolsHeight = 178f;
    private const float ExpandedShelfHeight = 206f;
    private const float ExpandedFocusHeight = 206f;

    public enum CoveTab : byte { Media, Tools, Shelf, Focus }

    private readonly ComposeAppLoop _loop;
    private readonly MonitorHost _host;
    private readonly ISettingsStore _settingsStore;
    private readonly IMediaService _media;
    private readonly IAudioMixerService _audio;
    private readonly IPrivacyMonitorService _privacy;
    private readonly IOtpNotificationService _otpService;
    private readonly IScreenshotLandingBus _screenshotBus;
    private readonly ICalendarAndTodoService _calendar;
    private readonly IClipboardHistoryService _clipboard;
    private readonly ILyricsProvider _lyrics;
    private readonly IOsdBus _osd;
    private readonly FocusTimerEngine _focus;
    private readonly IShellActions _actions;

    private readonly GlassSurfaceNode _glass;
    private readonly PaintedSurface _surface;
    private readonly List<string> _shelfFiles = new();
    private readonly List<HitNode> _localHitNodes = new(24);
    private readonly double[] _eqPhase = [0.0, 1.15, 2.35, 3.55, 4.75];
    private readonly double[] _eqSpeed = [5.4, 6.8, 8.2, 6.2, 5.0];

    private CoveThemePalette _palette;
    private MediaSnapshot _mediaSnap = MediaSnapshot.Empty;
    private DecodedBitmap? _albumArtBmp;
    private byte[]? _lastThumbRef;
    private LyricsDocument _lyricsDoc = LyricsDocument.NotFound;
    private string _lyricsTrackKey = string.Empty;
    private CancellationTokenSource? _lyricsCts;
    private IReadOnlyList<MediaSessionSummary> _sessions = Array.Empty<MediaSessionSummary>();
    private PrivacyStatusSnapshot _privacySnap = PrivacyStatusSnapshot.Empty;
    private OsdNotification? _activeOsd;
    private OtpNotification? _activeOtp;
    private ScreenshotLandingItem? _activeScreenshot;
    private DecodedBitmap? _screenshotThumb;
    private CalendarEventItem? _upcomingEvent;

    private CoveTab _activeTab = CoveTab.Media;
    private bool _isExpanded;
    private bool _isFullscreenHidden;
    private bool _pointerInside;
    private bool _isDraggingSeek;
    private RectF _seekBarRect;
    private string? _hoveredId;
    private float _curWidth = 84f;
    private float _curHeight = 26f;
    private float _curX;
    private float _curY;
    private float _curRadius = 13f;

    private nuint _hoverOpenTimer;
    private nuint _hoverCloseTimer;
    private nuint _osdTimer;
    private nuint _otpTimer;
    private nuint _screenshotTimer;
    private nuint _tickTimer;
    private nuint _calendarTimer;
    private bool _eqLoopActive;
    private bool _disposed;

    public ComposeCenterCoveSurface(
        ComposeAppLoop loop,
        MonitorHost host,
        ISettingsStore settingsStore,
        IMediaService media,
        IAudioMixerService audio,
        IPrivacyMonitorService privacy,
        IOtpNotificationService otpService,
        IScreenshotLandingBus screenshotBus,
        ICalendarAndTodoService calendar,
        IClipboardHistoryService clipboard,
        ILyricsProvider lyrics,
        IOsdBus osd,
        FocusTimerEngine focus,
        IShellActions actions,
        CoveThemePalette initialPalette)
    {
        _loop = loop;
        _host = host;
        _settingsStore = settingsStore;
        _media = media;
        _audio = audio;
        _privacy = privacy;
        _otpService = otpService;
        _screenshotBus = screenshotBus;
        _calendar = calendar;
        _clipboard = clipboard;
        _lyrics = lyrics;
        _osd = osd;
        _focus = focus;
        _actions = actions;
        _palette = initialPalette;

        _glass = new GlassSurfaceNode(_loop.Graphics, GlassBackdropMode.Obsidian, withMicroGrain: false, dpiScale: _host.DpiScale);
        _surface = new PaintedSurface(_loop.Graphics, 440, 220, _host.DpiScale);
        _glass.ContentContainer.Children.InsertAtTop(_surface.Visual);
        _host.GetLayer(ComposeLayers.CenterCove).Children.InsertAtTop(_glass.RootVisual);

        _host.EnableOleDragDrop();
        _host.FileDragOver += OnFileDragOver;
        _host.FilesDropped += OnFilesDropped;

        _media.MediaChanged += OnMediaChanged;
        _privacy.StatusChanged += OnPrivacyChanged;
        _osd.Notified += OnOsdNotified;
        _otpService.ActiveOtpChanged += OnOtpChanged;
        _screenshotBus.ScreenshotLanded += OnScreenshotLanded;
        _focus.StateChanged += OnFocusStateChanged;
        _focus.PhaseCompleted += OnFocusPhaseCompleted;
        _calendar.Changed += OnCalendarChanged;

        _mediaSnap = _media.Current;
        _privacySnap = _privacy.Current;
        _activeOtp = _otpService.ActiveOtp;

        ApplyTheme(_palette);
        RefreshUpcomingCalendar();
        _calendarTimer = _loop.StartTimer(30_000, RefreshUpcomingCalendar);
        SyncLayout(animate: false);
    }

    private void OnMediaChanged(object? s, MediaSnapshot snap)
    {
        _mediaSnap = snap;
        if (!ReferenceEquals(snap.ThumbnailBytes, _lastThumbRef))
        {
            _lastThumbRef = snap.ThumbnailBytes;
            _albumArtBmp = snap.ThumbnailBytes is not null
                ? _loop.Graphics.IconCache.DecodeBytes(snap.ThumbnailBytes, 128)
                : null;
        }
        FetchLyricsIfNeeded(snap);
        _loop.Post(() =>
        {
            SyncLiveTimers();
            SyncLayout(animate: true);
        });
    }

    private void OnPrivacyChanged(object? s, PrivacyStatusSnapshot snap)
    {
        _privacySnap = snap;
        _loop.Post(() => SyncLayout(animate: true));
    }

    private void OnOsdNotified(object? s, OsdNotification osd)
    {
        _loop.Post(() =>
        {
            _activeOsd = osd;
            _loop.StopTimer(ref _osdTimer);
            _osdTimer = _loop.StartTimer((uint)Math.Clamp(osd.DurationMs, 600, 5000), () =>
            {
                _loop.StopTimer(ref _osdTimer);
                _activeOsd = null;
                SyncLayout(animate: true);
            });
            SyncLayout(animate: true);
        });
    }

    private void OnOtpChanged(object? s, OtpNotification? otp)
    {
        _loop.Post(() =>
        {
            if (!_settingsStore.Current.Notch.EnableOtpDetection) return;
            _activeOtp = otp;
            _loop.StopTimer(ref _otpTimer);
            if (otp is not null)
            {
                _otpTimer = _loop.StartTimer(22_000, () =>
                {
                    _loop.StopTimer(ref _otpTimer);
                    _activeOtp = null;
                    SyncLayout(animate: true);
                });
            }
            SyncLayout(animate: true);
        });
    }

    private void OnScreenshotLanded(object? s, ScreenshotLandingItem item)
    {
        _loop.Post(() =>
        {
            if (!_settingsStore.Current.Notch.EnableScreenshotLanding) return;
            _activeScreenshot = item;
            _screenshotThumb = null;
            if (File.Exists(item.ImagePath))
            {
                _ = Task.Run(() =>
                {
                    try
                    {
                        byte[] bytes = File.ReadAllBytes(item.ImagePath);
                        var bmp = _loop.Graphics.IconCache.DecodeBytes(bytes, 96);
                        _loop.Post(() =>
                        {
                            if (_activeScreenshot?.Id == item.Id)
                            {
                                _screenshotThumb = bmp;
                                RepaintContent();
                            }
                        });
                    }
                    catch { }
                });
            }

            _loop.StopTimer(ref _screenshotTimer);
            int dur = Math.Clamp(_settingsStore.Current.Notch.ScreenshotLandingDurationMs, 2500, 20000);
            _screenshotTimer = _loop.StartTimer((uint)dur, () =>
            {
                _loop.StopTimer(ref _screenshotTimer);
                _activeScreenshot = null;
                _screenshotThumb = null;
                SyncLayout(animate: true);
            });
            SyncLayout(animate: true);
        });
    }

    private void OnFocusStateChanged(object? s, EventArgs e) => _loop.Post(() => { SyncLiveTimers(); SyncLayout(animate: true); });
    private void OnFocusPhaseCompleted(object? s, FocusPhase phase)
    {
        _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE823", phase == FocusPhase.Focus ? "Focus session complete" : "Break finished", DurationMs: 2600));
        _loop.Post(() => SyncLayout(animate: true));
    }
    private void OnCalendarChanged(object? s, EventArgs e) => _loop.Post(RefreshUpcomingCalendar);

    private void OnFileDragOver(float x, float y)
    {
        if (!_isExpanded || _activeTab != CoveTab.Shelf)
        {
            _activeTab = CoveTab.Shelf;
            Expand();
        }
    }

    private void OnFilesDropped(string[] files, float x, float y)
    {
        foreach (string f in files)
        {
            if (!_shelfFiles.Contains(f, StringComparer.OrdinalIgnoreCase))
                _shelfFiles.Add(f);
        }
        _activeTab = CoveTab.Shelf;
        Expand();
        RepaintContent();
    }

    public void ApplyTheme(CoveThemePalette palette)
    {
        _palette = palette;
        _glass.ApplyTheme(palette);
        _glass.RespectReduceMotion = _settingsStore.Current.Theme.RespectReduceMotion;
        RepaintContent();
    }

    public void ApplySettings()
    {
        _glass.RespectReduceMotion = _settingsStore.Current.Theme.RespectReduceMotion;
        SyncLayout(animate: true);
    }

    public void SetDpiScale(float dpiScale)
    {
        _glass.SetDpiScale(dpiScale);
        SyncLayout(animate: false);
    }

    public void SetFullscreenHidden(bool hidden)
    {
        _isFullscreenHidden = hidden && _settingsStore.Current.TopBar.HideOnFullscreen;
        _glass.SetVisible(!_isFullscreenHidden);
        SyncLiveTimers();
        SyncHitNodes();
    }

    public bool IsExpanded => _isExpanded;

    public void Collapse()
    {
        if (!_isExpanded) return;
        _isExpanded = false;
        _loop.StopTimer(ref _hoverOpenTimer);
        _loop.StopTimer(ref _hoverCloseTimer);
        SyncLiveTimers();
        SyncLayout(animate: true);
    }

    public void Expand(CoveTab? tab = null)
    {
        _loop.StopTimer(ref _hoverOpenTimer);
        _loop.StopTimer(ref _hoverCloseTimer);
        if (tab is { } t) _activeTab = t;
        if (_isExpanded)
        {
            SyncLayout(animate: true);
            return;
        }
        _isExpanded = true;
        _ = RefreshMediaSessionsAsync();
        SyncLiveTimers();
        SyncLayout(animate: true);
    }

    public bool HandleHover(HoverTransition transition)
    {
        string? id = transition.Current?.Id;
        bool inside = id is not null && id.StartsWith(HitPrefix, StringComparison.Ordinal);

        if (inside != _pointerInside)
        {
            _pointerInside = inside;
            if (inside)
            {
                _loop.StopTimer(ref _hoverCloseTimer);
                if (!_isExpanded && _settingsStore.Current.Notch.ExpandOnHover && _activeOsd is null && _activeOtp is null && _activeScreenshot is null)
                {
                    int delay = Math.Clamp(_settingsStore.Current.Notch.HoverExpandDelayMs, 60, 600);
                    _loop.StopTimer(ref _hoverOpenTimer);
                    _hoverOpenTimer = _loop.StartTimer((uint)delay, () =>
                    {
                        _loop.StopTimer(ref _hoverOpenTimer);
                        if (_pointerInside) Expand();
                    });
                }
            }
            else
            {
                _loop.StopTimer(ref _hoverOpenTimer);
                if (_isExpanded && !_isDraggingSeek)
                {
                    _loop.StopTimer(ref _hoverCloseTimer);
                    _hoverCloseTimer = _loop.StartTimer(240, () =>
                    {
                        _loop.StopTimer(ref _hoverCloseTimer);
                        if (!_pointerInside && !_isDraggingSeek) Collapse();
                    });
                }
            }
        }

        string? nextHover = inside ? id : null;
        if (!string.Equals(_hoveredId, nextHover, StringComparison.Ordinal))
        {
            _hoveredId = nextHover;
            RepaintContent();
            return true;
        }
        return inside;
    }

    public bool HandlePointerDown(PointerEvent e)
    {
        if (e.Target is null || !e.Target.Id.StartsWith(HitPrefix, StringComparison.Ordinal))
        {
            if (_isExpanded) Collapse();
            return false;
        }

        string id = e.Target.Id;
        if (e.Button != PointerButton.Left) return true;

        if (!_isExpanded)
        {
            if (id == "notch.otp.copy" && _activeOtp is not null)
            {
                _clipboard.CopyText(_activeOtp.Code);
                _otpService.DismissActive();
                _activeOtp = null;
                _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE8C8", "2FA Code Copied", DurationMs: 1200));
                SyncLayout(animate: true);
                return true;
            }
            if (id == "notch.otp.close")
            {
                _otpService.DismissActive();
                _activeOtp = null;
                SyncLayout(animate: true);
                return true;
            }
            if (id == "notch.shot.markup" && _activeScreenshot is not null)
            {
                string path = _activeScreenshot.ImagePath;
                _activeScreenshot = null;
                _screenshotThumb = null;
                SyncLayout(animate: true);
                _actions.OpenScreenshotMarkup(path);
                return true;
            }
            if (id == "notch.shot.copy" && _activeScreenshot is not null)
            {
                _clipboard.CopyImageFile(_activeScreenshot.ImagePath);
                _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE8C8", "Screenshot copied", DurationMs: 1200));
                _activeScreenshot = null;
                SyncLayout(animate: true);
                return true;
            }
            if (id == "notch.shot.close")
            {
                _activeScreenshot = null;
                _screenshotThumb = null;
                SyncLayout(animate: true);
                return true;
            }

            Expand();
            return true;
        }

        // Expanded interactive controls
        switch (id)
        {
            case "notch.tab.media": _activeTab = CoveTab.Media; SyncLayout(animate: true); return true;
            case "notch.tab.tools": _activeTab = CoveTab.Tools; SyncLayout(animate: true); return true;
            case "notch.tab.shelf": _activeTab = CoveTab.Shelf; SyncLayout(animate: true); return true;
            case "notch.tab.focus": _activeTab = CoveTab.Focus; SyncLayout(animate: true); return true;
            case "notch.media.prev": _ = _media.PreviousAsync(); return true;
            case "notch.media.play": _ = _media.TogglePlayPauseAsync(); return true;
            case "notch.media.next": _ = _media.NextAsync(); return true;
            case "notch.media.art": _media.FocusActiveMediaApp(); Collapse(); return true;
            case "notch.media.seek":
                _isDraggingSeek = true;
                _host.SetInputCapture("notch.media.seek");
                SeekFromMonitorX(e.XDip);
                return true;

            case "notch.tool.mic": _privacy.ToggleMicMute(); RepaintContent(); return true;
            case "notch.tool.focus": _activeTab = CoveTab.Focus; SyncLayout(animate: true); return true;
            case "notch.tool.spotlight": Collapse(); _actions.OpenSpotlight(); return true;
            case "notch.tool.clipboard": Collapse(); _actions.OpenClipboard(); return true;
            case "notch.tool.scratchpad": Collapse(); _actions.OpenScratchpad(); return true;
            case "notch.tool.ocr": Collapse(); _actions.StartOcrCapture(); return true;
            case "notch.tool.color": Collapse(); _actions.StartColorPicker(); return true;
            case "notch.tool.region": Collapse(); _actions.StartRegionCapture(); return true;

            case "notch.shelf.zip": ZipShelfFiles(); return true;
            case "notch.shelf.copy":
                if (_shelfFiles.Count > 0)
                {
                    _clipboard.CopyText(string.Join(Environment.NewLine, _shelfFiles));
                    _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE8C8", $"Copied {_shelfFiles.Count} paths", DurationMs: 1200));
                }
                return true;
            case "notch.shelf.clear": _shelfFiles.Clear(); RepaintContent(); return true;

            case "notch.focus.preset.15": _focus.SetPreset(15, 3); RepaintContent(); return true;
            case "notch.focus.preset.25": _focus.SetPreset(25, 5); RepaintContent(); return true;
            case "notch.focus.preset.50": _focus.SetPreset(50, 10); RepaintContent(); return true;
            case "notch.focus.start":
                if (_focus.IsRunning) _focus.TogglePause();
                else if (_focus.Phase == FocusPhase.Idle) _focus.StartFocus();
                else _focus.TogglePause();
                RepaintContent();
                return true;
            case "notch.focus.reset": _focus.Reset(); RepaintContent(); return true;
        }

        if (id.StartsWith("notch.session.", StringComparison.Ordinal) &&
            int.TryParse(id.AsSpan("notch.session.".Length), out int sIdx) &&
            sIdx >= 0 && sIdx < _sessions.Count)
        {
            _ = _media.SelectSessionAsync(_sessions[sIdx].Id);
            return true;
        }

        if (id.StartsWith("notch.shelf.open.", StringComparison.Ordinal) &&
            int.TryParse(id.AsSpan("notch.shelf.open.".Length), out int fIdx) &&
            fIdx >= 0 && fIdx < _shelfFiles.Count)
        {
            try { using var _ = Process.Start(new ProcessStartInfo(_shelfFiles[fIdx]) { UseShellExecute = true }); } catch { }
            return true;
        }

        if (id.StartsWith("notch.shelf.rm.", StringComparison.Ordinal) &&
            int.TryParse(id.AsSpan("notch.shelf.rm.".Length), out int rmIdx) &&
            rmIdx >= 0 && rmIdx < _shelfFiles.Count)
        {
            _shelfFiles.RemoveAt(rmIdx);
            RepaintContent();
            return true;
        }

        return true;
    }

    public bool HandlePointerMove(float xDip, float yDip)
    {
        if (!_isDraggingSeek) return false;
        SeekFromMonitorX(xDip);
        return true;
    }

    public bool HandlePointerUp(PointerEvent e)
    {
        if (!_isDraggingSeek) return false;
        _isDraggingSeek = false;
        _host.SetInputCapture(null);
        SeekFromMonitorX(e.XDip);
        return true;
    }

    private void SeekFromMonitorX(float monXDip)
    {
        if (_mediaSnap.Duration <= TimeSpan.Zero || _seekBarRect.Width <= 4f) return;
        float localX = monXDip - _curX;
        double frac = Math.Clamp((localX - _seekBarRect.Left) / _seekBarRect.Width, 0.0, 1.0);
        _ = _media.SeekAsync(TimeSpan.FromTicks((long)(_mediaSnap.Duration.Ticks * frac)));
        RepaintContent();
    }

    private void ZipShelfFiles()
    {
        if (_shelfFiles.Count == 0) return;
        var files = _shelfFiles.ToList();
        _ = Task.Run(() =>
        {
            try
            {
                string dest = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    $"CoveShelf_{DateTime.Now:yyyyMMdd_HHmmss}.zip");
                using var archive = ZipFile.Open(dest, ZipArchiveMode.Create);
                foreach (string path in files)
                {
                    if (File.Exists(path))
                        archive.CreateEntryFromFile(path, Path.GetFileName(path));
                }
                _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE74E", $"Zipped {files.Count} file(s) to Desktop", DurationMs: 1800));
            }
            catch { }
        });
    }

    private void SyncLayout(bool animate)
    {
        if (_disposed) return;

        var notch = _settingsStore.Current.Notch;
        var bar = _settingsStore.Current.TopBar;
        bool isMacNotch = notch.Style == NotchVisualStyle.MacNotch;
        float compactH = isMacNotch ? Math.Clamp(bar.HeightPx, 26, 36) : Math.Clamp(bar.HeightPx - 4, 24, 32);
        float topY = isMacNotch ? 0f : (bar.Style == TopBarVisualStyle.FloatingIslands ? Math.Clamp(bar.TopMarginPx, 2, 12) + 2f : 2f);

        float targetW, targetH, targetR;
        bool visible = !_isFullscreenHidden && _settingsStore.Current.IsWidgetEnabled("media-notch");

        if (_isExpanded)
        {
            targetW = ExpandedWidth;
            targetH = _activeTab switch
            {
                CoveTab.Tools => ExpandedToolsHeight,
                CoveTab.Shelf => ExpandedShelfHeight,
                CoveTab.Focus => ExpandedFocusHeight,
                _ => _lyricsDoc.IsSynced && _lyricsDoc.SyncedLines.Count > 0 && _settingsStore.Current.Notch.EnableSyncedLyrics ? ExpandedMediaHeight + 48f : ExpandedMediaHeight
            };
            targetR = isMacNotch ? 20f : 22f;
        }
        else if (_activeOsd is not null)
        {
            targetW = _activeOsd.Progress01.HasValue ? 248f : 210f;
            targetH = MathF.Max(compactH, 30f);
            targetR = targetH * 0.5f;
        }
        else if (_activeOtp is not null)
        {
            targetW = 264f;
            targetH = MathF.Max(compactH, 32f);
            targetR = targetH * 0.5f;
        }
        else if (_activeScreenshot is not null)
        {
            targetW = 304f;
            targetH = MathF.Max(compactH, 36f);
            targetR = 16f;
        }
        else
        {
            bool hasActivity = _mediaSnap.HasSession ||
                               _privacySnap.IsMicInUse ||
                               _privacySnap.IsCameraInUse ||
                               _focus.IsRunning ||
                               _upcomingEvent is not null;

            if (!hasActivity && notch.IdleMode == NotchIdleMode.HiddenUntilActive && !_pointerInside)
            {
                targetW = 92f;
                targetH = 8f;
                targetR = 4f;
            }
            else if (!hasActivity)
            {
                targetW = 96f;
                targetH = compactH;
                targetR = isMacNotch ? 12f : compactH * 0.5f;
            }
            else
            {
                float w = 132f;
                if (_mediaSnap.HasSession) w += MathF.Min(128f, MathF.Max(64f, _mediaSnap.Title.Length * 6.5f));
                if (_privacySnap.IsMicInUse) w += 18f;
                if (_privacySnap.IsCameraInUse) w += 18f;
                if (_focus.IsRunning) w += 56f;
                if (!_mediaSnap.HasSession && _upcomingEvent is not null) w += 108f;
                targetW = Math.Clamp(w, 128f, 340f);
                targetH = compactH;
                targetR = isMacNotch ? 13f : compactH * 0.5f;
            }
        }

        float targetX = MathF.Round((_host.WidthDip - targetW) * 0.5f);
        bool expanding = targetW > _curWidth || targetH > _curHeight;
        _curX = targetX;
        _curY = topY;
        _curWidth = targetW;
        _curHeight = targetH;
        _curRadius = targetR;

        _glass.SetVisible(visible);
        if (!visible)
        {
            SyncHitNodes();
            return;
        }

        if (animate)
        {
            var cfg = _activeOsd is not null
                ? SpringConfig.OsdMorph
                : (expanding ? SpringConfig.NotchOpen : SpringConfig.NotchClose);
            _glass.AnimateBoundsDip(_curX, _curY, _curWidth, _curHeight, _curRadius, cfg);
        }
        else
        {
            _glass.SnapBoundsDip(_curX, _curY, _curWidth, _curHeight, _curRadius);
        }

        RepaintContent();
        SyncHitNodes();
    }

    private void RepaintContent()
    {
        if (_disposed || _isFullscreenHidden) return;

        _localHitNodes.Clear();
        float w = _curWidth;
        float h = _curHeight;
        var p = _palette;

        _surface.Paint(w, h, _host.DpiScale, (c, cw, ch) =>
        {
            c.Clear();

            if (_isExpanded)
            {
                PaintExpanded(c, cw, ch);
                return;
            }

            if (_activeOsd is { } osd)
            {
                PaintOsdStrip(c, cw, ch, osd);
                return;
            }

            if (_activeOtp is { } otp)
            {
                PaintOtpStrip(c, cw, ch, otp);
                return;
            }

            if (_activeScreenshot is { } shot)
            {
                PaintScreenshotStrip(c, cw, ch, shot);
                return;
            }

            PaintCompactStrip(c, cw, ch);
        });

        SyncHitNodes();
    }

    private void PaintCompactStrip(Canvas2D c, float w, float h)
    {
        bool hasActivity = _mediaSnap.HasSession || _privacySnap.IsMicInUse || _privacySnap.IsCameraInUse || _focus.IsRunning || _upcomingEvent is not null;
        if (!hasActivity)
        {
            // Whisper-quiet resting indicator pill
            if (h >= 16f)
            {
                var pillColor = _pointerInside ? RgbaColor.FromArgb(140, 255, 255, 255) : RgbaColor.FromArgb(62, 255, 255, 255);
                c.FillRoundedRect(new RectF((w - 34f) * 0.5f, (h - 3.5f) * 0.5f, 34f, 3.5f), 1.75f, pillColor);
            }
            return;
        }

        float lx = 10f;
        float rx = w - 10f;

        // Right wing: Privacy dots + EQ bars + Focus badge
        if (_privacySnap.IsCameraInUse)
        {
            rx -= 10f;
            c.FillEllipse(rx + 3f, h * 0.5f, 3.5f, 3.5f, _palette.PrivacyCamera);
            rx -= 6f;
        }
        if (_privacySnap.IsMicInUse)
        {
            rx -= 10f;
            c.FillEllipse(rx + 3f, h * 0.5f, 3.5f, 3.5f, _palette.PrivacyMic);
            rx -= 6f;
        }
        if (_mediaSnap.HasSession)
        {
            float eqW = 22f;
            rx -= eqW;
            for (int i = 0; i < 5; i++)
            {
                float barH = _mediaSnap.IsPlaying
                    ? 4f + (float)(Math.Sin(_eqPhase[i]) * 0.5 + 0.5) * 9f
                    : 3.5f;
                c.FillRoundedRect(new RectF(rx + i * 4.2f, (h - barH) * 0.5f, 2.4f, barH), 1.2f, _palette.NotchAccent);
            }
            rx -= 8f;
        }
        if (_focus.IsRunning)
        {
            string rem = $"{(int)_focus.Remaining.TotalMinutes:00}:{_focus.Remaining.Seconds:00}";
            rx -= 48f;
            c.FillRoundedRect(new RectF(rx, (h - 18f) * 0.5f, 46f, 18f), 9f, _palette.NotchAccentSoftFill);
            c.DrawText(rem, new RectF(rx, 0, 46f, h), _palette.NotchAccent, 10.5f, TextFontRole.Primary, TextWeight.SemiBold, tabularNumerals: true, centerH: true);
            rx -= 6f;
        }

        // Left wing: Album art + track title OR upcoming calendar glance
        if (_mediaSnap.HasSession)
        {
            float artSz = MathF.Min(18f, h - 6f);
            var artRect = new RectF(lx, (h - artSz) * 0.5f, artSz, artSz);
            if (_albumArtBmp is not null)
                c.DrawBitmap(_albumArtBmp, artRect, cornerRadius: 4f);
            else
            {
                c.FillRoundedRect(artRect, 4f, _palette.NotchAccentSoftFill);
                c.DrawIcon(CoveIconPaths.Music, artRect.CenterX - 5f, artRect.CenterY - 5f, 10f, _palette.NotchAccent);
            }
            lx += artSz + 7f;
            string title = string.IsNullOrWhiteSpace(_mediaSnap.Title) ? "Playing" : _mediaSnap.Title;
            c.DrawText(title, new RectF(lx, 0, MathF.Max(20f, rx - lx), h), _palette.NotchTextPrimary, 11.5f, TextFontRole.Primary, TextWeight.Medium);
        }
        else if (_upcomingEvent is { } ev)
        {
            c.DrawIcon(CoveIconPaths.Calendar, lx, (h - 12f) * 0.5f, 12f, _palette.NotchAccent);
            lx += 17f;
            string label = $"{ev.StartLocal:HH:mm} {ev.Title}";
            c.DrawText(label, new RectF(lx, 0, MathF.Max(20f, rx - lx), h), _palette.NotchTextPrimary, 11.5f, TextFontRole.Primary, TextWeight.Medium, tabularNumerals: true);
        }
    }

    private void PaintOsdStrip(Canvas2D c, float w, float h, OsdNotification osd)
    {
        string icon = CoveIconPaths.FromLegacyGlyph(osd.IconGlyph);
        c.DrawIcon(icon, 12f, (h - 14f) * 0.5f, 14f, _palette.NotchAccent);

        if (osd.Progress01 is { } prog)
        {
            float trackX = 34f;
            float trackW = MathF.Max(60f, w - 92f);
            var track = new RectF(trackX, (h - 5f) * 0.5f, trackW, 5f);
            c.FillRoundedRect(track, 2.5f, RgbaColor.FromArgb(44, 255, 255, 255));
            c.FillRoundedRect(new RectF(track.Left, track.Top, track.Width * Math.Clamp((float)prog, 0f, 1f), track.Height), 2.5f, _palette.NotchAccent);
            c.DrawText(osd.Title, new RectF(track.Right + 8f, 0, 44f, h), _palette.NotchTextPrimary, 11.5f, TextFontRole.Primary, TextWeight.SemiBold, tabularNumerals: true, rightAlign: true);
        }
        else
        {
            c.DrawText(osd.Title, new RectF(34f, 0, w - 46f, h), _palette.NotchTextPrimary, 12f, TextFontRole.Primary, TextWeight.Medium);
        }
    }

    private void PaintOtpStrip(Canvas2D c, float w, float h, OtpNotification otp)
    {
        c.DrawIcon(CoveIconPaths.Key, 12f, (h - 13f) * 0.5f, 13f, _palette.NotchAccent);
        c.DrawText(otp.SourceApp, new RectF(30f, 0, 74f, h), _palette.NotchTextSecondary, 11f, TextFontRole.Primary, TextWeight.Medium);

        var copyBtn = new RectF(108f, (h - 22f) * 0.5f, w - 138f, 22f);
        bool hoverCopy = _hoveredId == "notch.otp.copy";
        c.FillRoundedRect(copyBtn, 11f, hoverCopy ? _palette.NotchAccent : _palette.NotchAccentSoftFill);
        c.DrawText($"Copy {otp.DisplayCode}", copyBtn, hoverCopy ? _palette.NotchAccentForeground : _palette.NotchAccent, 11.5f, TextFontRole.Mono, TextWeight.SemiBold, tabularNumerals: true, centerH: true);
        AddLocalHit("notch.otp.copy", copyBtn, 11f);

        var closeBtn = new RectF(w - 26f, (h - 20f) * 0.5f, 20f, 20f);
        c.DrawIcon(CoveIconPaths.Close, closeBtn.CenterX - 5f, closeBtn.CenterY - 5f, 10f, _palette.NotchTextMuted);
        AddLocalHit("notch.otp.close", closeBtn, 10f);
    }

    private void PaintScreenshotStrip(Canvas2D c, float w, float h, ScreenshotLandingItem shot)
    {
        var thumbRect = new RectF(10f, (h - 24f) * 0.5f, 36f, 24f);
        if (_screenshotThumb is not null)
            c.DrawBitmap(_screenshotThumb, thumbRect, cornerRadius: 5f);
        else
            c.FillRoundedRect(thumbRect, 5f, RgbaColor.FromArgb(30, 255, 255, 255));

        var markupBtn = new RectF(54f, (h - 22f) * 0.5f, 76f, 22f);
        c.FillRoundedRect(markupBtn, 11f, _hoveredId == "notch.shot.markup" ? _palette.NotchAccent : _palette.NotchAccentSoftFill);
        c.DrawText("Markup", markupBtn, _hoveredId == "notch.shot.markup" ? _palette.NotchAccentForeground : _palette.NotchAccent, 11f, TextFontRole.Primary, TextWeight.SemiBold, centerH: true);
        AddLocalHit("notch.shot.markup", markupBtn, 11f);

        var copyBtn = new RectF(136f, (h - 22f) * 0.5f, 64f, 22f);
        c.FillRoundedRect(copyBtn, 11f, RgbaColor.FromArgb(_hoveredId == "notch.shot.copy" ? (byte)42 : (byte)22, 255, 255, 255));
        c.DrawText("Copy", copyBtn, _palette.NotchTextPrimary, 11f, TextFontRole.Primary, TextWeight.Medium, centerH: true);
        AddLocalHit("notch.shot.copy", copyBtn, 11f);

        string dims = shot.WidthPx > 0 ? $"{shot.WidthPx}×{shot.HeightPx}" : "Saved";
        c.DrawText(dims, new RectF(206f, 0, w - 234f, h), _palette.NotchTextMuted, 10.5f, TextFontRole.Primary, TextWeight.Regular, tabularNumerals: true, centerH: true);

        var closeBtn = new RectF(w - 26f, (h - 20f) * 0.5f, 20f, 20f);
        c.DrawIcon(CoveIconPaths.Close, closeBtn.CenterX - 5f, closeBtn.CenterY - 5f, 10f, _palette.NotchTextMuted);
        AddLocalHit("notch.shot.close", closeBtn, 10f);
    }

    private void PaintExpanded(Canvas2D c, float w, float h)
    {
        // Header: 4-tab segmented pill + privacy status dots
        float tabY = 12f;
        float tabW = 64f;
        float stripW = tabW * 4f + 8f;
        var stripRect = new RectF(14f, tabY, stripW, 26f);
        c.FillRoundedRect(stripRect, 13f, RgbaColor.FromArgb(20, 255, 255, 255));

        (CoveTab Tab, string Id, string Label)[] tabs =
        [
            (CoveTab.Media, "notch.tab.media", "Media"),
            (CoveTab.Tools, "notch.tab.tools", "Tools"),
            (CoveTab.Shelf, "notch.tab.shelf", "Shelf"),
            (CoveTab.Focus, "notch.tab.focus", "Focus")
        ];

        for (int i = 0; i < tabs.Length; i++)
        {
            var r = new RectF(stripRect.Left + 4f + i * tabW, stripRect.Top + 3f, tabW, 20f);
            bool active = tabs[i].Tab == _activeTab;
            if (active)
                c.FillRoundedRect(r, 10f, _palette.NotchAccentSoftFill);
            else if (_hoveredId == tabs[i].Id)
                c.FillRoundedRect(r, 10f, RgbaColor.FromArgb(18, 255, 255, 255));

            c.DrawText(tabs[i].Label, r, active ? _palette.NotchAccent : _palette.NotchTextSecondary, 11.5f, TextFontRole.Primary, active ? TextWeight.SemiBold : TextWeight.Medium, centerH: true);
            AddLocalHit(tabs[i].Id, r, 10f);
        }

        // Right header privacy status badges
        float px = w - 16f;
        if (_privacySnap.IsCameraInUse)
        {
            px -= 18f;
            c.FillEllipse(px + 9f, tabY + 13f, 4f, 4f, _palette.PrivacyCamera);
        }
        if (_privacySnap.IsMicInUse)
        {
            px -= 18f;
            c.FillEllipse(px + 9f, tabY + 13f, 4f, 4f, _palette.PrivacyMic);
        }

        c.FillRect(new RectF(14f, 46f, w - 28f, 1f), RgbaColor.FromArgb(22, 255, 255, 255));

        var body = new RectF(14f, 54f, w - 28f, h - 66f);
        switch (_activeTab)
        {
            case CoveTab.Media: PaintMediaTab(c, body); break;
            case CoveTab.Tools: PaintToolsTab(c, body); break;
            case CoveTab.Shelf: PaintShelfTab(c, body); break;
            case CoveTab.Focus: PaintFocusTab(c, body); break;
        }
    }

    private void PaintMediaTab(Canvas2D c, RectF body)
    {
        // Cover art (58x58) + title/artist + transport controls
        var artRect = new RectF(body.Left, body.Top + 2f, 58f, 58f);
        if (_albumArtBmp is not null)
        {
            c.DrawBitmap(_albumArtBmp, artRect, cornerRadius: 10f);
            c.StrokeRoundedRect(artRect, 10f, RgbaColor.FromArgb(36, 255, 255, 255), 1f);
        }
        else
        {
            c.FillRoundedRect(artRect, 10f, _palette.NotchAccentSoftFill);
            c.DrawIcon(CoveIconPaths.Music, artRect.CenterX - 12f, artRect.CenterY - 12f, 24f, _palette.NotchAccent);
        }
        AddLocalHit("notch.media.art", artRect, 10f);

        float textX = artRect.Right + 12f;
        float transportW = 104f;
        float textW = MathF.Max(80f, body.Right - textX - transportW - 8f);
        string title = _mediaSnap.HasSession ? _mediaSnap.Title : "Nothing Playing";
        string artist = _mediaSnap.HasSession ? _mediaSnap.Artist : "Play music or video to control it here";
        c.DrawText(title, new RectF(textX, body.Top + 6f, textW, 22f), _palette.NotchTextPrimary, 13.5f, TextFontRole.Display, TextWeight.SemiBold);
        c.DrawText(artist, new RectF(textX, body.Top + 28f, textW, 18f), _palette.NotchTextSecondary, 11.5f, TextFontRole.Primary, TextWeight.Regular);

        // Multi-session switcher chips (if > 1 session)
        if (_sessions.Count > 1)
        {
            float sx = textX;
            for (int i = 0; i < Math.Min(3, _sessions.Count); i++)
            {
                var sess = _sessions[i];
                var chip = new RectF(sx, body.Top + 48f, 56f, 16f);
                c.FillRoundedRect(chip, 8f, sess.IsActive ? _palette.NotchAccentSoftFill : RgbaColor.FromArgb(20, 255, 255, 255));
                c.DrawText(sess.AppName, chip, sess.IsActive ? _palette.NotchAccent : _palette.NotchTextMuted, 9.5f, TextFontRole.Primary, TextWeight.Medium, centerH: true);
                AddLocalHit($"notch.session.{i}", chip, 8f);
                sx += 60f;
            }
        }

        // Transport buttons (Prev, Play/Pause, Next)
        float tx = body.Right - transportW;
        float ty = body.Top + 14f;
        DrawNotchIconButton(c, "notch.media.prev", new RectF(tx, ty, 30f, 30f), CoveIconPaths.PrevFilled, filled: true);
        DrawNotchIconButton(c, "notch.media.play", new RectF(tx + 36f, ty - 2f, 34f, 34f),
            _mediaSnap.IsPlaying ? CoveIconPaths.PauseFilled : CoveIconPaths.PlayFilled, filled: true, accentBg: true);
        DrawNotchIconButton(c, "notch.media.next", new RectF(tx + 76f, ty, 30f, 30f), CoveIconPaths.NextFilled, filled: true);

        // Interactive seek bar + tabular elapsed/duration
        float seekY = artRect.Bottom + 18f;
        var pos = _mediaSnap.EstimatedPosition;
        var dur = _mediaSnap.Duration;
        float frac = dur > TimeSpan.Zero ? Math.Clamp((float)(pos.TotalSeconds / dur.TotalSeconds), 0f, 1f) : 0f;

        c.DrawText(FormatTime(pos), new RectF(body.Left, seekY - 8f, 40f, 18f), _palette.NotchTextMuted, 10.5f, TextFontRole.Primary, TextWeight.Medium, tabularNumerals: true);
        _seekBarRect = new RectF(body.Left + 44f, seekY - 6f, body.Width - 88f, 14f);
        var track = new RectF(_seekBarRect.Left, seekY - 2f, _seekBarRect.Width, 4f);
        c.FillRoundedRect(track, 2f, RgbaColor.FromArgb(40, 255, 255, 255));
        c.FillRoundedRect(new RectF(track.Left, track.Top, track.Width * frac, track.Height), 2f, _palette.NotchAccent);
        c.FillEllipse(track.Left + track.Width * frac, seekY, 5f, 5f, _palette.NotchTextPrimary);
        AddLocalHit("notch.media.seek", _seekBarRect, 4f);
        c.DrawText(FormatTime(dur), new RectF(body.Right - 40f, seekY - 8f, 40f, 18f), _palette.NotchTextMuted, 10.5f, TextFontRole.Primary, TextWeight.Medium, tabularNumerals: true, rightAlign: true);

        // Synced Lyrics (3-line view)
        if (_lyricsDoc.IsSynced && _lyricsDoc.SyncedLines.Count > 0 && _settingsStore.Current.Notch.EnableSyncedLyrics)
        {
            int idx = _lyricsDoc.FindActiveLineIndex(pos);
            string? prev = idx > 0 ? _lyricsDoc.SyncedLines[idx - 1].Text : null;
            string? cur = idx >= 0 && idx < _lyricsDoc.SyncedLines.Count ? _lyricsDoc.SyncedLines[idx].Text : null;
            string? next = idx >= -1 && (idx + 1) < _lyricsDoc.SyncedLines.Count ? _lyricsDoc.SyncedLines[idx + 1].Text : null;
            float ly = seekY + 18f;
            var lyrBox = new RectF(body.Left, ly, body.Width, MathF.Max(52f, body.Bottom - ly));
            c.FillRoundedRect(lyrBox, 8f, RgbaColor.FromArgb(14, 255, 255, 255));
            if (!string.IsNullOrEmpty(prev))
                c.DrawText(prev, new RectF(lyrBox.Left + 10f, lyrBox.Top + 4f, lyrBox.Width - 20f, 16f), _palette.NotchTextMuted, 10.5f, centerH: true);
            c.DrawText(cur ?? "♪", new RectF(lyrBox.Left + 10f, lyrBox.Top + 20f, lyrBox.Width - 20f, 18f), _palette.NotchTextPrimary, 12f, TextFontRole.Primary, TextWeight.SemiBold, centerH: true);
            if (!string.IsNullOrEmpty(next))
                c.DrawText(next, new RectF(lyrBox.Left + 10f, lyrBox.Top + 38f, lyrBox.Width - 20f, 16f), _palette.NotchTextMuted, 10.5f, centerH: true);
        }
    }

    private void PaintToolsTab(Canvas2D c, RectF body)
    {
        (string Id, string Icon, string Label, bool Highlight)[] tools =
        [
            ("notch.tool.mic", _privacySnap.IsMicMuted ? CoveIconPaths.MicOff : CoveIconPaths.Mic, _privacySnap.IsMicMuted ? "Unmute Mic" : "Mute Mic", _privacySnap.IsMicMuted),
            ("notch.tool.focus", CoveIconPaths.Timer, _focus.IsRunning ? "Focus Active" : "Focus Timer", _focus.IsRunning),
            ("notch.tool.spotlight", CoveIconPaths.Search, "Command", false),
            ("notch.tool.clipboard", CoveIconPaths.Clipboard, "Clipboard", false),
            ("notch.tool.scratchpad", CoveIconPaths.Note, "Scratchpad", false),
            ("notch.tool.ocr", CoveIconPaths.ScanText, "Screen OCR", false),
            ("notch.tool.color", CoveIconPaths.Pipette, "Color Picker", false),
            ("notch.tool.region", CoveIconPaths.Crop, "Region Snap", false)
        ];

        const int cols = 4;
        float gap = 8f;
        float tileW = (body.Width - gap * (cols - 1)) / cols;
        float tileH = (body.Height - gap) * 0.5f;

        for (int i = 0; i < tools.Length; i++)
        {
            int col = i % cols;
            int row = i / cols;
            var r = new RectF(body.Left + col * (tileW + gap), body.Top + row * (tileH + gap), tileW, tileH);
            bool hover = _hoveredId == tools[i].Id;
            RgbaColor fill = tools[i].Highlight ? _palette.NotchAccentSoftFill : RgbaColor.FromArgb(hover ? (byte)32 : (byte)16, 255, 255, 255);
            c.FillRoundedRect(r, 10f, fill);
            c.StrokeRoundedRect(r, 10f, tools[i].Highlight ? _palette.NotchAccent.WithAlpha(110) : RgbaColor.FromArgb(24, 255, 255, 255), 1f);
            c.DrawIcon(tools[i].Icon, r.CenterX - 8f, r.Top + 12f, 16f, tools[i].Highlight ? _palette.NotchAccent : _palette.NotchTextPrimary);
            c.DrawText(tools[i].Label, new RectF(r.Left + 4f, r.Bottom - 20f, r.Width - 8f, 16f), _palette.NotchTextSecondary, 10.5f, TextFontRole.Primary, TextWeight.Medium, centerH: true);
            AddLocalHit(tools[i].Id, r, 10f);
        }
    }

    private void PaintShelfTab(Canvas2D c, RectF body)
    {
        if (_shelfFiles.Count == 0)
        {
            var drop = new RectF(body.Left, body.Top, body.Width, body.Height);
            c.FillRoundedRect(drop, 10f, RgbaColor.FromArgb(14, 255, 255, 255));
            c.StrokeRoundedRect(drop, 10f, RgbaColor.FromArgb(40, 255, 255, 255), 1f);
            c.DrawIcon(CoveIconPaths.Folder, drop.CenterX - 11f, drop.CenterY - 22f, 22f, _palette.NotchAccent);
            c.DrawText("Drop files here to hold them temporarily", new RectF(drop.Left, drop.CenterY + 6f, drop.Width, 18f), _palette.NotchTextSecondary, 12f, TextFontRole.Primary, TextWeight.Medium, centerH: true);
            return;
        }

        float rowY = body.Top;
        int maxRows = Math.Min(3, _shelfFiles.Count);
        for (int i = 0; i < maxRows; i++)
        {
            string path = _shelfFiles[i];
            var row = new RectF(body.Left, rowY, body.Width, 30f);
            bool hover = _hoveredId == $"notch.shelf.open.{i}";
            c.FillRoundedRect(row, 8f, RgbaColor.FromArgb(hover ? (byte)28 : (byte)14, 255, 255, 255));
            c.DrawIcon(Directory.Exists(path) ? CoveIconPaths.Folder : CoveIconPaths.FileDoc, row.Left + 8f, row.CenterY - 7f, 14f, _palette.NotchAccent);
            c.DrawText(Path.GetFileName(path), new RectF(row.Left + 28f, row.Top, row.Width - 62f, row.Height), _palette.NotchTextPrimary, 11.5f, TextFontRole.Primary, TextWeight.Medium);
            AddLocalHit($"notch.shelf.open.{i}", new RectF(row.Left, row.Top, row.Width - 28f, row.Height), 8f);

            var rm = new RectF(row.Right - 24f, row.CenterY - 10f, 20f, 20f);
            c.DrawIcon(CoveIconPaths.Close, rm.CenterX - 4.5f, rm.CenterY - 4.5f, 9f, _palette.NotchTextMuted);
            AddLocalHit($"notch.shelf.rm.{i}", rm, 6f);
            rowY += 34f;
        }

        // Bottom actions: Zip All, Copy Paths, Clear
        float btnY = body.Bottom - 26f;
        DrawShelfButton(c, "notch.shelf.zip", new RectF(body.Left, btnY, 96f, 26f), "Zip to Desktop", accent: true);
        DrawShelfButton(c, "notch.shelf.copy", new RectF(body.Left + 104f, btnY, 96f, 26f), "Copy Paths", accent: false);
        DrawShelfButton(c, "notch.shelf.clear", new RectF(body.Right - 68f, btnY, 68f, 26f), "Clear", accent: false);
    }

    private void PaintFocusTab(Canvas2D c, RectF body)
    {
        float cx = body.Left + 52f;
        float cy = body.CenterY;
        float total = MathF.Max(1f, (float)_focus.TotalDuration.TotalSeconds);
        float progress = _focus.Phase == FocusPhase.Idle ? 0f : 1f - Math.Clamp((float)_focus.Remaining.TotalSeconds / total, 0f, 1f);
        c.DrawProgressRing(cx, cy, 40f, progress, RgbaColor.FromArgb(36, 255, 255, 255), _palette.NotchAccent, 4.5f);

        string timeStr = $"{(int)_focus.Remaining.TotalMinutes:00}:{_focus.Remaining.Seconds:00}";
        c.DrawText(timeStr, new RectF(cx - 34f, cy - 12f, 68f, 24f), _palette.NotchTextPrimary, 16f, TextFontRole.Display, TextWeight.SemiBold, tabularNumerals: true, centerH: true);

        float rx = body.Left + 116f;
        c.DrawText(_focus.Phase == FocusPhase.Break ? "Break Time" : "Focus Timer", new RectF(rx, body.Top + 4f, body.Right - rx, 20f), _palette.NotchTextPrimary, 14f, TextFontRole.Display, TextWeight.SemiBold);
        c.DrawText($"{_focus.CompletedSessions} completed today", new RectF(rx, body.Top + 26f, body.Right - rx, 16f), _palette.NotchTextMuted, 11f, tabularNumerals: true);

        // 15 / 25 / 50 preset pills
        int[] presets = [15, 25, 50];
        for (int i = 0; i < presets.Length; i++)
        {
            var r = new RectF(rx + i * 58f, body.Top + 52f, 52f, 24f);
            bool active = (int)_focus.FocusDuration.TotalMinutes == presets[i];
            c.FillRoundedRect(r, 12f, active ? _palette.NotchAccentSoftFill : RgbaColor.FromArgb(18, 255, 255, 255));
            c.DrawText($"{presets[i]}m", r, active ? _palette.NotchAccent : _palette.NotchTextSecondary, 11.5f, TextFontRole.Primary, TextWeight.SemiBold, tabularNumerals: true, centerH: true);
            AddLocalHit($"notch.focus.preset.{presets[i]}", r, 12f);
        }

        DrawShelfButton(c, "notch.focus.start", new RectF(rx, body.Bottom - 30f, 108f, 28f), _focus.IsRunning ? "Pause" : "Start Focus", accent: true);
        DrawShelfButton(c, "notch.focus.reset", new RectF(rx + 116f, body.Bottom - 30f, 70f, 28f), "Reset", accent: false);
    }

    private void DrawNotchIconButton(Canvas2D c, string id, RectF rect, string icon, bool filled = false, bool accentBg = false)
    {
        bool hover = _hoveredId == id;
        RgbaColor bg = accentBg
            ? (hover ? _palette.NotchAccent : _palette.NotchAccentSoftFill)
            : RgbaColor.FromArgb(hover ? (byte)38 : (byte)18, 255, 255, 255);
        RgbaColor fg = accentBg && hover ? _palette.NotchAccentForeground : (accentBg ? _palette.NotchAccent : _palette.NotchTextPrimary);
        c.FillRoundedRect(rect, rect.Height * 0.5f, bg);
        c.DrawIcon(icon, rect.CenterX - 6.5f, rect.CenterY - 6.5f, 13f, fg, filled: filled);
        AddLocalHit(id, rect, rect.Height * 0.5f);
    }

    private void DrawShelfButton(Canvas2D c, string id, RectF rect, string label, bool accent)
    {
        bool hover = _hoveredId == id;
        RgbaColor bg = accent
            ? (hover ? _palette.NotchAccent : _palette.NotchAccentSoftFill)
            : RgbaColor.FromArgb(hover ? (byte)36 : (byte)18, 255, 255, 255);
        RgbaColor fg = accent && hover ? _palette.NotchAccentForeground : (accent ? _palette.NotchAccent : _palette.NotchTextPrimary);
        c.FillRoundedRect(rect, 8f, bg);
        c.DrawText(label, rect, fg, 11.5f, TextFontRole.Primary, TextWeight.SemiBold, centerH: true);
        AddLocalHit(id, rect, 8f);
    }

    private void AddLocalHit(string id, RectF localRect, float radius)
    {
        _localHitNodes.Add(new HitNode(
            id,
            ComposeLayers.CenterCove,
            localRect.Translate(_curX, _curY),
            CornerRadius: radius,
            AllowDragDrop: true,
            Cursor: HitCursor.Hand));
    }

    private void SyncHitNodes()
    {
        _host.HitTree.RemoveByPrefix(HitPrefix);
        if (_isFullscreenHidden || !_settingsStore.Current.IsWidgetEnabled("media-notch"))
        {
            _host.RebuildInputRegion();
            return;
        }

        // Base notch body hit-node (also accepts OLE file drag-drop!)
        _host.HitTree.Add(new HitNode(
            "notch.body",
            ComposeLayers.CenterCove,
            new RectF(_curX, _curY, _curWidth, MathF.Max(_curHeight, 14f)),
            CornerRadius: _curRadius,
            AllowDragDrop: true,
            Cursor: _isExpanded ? HitCursor.Arrow : HitCursor.Hand));

        foreach (var node in _localHitNodes)
            _host.HitTree.Add(node);

        _host.RebuildInputRegion();
    }

    private void SyncLiveTimers()
    {
        bool needEq = !_disposed && !_isFullscreenHidden && !_isExpanded && _mediaSnap.IsPlaying && _activeOsd is null && _activeOtp is null && _activeScreenshot is null;
        if (needEq && !_eqLoopActive)
        {
            _eqLoopActive = true;
            _loop.RequestFrameLoop(StepEqBars);
        }
        else if (!needEq && _eqLoopActive)
        {
            _eqLoopActive = false;
            _loop.CancelFrameLoop(StepEqBars);
        }

        bool need1Hz = !_disposed && !_isFullscreenHidden &&
                       (_focus.IsRunning || (_isExpanded && _activeTab == CoveTab.Media && _mediaSnap.IsPlaying));
        if (need1Hz && _tickTimer == 0)
        {
            _tickTimer = _loop.StartTimer(1000, OnOneSecondTick);
        }
        else if (!need1Hz && _tickTimer != 0)
        {
            _loop.StopTimer(ref _tickTimer);
        }
    }

    private double _eqAccum;
    private bool StepEqBars(double dt)
    {
        if (!_eqLoopActive || _disposed) return false;
        _eqAccum += dt;
        for (int i = 0; i < _eqPhase.Length; i++)
            _eqPhase[i] += _eqSpeed[i] * dt;

        // Repaint compact EQ strip at ~15fps (ultra-light WARP strip) only while music is actively playing
        if (_eqAccum >= 0.066)
        {
            _eqAccum = 0;
            RepaintContent();
        }
        return true;
    }

    private void OnOneSecondTick()
    {
        if (_focus.IsRunning)
            _focus.Tick(TimeSpan.FromSeconds(1));
        RepaintContent();
    }

    private void RefreshUpcomingCalendar()
    {
        if (!_settingsStore.Current.Calendar.ShowNextEventInNotch)
        {
            _upcomingEvent = null;
            return;
        }
        int lead = Math.Clamp(_settingsStore.Current.Calendar.NextEventLeadMinutes, 5, 120);
        var next = _calendar.GetNextUpcomingEvent(DateTimeOffset.Now, TimeSpan.FromMinutes(lead));
        if (next?.Id != _upcomingEvent?.Id)
        {
            _upcomingEvent = next;
            SyncLayout(animate: true);
        }
    }

    private void FetchLyricsIfNeeded(MediaSnapshot snap)
    {
        if (!_settingsStore.Current.Notch.EnableSyncedLyrics || !snap.HasSession || string.IsNullOrWhiteSpace(snap.Title))
        {
            _lyricsDoc = LyricsDocument.NotFound;
            _lyricsTrackKey = string.Empty;
            return;
        }

        string key = $"{snap.Title}|{snap.Artist}";
        if (string.Equals(key, _lyricsTrackKey, StringComparison.OrdinalIgnoreCase))
            return;

        _lyricsTrackKey = key;
        _lyricsDoc = LyricsDocument.NotFound;
        _lyricsCts?.Cancel();
        _lyricsCts?.Dispose();
        var cts = new CancellationTokenSource();
        _lyricsCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                var doc = await _lyrics.GetLyricsAsync(snap.Title, snap.Artist, snap.Album, snap.Duration, cts.Token).ConfigureAwait(false);
                if (!cts.IsCancellationRequested && string.Equals(_lyricsTrackKey, key, StringComparison.OrdinalIgnoreCase))
                {
                    _lyricsDoc = doc;
                    _loop.Post(() => { if (_isExpanded && _activeTab == CoveTab.Media) SyncLayout(animate: true); });
                }
            }
            catch { }
        }, cts.Token);
    }

    private async Task RefreshMediaSessionsAsync()
    {
        try
        {
            var list = await _media.GetSessionsAsync().ConfigureAwait(false);
            _loop.Post(() =>
            {
                _sessions = list;
                if (_isExpanded && _activeTab == CoveTab.Media)
                    RepaintContent();
            });
        }
        catch { }
    }

    private static string FormatTime(TimeSpan ts) =>
        ts <= TimeSpan.Zero ? "0:00" : $"{(int)ts.TotalMinutes}:{ts.Seconds:00}";

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _eqLoopActive = false;
        _loop.CancelFrameLoop(StepEqBars);
        _loop.StopTimer(ref _hoverOpenTimer);
        _loop.StopTimer(ref _hoverCloseTimer);
        _loop.StopTimer(ref _osdTimer);
        _loop.StopTimer(ref _otpTimer);
        _loop.StopTimer(ref _screenshotTimer);
        _loop.StopTimer(ref _tickTimer);
        _loop.StopTimer(ref _calendarTimer);
        _lyricsCts?.Cancel();
        _lyricsCts?.Dispose();

        _host.FileDragOver -= OnFileDragOver;
        _host.FilesDropped -= OnFilesDropped;
        _media.MediaChanged -= OnMediaChanged;
        _privacy.StatusChanged -= OnPrivacyChanged;
        _osd.Notified -= OnOsdNotified;
        _otpService.ActiveOtpChanged -= OnOtpChanged;
        _screenshotBus.ScreenshotLanded -= OnScreenshotLanded;
        _focus.StateChanged -= OnFocusStateChanged;
        _focus.PhaseCompleted -= OnFocusPhaseCompleted;
        _calendar.Changed -= OnCalendarChanged;

        _host.HitTree.RemoveByPrefix(HitPrefix);
        _surface.Dispose();
        _glass.Dispose();
    }
}
