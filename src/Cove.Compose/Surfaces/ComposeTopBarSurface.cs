using System.Numerics;
using Cove.Compose.Host;
using Cove.Compose.Interop;
using Cove.Compose.Primitives;
using Cove.Compose.Rendering;
using Cove.Core.Clock;
using Cove.Core.Compose;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.Core.Icons;
using Cove.Core.Theme;
using Windows.UI.Composition;

namespace Cove.Compose.Surfaces;

/// <summary>
/// Composition-native Primary Top Bar supporting FloatingIslands, FrostedRail, and BareTransparent
/// styles with zero WPF, zero redirection bitmaps, granular dirty-topic repainting, tabular numerals,
/// hover pills without neighbor jitter, and crisp CoveIcons vectors.
/// </summary>
public sealed class ComposeTopBarSurface : IDisposable
{
    public const string HitPrefix = "topbar.";

    private readonly ComposeAppLoop _loop;
    private readonly MonitorHost _host;
    private readonly ISettingsStore _settingsStore;
    private readonly IForegroundWindowService _foreground;
    private readonly IWorkspaceService _workspaces;
    private readonly IAudioMixerService _audio;
    private readonly IAudioOutputDeviceService _audioDevices;
    private readonly IPrivacyMonitorService _privacy;
    private readonly ISystemStatusService _systemStatus;
    private readonly ICaffeineService _caffeine;
    private readonly ISystemTrayHostService _trayHost;
    private readonly ISystemTelemetryService _telemetry;
    private readonly IAiUsageService _aiUsage;
    private readonly IOsdBus _osd;

    private readonly GlassSurfaceNode _railGlass;
    private readonly GlassSurfaceNode _leftIslandGlass;
    private readonly GlassSurfaceNode _rightIslandGlass;
    private readonly PaintedSurface _leftSurface;
    private readonly PaintedSurface _rightSurface;
    private readonly SpriteVisual _railBottomLine;
    private readonly CompositionColorBrush _railBottomLineBrush;

    private readonly List<BarItemRect> _leftItems = new(16);
    private readonly List<BarItemRect> _rightItems = new(16);
    private readonly Dictionary<string, RectF> _anchorMap = new(StringComparer.OrdinalIgnoreCase);

    private CoveThemePalette _palette;
    private string _clockText = string.Empty;
    private string _telemetryText = "CPU —";
    private nuint _clockTimer;
    private nuint _telemetryTimer;
    private int _telemetryInFlight;
    private string? _hoveredItemId;
    private bool _isFullscreenHidden;
    private bool _disposed;

    private float _barHeightDip = 30f;
    private float _topMarginDip;
    private float _edgePadDip = 8f;
    private float _islandRadiusDip = 12f;
    private float _leftWidthDip = 160f;
    private float _rightWidthDip = 220f;
    private TopBarVisualStyle _style = TopBarVisualStyle.FrostedRail;

    public float ReservedHeightDip =>
        _style == TopBarVisualStyle.FloatingIslands ? _barHeightDip + _topMarginDip + 2f : _barHeightDip;

    public float BottomEdgeDip =>
        _style == TopBarVisualStyle.FloatingIslands ? _topMarginDip + _barHeightDip : _barHeightDip;

    public event Action<string, RectF>? WidgetActivated;
    public event Action<string, RectF>? WidgetContextMenuRequested;

    private readonly record struct BarItemRect(string Id, RectF LocalRect, bool AllowWheel, object? Tag = null);

    public ComposeTopBarSurface(
        ComposeAppLoop loop,
        MonitorHost host,
        ISettingsStore settingsStore,
        IForegroundWindowService foreground,
        IWorkspaceService workspaces,
        IAudioMixerService audio,
        IAudioOutputDeviceService audioDevices,
        IPrivacyMonitorService privacy,
        ISystemStatusService systemStatus,
        ICaffeineService caffeine,
        ISystemTrayHostService trayHost,
        ISystemTelemetryService telemetry,
        IAiUsageService aiUsage,
        IOsdBus osd,
        CoveThemePalette initialPalette)
    {
        _loop = loop;
        _host = host;
        _settingsStore = settingsStore;
        _foreground = foreground;
        _workspaces = workspaces;
        _audio = audio;
        _audioDevices = audioDevices;
        _privacy = privacy;
        _systemStatus = systemStatus;
        _caffeine = caffeine;
        _trayHost = trayHost;
        _telemetry = telemetry;
        _aiUsage = aiUsage;
        _osd = osd;
        _palette = initialPalette;

        var layer = _host.GetLayer(ComposeLayers.TopBar);

        _railGlass = new GlassSurfaceNode(_loop.Graphics, GlassBackdropMode.HostAcrylic, withMicroGrain: false, dpiScale: _host.DpiScale);
        _railGlass.SetChromeVisibility(showShadow: false, showRim: false, showTopCatch: false, showBackdrop: true);

        _railBottomLineBrush = _loop.Compositor.CreateColorBrush(_palette.SpecularBottomLine.ToWinUiColor());
        _railBottomLine = _loop.Compositor.CreateSpriteVisual();
        _railBottomLine.Brush = _railBottomLineBrush;

        _leftIslandGlass = new GlassSurfaceNode(_loop.Graphics, GlassBackdropMode.HostAcrylic, withMicroGrain: true, dpiScale: _host.DpiScale);
        _rightIslandGlass = new GlassSurfaceNode(_loop.Graphics, GlassBackdropMode.HostAcrylic, withMicroGrain: true, dpiScale: _host.DpiScale);

        _leftSurface = new PaintedSurface(_loop.Graphics, 200, 32, _host.DpiScale);
        _rightSurface = new PaintedSurface(_loop.Graphics, 240, 32, _host.DpiScale);

        _leftIslandGlass.ContentContainer.Children.InsertAtTop(_leftSurface.Visual);
        _rightIslandGlass.ContentContainer.Children.InsertAtTop(_rightSurface.Visual);

        layer.Children.InsertAtTop(_railGlass.RootVisual);
        layer.Children.InsertAtTop(_railBottomLine);
        layer.Children.InsertAtTop(_leftIslandGlass.RootVisual);
        layer.Children.InsertAtTop(_rightIslandGlass.RootVisual);

        SubscribeEvents();
        UpdateClockTextAndSchedule();
        SyncTelemetryPolling();
        ApplyTheme(_palette);
        ApplySettingsAndLayout();
    }

    private void SubscribeEvents()
    {
        _foreground.ForegroundChanged += OnForegroundChanged;
        _workspaces.WorkspaceChanged += OnWorkspacesChanged;
        _audio.AudioStateChanged += OnAudioChanged;
        _privacy.StatusChanged += OnPrivacyChanged;
        _systemStatus.StatusChanged += OnSystemStatusChanged;
        _caffeine.StateChanged += OnCaffeineChanged;
        _trayHost.IconsChanged += OnTrayChanged;
        _aiUsage.Updated += OnAiUsageChanged;
    }

    private void OnForegroundChanged(object? s, ActiveAppSnapshot snap)
    {
        if (!string.IsNullOrWhiteSpace(snap.ExecutablePath) || snap.WindowHandle != 0)
        {
            _ = _loop.Graphics.IconCache.GetOrLoadAsync(snap.ExecutablePath, snap.WindowHandle, 28)
                .ContinueWith(_ => _loop.MarkDirty(DirtyTopics.ActiveApp), TaskScheduler.Default);
        }
        _loop.MarkDirty(DirtyTopics.ActiveApp);
    }

    private void OnWorkspacesChanged(object? s, WorkspaceSnapshot snap) => _loop.MarkDirty(DirtyTopics.Workspaces);
    private void OnAudioChanged(object? s, EventArgs e) => _loop.MarkDirty(DirtyTopics.Audio);
    private void OnPrivacyChanged(object? s, PrivacyStatusSnapshot snap) => _loop.MarkDirty(DirtyTopics.Audio | DirtyTopics.Privacy);
    private void OnSystemStatusChanged(object? s, SystemToggleSnapshot snap) => _loop.MarkDirty(DirtyTopics.Battery | DirtyTopics.Audio);
    private void OnCaffeineChanged(object? s, EventArgs e) => _loop.MarkDirty(DirtyTopics.Battery);
    private void OnTrayChanged(object? s, EventArgs e) => _loop.MarkDirty(DirtyTopics.Tray);
    private void OnAiUsageChanged(object? s, EventArgs e) => _loop.MarkDirty(DirtyTopics.AiUsage);

    public void ApplyTheme(CoveThemePalette palette)
    {
        _palette = palette;
        _railGlass.ApplyTheme(palette, customTint: palette.GlassTopBarFill, blurAmount: 24f);
        _leftIslandGlass.ApplyTheme(palette, customTint: palette.GlassCapsuleFill, blurAmount: 24f);
        _rightIslandGlass.ApplyTheme(palette, customTint: palette.GlassCapsuleFill, blurAmount: 24f);
        _railBottomLineBrush.Color = palette.SpecularBottomLine.ToWinUiColor();
        RepaintBoth();
    }

    public void SetDpiScale(float dpiScale)
    {
        _railGlass.SetDpiScale(dpiScale);
        _leftIslandGlass.SetDpiScale(dpiScale);
        _rightIslandGlass.SetDpiScale(dpiScale);
        ApplySettingsAndLayout();
    }

    public void SetFullscreenHidden(bool hidden)
    {
        _isFullscreenHidden = hidden && _settingsStore.Current.TopBar.HideOnFullscreen;
        bool visible = !_isFullscreenHidden;
        _railGlass.SetVisible(visible && _style == TopBarVisualStyle.FrostedRail);
        _railBottomLine.IsVisible = visible && _style == TopBarVisualStyle.FrostedRail;
        _leftIslandGlass.SetVisible(visible);
        _rightIslandGlass.SetVisible(visible);
        SyncHitNodes();
    }

    public void ApplySettingsAndLayout()
    {
        if (_disposed) return;
        var bar = _settingsStore.Current.TopBar;
        _style = bar.Style;
        _barHeightDip = Math.Clamp(bar.HeightPx, 26, 48);
        _edgePadDip = Math.Clamp(bar.HorizontalPaddingPx, 2, 24);
        _topMarginDip = _style == TopBarVisualStyle.FloatingIslands ? Math.Clamp(bar.TopMarginPx, 2, 12) : 0f;
        _islandRadiusDip = Math.Clamp(bar.IslandCornerRadiusPx, 6, 18);

        bool visible = !_isFullscreenHidden;
        bool isIslands = _style == TopBarVisualStyle.FloatingIslands;
        bool isRail = _style == TopBarVisualStyle.FrostedRail;

        _railGlass.SetVisible(visible && isRail);
        _railGlass.SnapBoundsDip(0, 0, _host.WidthDip, _barHeightDip, 0);

        _railBottomLine.IsVisible = visible && isRail;
        _railBottomLine.Offset = new Vector3(0, MathF.Round(_barHeightDip * _host.DpiScale) - 1f, 0);
        _railBottomLine.Size = new Vector2(_host.Monitor.BoundsPx.Width, 1f);

        _leftIslandGlass.SetChromeVisibility(showShadow: isIslands, showRim: isIslands, showTopCatch: isIslands, showBackdrop: isIslands);
        _rightIslandGlass.SetChromeVisibility(showShadow: isIslands, showRim: isIslands, showTopCatch: isIslands, showBackdrop: isIslands);
        _leftIslandGlass.SetVisible(visible);
        _rightIslandGlass.SetVisible(visible);

        SyncTelemetryPolling();
        UpdateClockTextAndSchedule();
        RepaintBoth();
    }

    public void HandleDirty(DirtyTopics dirty)
    {
        if (_disposed) return;
        if ((dirty & (DirtyTopics.Theme | DirtyTopics.Layout)) != 0)
        {
            ApplySettingsAndLayout();
            return;
        }

        bool leftDirty = (dirty & (DirtyTopics.ActiveApp | DirtyTopics.Workspaces)) != 0;
        bool rightDirty = (dirty & (DirtyTopics.Clock | DirtyTopics.Audio | DirtyTopics.Battery | DirtyTopics.Tray | DirtyTopics.Telemetry | DirtyTopics.AiUsage)) != 0;

        if (leftDirty) RepaintLeft();
        if (rightDirty) RepaintRight();
        if (leftDirty || rightDirty) SyncHitNodes();
    }

    public bool HandleHover(HoverTransition transition)
    {
        string? next = transition.Current?.Id is { } id && id.StartsWith(HitPrefix, StringComparison.Ordinal) ? id : null;
        if (string.Equals(_hoveredItemId, next, StringComparison.Ordinal))
            return false;

        string? prev = _hoveredItemId;
        _hoveredItemId = next;
        bool leftAffected = (prev?.StartsWith("topbar.left.", StringComparison.Ordinal) == true) ||
                            (next?.StartsWith("topbar.left.", StringComparison.Ordinal) == true);
        bool rightAffected = (prev?.StartsWith("topbar.right.", StringComparison.Ordinal) == true) ||
                             (next?.StartsWith("topbar.right.", StringComparison.Ordinal) == true);
        if (leftAffected) RepaintLeft();
        if (rightAffected) RepaintRight();
        return leftAffected || rightAffected;
    }

    public bool HandlePointerDown(PointerEvent e)
    {
        if (e.Target is null || !e.Target.Id.StartsWith(HitPrefix, StringComparison.Ordinal))
            return false;

        string id = e.Target.Id;
        var anchor = _anchorMap.TryGetValue(id, out var rect) ? rect : e.Target.Bounds;

        // Workspace pills
        if (id.StartsWith("topbar.left.ws.", StringComparison.Ordinal) &&
            int.TryParse(id.AsSpan("topbar.left.ws.".Length), out int wsIdx))
        {
            if (e.Button == PointerButton.Left)
                _workspaces.SwitchToWorkspace(wsIdx);
            else if (e.Button == PointerButton.Right)
                WidgetContextMenuRequested?.Invoke("workspaces", anchor);
            return true;
        }

        // Pinned system tray icons
        if (id.StartsWith("topbar.right.traypin.", StringComparison.Ordinal) &&
            e.Target.Tag is HostedTrayIcon trayIcon)
        {
            int sx = _host.Monitor.BoundsPx.Left + (int)MathF.Round(e.XDip * _host.DpiScale);
            int sy = _host.Monitor.BoundsPx.Top + (int)MathF.Round(e.YDip * _host.DpiScale);
            _trayHost.SendClick(trayIcon, rightClick: e.Button == PointerButton.Right, doubleClick: e.IsDoubleClick, sx, sy);
            return true;
        }

        // Audio quick actions (middle-click mute, right-click cycle output)
        if (id == "topbar.right.audio")
        {
            if (e.Button == PointerButton.Middle)
            {
                _audio.ToggleMasterMute();
                _loop.MarkDirty(DirtyTopics.Audio);
                return true;
            }
            if (e.Button == PointerButton.Right)
            {
                CycleAudioOutputDevice();
                return true;
            }
        }

        if (e.Button == PointerButton.Left)
        {
            string widgetKey = id switch
            {
                "topbar.left.menu" => "system-menu",
                "topbar.left.app" => "active-app",
                "topbar.right.ai" => "ai-usage",
                "topbar.right.telemetry" => "telemetry",
                "topbar.right.tray" => "system-tray",
                "topbar.right.audio" => "audio-quick",
                "topbar.right.battery" => "battery-status",
                "topbar.right.cc" => "control-center",
                "topbar.right.clock" => "clock-calendar",
                _ => string.Empty
            };
            if (!string.IsNullOrEmpty(widgetKey))
            {
                WidgetActivated?.Invoke(widgetKey, anchor);
                return true;
            }
        }

        return false;
    }

    public bool HandleWheel(WheelEvent e)
    {
        if (e.Target is null || !e.Target.Id.StartsWith(HitPrefix, StringComparison.Ordinal))
            return false;

        if (e.Target.Id.StartsWith("topbar.left.ws.", StringComparison.Ordinal))
        {
            _workspaces.SwitchRelative(e.Delta > 0 ? -1 : 1);
            return true;
        }

        if (e.Target.Id == "topbar.right.audio")
        {
            _audio.AdjustMasterVolume(e.Delta > 0 ? 0.04f : -0.04f);
            _loop.MarkDirty(DirtyTopics.Audio);
            return true;
        }

        return false;
    }

    public RectF GetTriggerAnchorDip(string widgetKey)
    {
        string id = widgetKey switch
        {
            "system-menu" => "topbar.left.menu",
            "active-app" => "topbar.left.app",
            "ai-usage" => "topbar.right.ai",
            "telemetry" => "topbar.right.telemetry",
            "system-tray" => "topbar.right.tray",
            "audio-quick" => "topbar.right.audio",
            "battery-status" => "topbar.right.battery",
            "control-center" => "topbar.right.cc",
            "clock-calendar" => "topbar.right.clock",
            _ => string.Empty
        };
        if (_anchorMap.TryGetValue(id, out var rect))
            return rect;
        return new RectF(_host.WidthDip - 160, _topMarginDip, 140, _barHeightDip);
    }

    private void CycleAudioOutputDevice()
    {
        try
        {
            var devices = _audioDevices.GetOutputDevices();
            if (devices.Count < 2) return;
            int idx = 0;
            for (int i = 0; i < devices.Count; i++)
            {
                if (devices[i].IsDefault) { idx = i; break; }
            }
            var next = devices[(idx + 1) % devices.Count];
            if (_audioDevices.SetDefaultOutputDevice(next.Id))
                _osd.Publish(new OsdNotification(OsdKind.Volume, "\uE767", next.FriendlyName, DurationMs: 1400));
        }
        catch { }
    }

    private void RepaintBoth()
    {
        RepaintLeft();
        RepaintRight();
        SyncHitNodes();
    }

    private void RepaintLeft()
    {
        var cur = _settingsStore.Current;
        float h = _style == TopBarVisualStyle.FloatingIslands ? _barHeightDip - 2f : _barHeightDip;
        float pillH = MathF.Min(24f, h - 2f);
        float pillY = (h - pillH) * 0.5f;
        float padX = _style == TopBarVisualStyle.FloatingIslands ? 6f : 2f;

        _leftItems.Clear();

        // Measure dynamic widths cleanly
        var appSnap = _foreground.Current;
        string appLabel = string.IsNullOrWhiteSpace(appSnap.AppName) ? "Desktop" : appSnap.AppName;
        var wsSnap = _workspaces.GetSnapshot();
        var visibleWs = wsSnap.Workspaces.Where(w => w.IsActive || w.IsOccupied).ToList();
        if (visibleWs.Count == 0)
            visibleWs.Add(new WorkspaceInfo(wsSnap.ActiveWorkspace, wsSnap.ActiveWorkspace.ToString(), true, false, false, 0));

        // First compute layout widths using a fast measurement pass
        float x = padX;
        RectF menuRect = default;
        if (cur.IsWidgetEnabled("system-menu"))
        {
            menuRect = new RectF(x, pillY, 30f, pillH);
            _leftItems.Add(new BarItemRect("topbar.left.menu", menuRect, false));
            x += 32f;
        }

        RectF appRect = default;
        DecodedBitmap? appIcon = null;
        if (cur.IsWidgetEnabled("active-app"))
        {
            _loop.Graphics.IconCache.TryGet(appSnap.ExecutablePath, appSnap.WindowHandle, 28, out appIcon);
            float estTextW = MathF.Min(164f, MathF.Max(28f, appLabel.Length * 7.2f));
            float w = 16f + (appIcon is not null ? 20f : 0f) + estTextW + (appSnap.IsAlwaysOnTop ? 16f : 0f);
            appRect = new RectF(x, pillY, w, pillH);
            _leftItems.Add(new BarItemRect("topbar.left.app", appRect, false));
            x += w + 2f;
        }

        float wsSepX = -1f;
        var wsRects = new List<(WorkspaceInfo Info, RectF Rect)>(visibleWs.Count);
        if (cur.IsWidgetEnabled("workspaces") && cur.Workspaces.Enabled)
        {
            wsSepX = x + 3f;
            x += 10f;
            foreach (var ws in visibleWs)
            {
                string label = string.IsNullOrWhiteSpace(ws.Label) ? ws.Index.ToString() : ws.Label;
                float w = MathF.Max(22f, label.Length * 7f + 14f + (ws.IsAutoTiling ? 14f : 0f));
                var r = new RectF(x, pillY, w, pillH);
                wsRects.Add((ws, r));
                _leftItems.Add(new BarItemRect($"topbar.left.ws.{ws.Index}", r, AllowWheel: true));
                x += w + 3f;
            }
        }

        _leftWidthDip = MathF.Max(40f, x + padX);
        float radius = _style == TopBarVisualStyle.FloatingIslands ? _islandRadiusDip : 0f;
        float yTop = _style == TopBarVisualStyle.FloatingIslands ? _topMarginDip + 1f : 0f;
        _leftIslandGlass.SnapBoundsDip(_edgePadDip, yTop, _leftWidthDip, h, radius);

        bool bareShadow = _style == TopBarVisualStyle.BareTransparent;
        _leftSurface.Paint(_leftWidthDip, h, _host.DpiScale, (c, w, bh) =>
        {
            c.Clear();

            // 1. System Menu (CoveMark)
            if (!menuRect.IsEmpty)
            {
                DrawPillHover(c, menuRect, "topbar.left.menu");
                c.DrawIcon(CoveIconPaths.CoveMark, menuRect.CenterX - 7f, menuRect.CenterY - 7f, 14f, _palette.TextPrimary, strokeWidth24: 1.75f);
            }

            // 2. Active App
            if (!appRect.IsEmpty)
            {
                DrawPillHover(c, appRect, "topbar.left.app");
                float ix = appRect.Left + 8f;
                if (appIcon is not null)
                {
                    c.DrawBitmap(appIcon, new RectF(ix, appRect.CenterY - 7f, 14f, 14f), cornerRadius: 3f);
                    ix += 20f;
                }
                float textW = appRect.Right - ix - 8f - (appSnap.IsAlwaysOnTop ? 15f : 0f);
                var textRect = new RectF(ix, appRect.Top, MathF.Max(16f, textW), appRect.Height);
                if (bareShadow)
                    c.DrawText(appLabel, textRect.Translate(0, 1f), RgbaColor.FromArgb(110, 0, 0, 0), 12f, TextFontRole.Primary, TextWeight.SemiBold);
                c.DrawText(appLabel, textRect, _palette.TextPrimary, 12f, TextFontRole.Primary, TextWeight.SemiBold);
                if (appSnap.IsAlwaysOnTop)
                    c.DrawIcon(CoveIconPaths.Pin, appRect.Right - 18f, appRect.CenterY - 5.5f, 11f, _palette.Accent);
            }

            // 3. Workspaces divider + pills
            if (wsSepX > 0)
                c.FillRect(new RectF(wsSepX, (bh - 12f) * 0.5f, 1f, 12f), _palette.Divider);

            foreach (var (ws, r) in wsRects)
            {
                string wsId = $"topbar.left.ws.{ws.Index}";
                if (ws.IsActive)
                {
                    c.FillRoundedRect(r, 6f, _palette.AccentSoftFill);
                    c.StrokeRoundedRect(r, 6f, _palette.AccentBorder, 1f);
                }
                else
                {
                    DrawPillHover(c, r, wsId);
                }

                string label = string.IsNullOrWhiteSpace(ws.Label) ? ws.Index.ToString() : ws.Label;
                var fg = ws.IsActive ? _palette.TextPrimary : _palette.TextSecondary;
                var tr = ws.IsAutoTiling ? new RectF(r.Left + 5f, r.Top, r.Width - 18f, r.Height) : r;
                c.DrawText(label, tr, fg, 11f, TextFontRole.Primary, ws.IsActive ? TextWeight.SemiBold : TextWeight.Medium, tabularNumerals: true, centerH: !ws.IsAutoTiling);
                if (ws.IsAutoTiling)
                    c.DrawIcon(CoveIconPaths.LayoutGrid, r.Right - 14f, r.CenterY - 5f, 10f, _palette.Accent);
            }
        });
    }

    private void RepaintRight()
    {
        var cur = _settingsStore.Current;
        float h = _style == TopBarVisualStyle.FloatingIslands ? _barHeightDip - 2f : _barHeightDip;
        float pillH = MathF.Min(24f, h - 2f);
        float pillY = (h - pillH) * 0.5f;
        float padX = _style == TopBarVisualStyle.FloatingIslands ? 6f : 2f;

        _rightItems.Clear();

        float x = padX;

        // 1. Opt-in AI Usage rings
        RectF aiRect = default;
        var aiPlans = (cur.AiUsage.Enabled || (cur.EnabledWidgets.TryGetValue("ai-usage", out bool ae) && ae))
            ? _aiUsage.Accounts
            : Array.Empty<AiUsageAccount>();
        if (aiPlans.Count > 0)
        {
            float w = 14f + aiPlans.Count * 16f;
            aiRect = new RectF(x, pillY, w, pillH);
            _rightItems.Add(new BarItemRect("topbar.right.ai", aiRect, false));
            x += w + 2f;
        }

        // 2. Opt-in Live Telemetry
        RectF telRect = default;
        bool showTel = cur.TopBar.ShowLiveTelemetry || (cur.EnabledWidgets.TryGetValue("telemetry", out bool te) && te);
        if (showTel)
        {
            float w = 26f + MathF.Max(46f, _telemetryText.Length * 6.5f);
            telRect = new RectF(x, pillY, w, pillH);
            _rightItems.Add(new BarItemRect("topbar.right.telemetry", telRect, false));
            x += w + 2f;
        }

        // 3. System Tray overflow + pinned icons
        RectF trayChevronRect = default;
        var pinnedTrayList = new List<(HostedTrayIcon Icon, RectF Rect, DecodedBitmap? Bmp)>();
        if (cur.TopBar.EnableSystemTrayHost && cur.IsWidgetEnabled("system-tray"))
        {
            var allTray = _trayHost.GetIcons();
            if (allTray.Count > 0)
            {
                var pinnedSet = new HashSet<string>(cur.TopBar.PinnedTrayIcons, StringComparer.OrdinalIgnoreCase);
                bool hasUnpinned = false;
                var pinnedIcons = new List<HostedTrayIcon>();
                foreach (var t in allTray)
                {
                    if (pinnedSet.Contains(t.Key)) pinnedIcons.Add(t);
                    else hasUnpinned = true;
                }

                if (hasUnpinned)
                {
                    trayChevronRect = new RectF(x, pillY, 24f, pillH);
                    _rightItems.Add(new BarItemRect("topbar.right.tray", trayChevronRect, false));
                    x += 26f;
                }

                for (int i = 0; i < pinnedIcons.Count; i++)
                {
                    var ti = pinnedIcons[i];
                    var r = new RectF(x, pillY, 24f, pillH);
                    var bmp = ti.IconPngBytes is not null ? _loop.Graphics.IconCache.DecodeBytes(ti.IconPngBytes, 24) : null;
                    pinnedTrayList.Add((ti, r, bmp));
                    _rightItems.Add(new BarItemRect($"topbar.right.traypin.{i}", r, false, Tag: ti));
                    x += 25f;
                }
            }
        }

        // 4. Audio icon + active mic dot
        RectF audioRect = default;
        bool micActive = _privacy.Current.IsMicInUse;
        if (cur.IsWidgetEnabled("audio-quick"))
        {
            float w = micActive ? 34f : 28f;
            audioRect = new RectF(x, pillY, w, pillH);
            _rightItems.Add(new BarItemRect("topbar.right.audio", audioRect, AllowWheel: true));
            x += w + 2f;
        }

        // 5. Battery (auto-hidden on desktops without battery)
        RectF batteryRect = default;
        var sys = _systemStatus.Current;
        if (cur.IsWidgetEnabled("battery-status") && sys.BatteryPresent)
        {
            float w = cur.TopBar.ShowBatteryPercent ? 70f : 38f;
            batteryRect = new RectF(x, pillY, w, pillH);
            _rightItems.Add(new BarItemRect("topbar.right.battery", batteryRect, false));
            x += w + 2f;
        }

        // 6. Control Center cluster (Caffeine + Wi-Fi + ControlCenter glyph)
        RectF ccRect = default;
        bool caffOn = _caffeine.IsActive;
        if (cur.IsWidgetEnabled("control-center"))
        {
            float w = 16f + (caffOn ? 21f : 0f) + 21f + 14f;
            ccRect = new RectF(x, pillY, w, pillH);
            _rightItems.Add(new BarItemRect("topbar.right.cc", ccRect, false));
            x += w + 2f;
        }

        // 7. Clock & Calendar (tabular numerals)
        RectF clockRect = default;
        if (cur.IsWidgetEnabled("clock-calendar"))
        {
            float textW = MathF.Max(78f, _clockText.Length * 7.05f + 16f);
            clockRect = new RectF(x, pillY, textW, pillH);
            _rightItems.Add(new BarItemRect("topbar.right.clock", clockRect, false));
            x += textW;
        }

        _rightWidthDip = MathF.Max(60f, x + padX);
        float rightX = _host.WidthDip - _edgePadDip - _rightWidthDip;
        float radius = _style == TopBarVisualStyle.FloatingIslands ? _islandRadiusDip : 0f;
        float yTop = _style == TopBarVisualStyle.FloatingIslands ? _topMarginDip + 1f : 0f;
        _rightIslandGlass.SnapBoundsDip(rightX, yTop, _rightWidthDip, h, radius);

        bool bareShadow = _style == TopBarVisualStyle.BareTransparent;
        _rightSurface.Paint(_rightWidthDip, h, _host.DpiScale, (c, w, bh) =>
        {
            c.Clear();

            // 1. AI Usage rings
            if (!aiRect.IsEmpty)
            {
                DrawPillHover(c, aiRect, "topbar.right.ai");
                float rx = aiRect.Left + 14f;
                foreach (var plan in aiPlans)
                {
                    double remPct = plan.LowestRemainingPercent;
                    float frac = Math.Clamp((float)(cur.AiUsage.ShowUsedInsteadOfRemaining ? (100.0 - remPct) : remPct) / 100f, 0f, 1f);
                    RgbaColor ringCol = remPct < 10 ? _palette.StateDanger
                        : remPct < 25 ? _palette.StateWarning
                        : _palette.TextSecondary;
                    c.DrawProgressRing(rx, aiRect.CenterY, 5.5f, frac, _palette.Divider, ringCol, 1.8f);
                    rx += 16f;
                }
            }

            // 2. Live Telemetry
            if (!telRect.IsEmpty)
            {
                DrawPillHover(c, telRect, "topbar.right.telemetry");
                c.DrawIcon(CoveIconPaths.Cpu, telRect.Left + 7f, telRect.CenterY - 6f, 12f, _palette.TextSecondary);
                c.DrawText(_telemetryText, new RectF(telRect.Left + 23f, telRect.Top, telRect.Width - 28f, telRect.Height),
                    _palette.TextSecondary, 11.5f, TextFontRole.Primary, TextWeight.Medium, tabularNumerals: true);
            }

            // 3. System Tray overflow & pinned icons
            if (!trayChevronRect.IsEmpty)
            {
                DrawPillHover(c, trayChevronRect, "topbar.right.tray");
                c.DrawIcon(CoveIconPaths.ChevronUp, trayChevronRect.CenterX - 5.5f, trayChevronRect.CenterY - 5.5f, 11f, _palette.TextSecondary);
            }
            for (int i = 0; i < pinnedTrayList.Count; i++)
            {
                var (_, r, bmp) = pinnedTrayList[i];
                DrawPillHover(c, r, $"topbar.right.traypin.{i}");
                if (bmp is not null)
                    c.DrawBitmap(bmp, new RectF(r.CenterX - 7.5f, r.CenterY - 7.5f, 15f, 15f), cornerRadius: 2f);
                else
                    c.DrawIcon(CoveIconPaths.Sparkles, r.CenterX - 6f, r.CenterY - 6f, 12f, _palette.TextSecondary);
            }

            // 4. Audio icon + active mic dot
            if (!audioRect.IsEmpty)
            {
                DrawPillHover(c, audioRect, "topbar.right.audio");
                float vol = _audio.MasterVolume;
                bool muted = _audio.IsMasterMuted || vol <= 0.005f;
                string icon = muted ? CoveIconPaths.SpeakerMute : (vol < 0.45f ? CoveIconPaths.SpeakerLow : CoveIconPaths.SpeakerHigh);
                float ix = audioRect.Left + 7f;
                c.DrawIcon(icon, ix, audioRect.CenterY - 6.75f, 13.5f, muted ? _palette.TextMuted : _palette.TextPrimary);
                if (micActive)
                    c.FillEllipse(ix + 18f, audioRect.CenterY - 4f, 2.6f, 2.6f, _palette.PrivacyMic);
            }

            // 5. Battery vector glyph + optional %
            if (!batteryRect.IsEmpty)
            {
                DrawPillHover(c, batteryRect, "topbar.right.battery");
                DrawBatteryGlyph(c, batteryRect.Left + 8f, batteryRect.CenterY, sys.BatteryPercent, sys.IsCharging);
                if (cur.TopBar.ShowBatteryPercent)
                {
                    c.DrawText($"{sys.BatteryPercent}%", new RectF(batteryRect.Left + 36f, batteryRect.Top, 30f, batteryRect.Height),
                        _palette.TextPrimary, 11.5f, TextFontRole.Primary, TextWeight.Medium, tabularNumerals: true);
                }
            }

            // 6. Control Center cluster
            if (!ccRect.IsEmpty)
            {
                DrawPillHover(c, ccRect, "topbar.right.cc");
                float cx = ccRect.Left + 8f;
                if (caffOn)
                {
                    c.DrawIcon(CoveIconPaths.Coffee, cx, ccRect.CenterY - 6.5f, 13f, _palette.Accent);
                    cx += 21f;
                }
                c.DrawIcon(sys.WifiEnabled ? CoveIconPaths.Wifi : CoveIconPaths.WifiOff, cx, ccRect.CenterY - 6.75f, 13.5f,
                    sys.WifiEnabled ? _palette.TextPrimary : _palette.TextMuted);
                cx += 21f;
                c.DrawIcon(CoveIconPaths.ControlCenter, cx, ccRect.CenterY - 6.75f, 13.5f, _palette.TextPrimary, strokeWidth24: 1.55f);
            }

            // 7. Clock (tabular numerals)
            if (!clockRect.IsEmpty)
            {
                DrawPillHover(c, clockRect, "topbar.right.clock");
                if (bareShadow)
                    c.DrawText(_clockText, clockRect.Translate(0, 1f), RgbaColor.FromArgb(110, 0, 0, 0), 12f, TextFontRole.Primary, TextWeight.Medium, tabularNumerals: true, centerH: true);
                c.DrawText(_clockText, clockRect, _palette.TextPrimary, 12f, TextFontRole.Primary, TextWeight.Medium, tabularNumerals: true, centerH: true);
            }
        });
    }

    private void DrawPillHover(Canvas2D c, RectF rect, string id)
    {
        if (string.Equals(_hoveredItemId, id, StringComparison.Ordinal))
            c.FillRoundedRect(rect, 6f, _palette.HoverPillFill);
    }

    private void DrawBatteryGlyph(Canvas2D c, float left, float centerY, int percent, bool charging)
    {
        var body = new RectF(left, centerY - 5.5f, 21f, 11f);
        c.StrokeRoundedRect(body, 3f, _palette.TextPrimary.ScaleAlpha(0.9), 1.2f);
        c.FillRoundedRect(new RectF(body.Right + 1f, centerY - 2.2f, 2f, 4.4f), 1f, _palette.TextPrimary.ScaleAlpha(0.7));

        float fillFrac = Math.Clamp(percent / 100f, 0.06f, 1f);
        RgbaColor fillCol = charging ? _palette.StateSuccess
            : percent <= 18 ? _palette.StateDanger
            : _palette.TextPrimary;
        c.FillRoundedRect(new RectF(body.Left + 2f, body.Top + 2f, (body.Width - 4f) * fillFrac, body.Height - 4f), 1.5f, fillCol);

        if (charging)
            c.DrawIcon(CoveIconPaths.Bolt, body.CenterX - 4.5f, body.CenterY - 4.5f, 9f, _palette.AccentForeground, filled: true);
    }

    private void SyncHitNodes()
    {
        _host.HitTree.RemoveByPrefix(HitPrefix);
        _anchorMap.Clear();

        if (_isFullscreenHidden)
        {
            _host.RebuildInputRegion();
            return;
        }

        float yTop = _style == TopBarVisualStyle.FloatingIslands ? _topMarginDip + 1f : 0f;
        float rightX = _host.WidthDip - _edgePadDip - _rightWidthDip;

        if (_style == TopBarVisualStyle.FrostedRail)
        {
            _host.HitTree.Add(new HitNode("topbar.rail", ComposeLayers.TopBar, new RectF(0, 0, _host.WidthDip, _barHeightDip)));
        }

        foreach (var item in _leftItems)
        {
            var monRect = item.LocalRect.Translate(_edgePadDip, yTop);
            _anchorMap[item.Id] = monRect;
            _host.HitTree.Add(new HitNode(item.Id, ComposeLayers.TopBar, monRect, CornerRadius: 6f, AllowWheel: item.AllowWheel, Cursor: HitCursor.Hand, Tag: item.Tag));
        }

        foreach (var item in _rightItems)
        {
            var monRect = item.LocalRect.Translate(rightX, yTop);
            _anchorMap[item.Id] = monRect;
            _host.HitTree.Add(new HitNode(item.Id, ComposeLayers.TopBar, monRect, CornerRadius: 6f, AllowWheel: item.AllowWheel, Cursor: HitCursor.Hand, Tag: item.Tag));
        }

        _host.RebuildInputRegion();
    }

    private void UpdateClockTextAndSchedule()
    {
        if (_disposed) return;
        var now = DateTime.Now;
        string fmt = string.IsNullOrWhiteSpace(_settingsStore.Current.TopBar.ClockFormat)
            ? "ddd MMM d  HH:mm"
            : _settingsStore.Current.TopBar.ClockFormat;

        string formatted;
        try { formatted = now.ToString(fmt); }
        catch { formatted = now.ToString("ddd MMM d  HH:mm"); }

        if (!string.Equals(_clockText, formatted, StringComparison.Ordinal))
        {
            _clockText = formatted;
            _loop.MarkDirty(DirtyTopics.Clock);
        }

        _loop.StopTimer(ref _clockTimer);
        var delay = ClockScheduleHelper.ComputeNextTickDelay(now, fmt);
        _clockTimer = _loop.StartTimer((uint)Math.Max(250, (int)Math.Ceiling(delay.TotalMilliseconds)), UpdateClockTextAndSchedule);
    }

    private void SyncTelemetryPolling()
    {
        var s = _settingsStore.Current;
        bool enabled = s.TopBar.ShowLiveTelemetry || (s.EnabledWidgets.TryGetValue("telemetry", out bool e) && e);
        if (enabled)
        {
            if (_telemetryTimer == 0)
            {
                PollTelemetryOnce();
                _telemetryTimer = _loop.StartTimer(2000, PollTelemetryOnce);
            }
        }
        else
        {
            _loop.StopTimer(ref _telemetryTimer);
        }
    }

    private void PollTelemetryOnce()
    {
        if (_disposed || Interlocked.Exchange(ref _telemetryInFlight, 1) != 0) return;
        _ = Task.Run(() =>
        {
            try
            {
                var snap = _telemetry.Sample();
                string next = $"CPU {snap.CpuPercent}% · {snap.RamUsedGb:0.0}G";
                if (!string.Equals(_telemetryText, next, StringComparison.Ordinal))
                {
                    _telemetryText = next;
                    _loop.MarkDirty(DirtyTopics.Telemetry);
                }
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _telemetryInFlight, 0);
            }
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _loop.StopTimer(ref _clockTimer);
        _loop.StopTimer(ref _telemetryTimer);

        _foreground.ForegroundChanged -= OnForegroundChanged;
        _workspaces.WorkspaceChanged -= OnWorkspacesChanged;
        _audio.AudioStateChanged -= OnAudioChanged;
        _privacy.StatusChanged -= OnPrivacyChanged;
        _systemStatus.StatusChanged -= OnSystemStatusChanged;
        _caffeine.StateChanged -= OnCaffeineChanged;
        _trayHost.IconsChanged -= OnTrayChanged;
        _aiUsage.Updated -= OnAiUsageChanged;

        _host.HitTree.RemoveByPrefix(HitPrefix);
        _leftSurface.Dispose();
        _rightSurface.Dispose();
        _leftIslandGlass.Dispose();
        _rightIslandGlass.Dispose();
        _railGlass.Dispose();
        _railBottomLine.Dispose();
        _railBottomLineBrush.Dispose();
    }
}

/// <summary>
/// Whisper-quiet mirror Top Bar on secondary monitors (active workspace pill + synchronized tabular clock).
/// Supports all 3 visual styles and in-place theme/layout updates with zero flicker.
/// </summary>
public sealed class ComposeSecondaryTopBarSurface : IDisposable
{
    private readonly ComposeAppLoop _loop;
    private readonly MonitorHost _host;
    private readonly ISettingsStore _settingsStore;
    private readonly IWorkspaceService _workspaces;

    private readonly GlassSurfaceNode _railGlass;
    private readonly GlassSurfaceNode _leftIsland;
    private readonly GlassSurfaceNode _rightIsland;
    private readonly PaintedSurface _leftSurface;
    private readonly PaintedSurface _rightSurface;
    private readonly SpriteVisual _railBottomLine;
    private readonly CompositionColorBrush _railBottomLineBrush;

    private CoveThemePalette _palette;
    private string _clockText = string.Empty;
    private nuint _clockTimer;
    private bool _disposed;

    public ComposeSecondaryTopBarSurface(
        ComposeAppLoop loop,
        MonitorHost host,
        ISettingsStore settingsStore,
        IWorkspaceService workspaces,
        CoveThemePalette palette)
    {
        _loop = loop;
        _host = host;
        _settingsStore = settingsStore;
        _workspaces = workspaces;
        _palette = palette;

        var layer = _host.GetLayer(ComposeLayers.TopBar);
        _railGlass = new GlassSurfaceNode(_loop.Graphics, GlassBackdropMode.HostAcrylic, withMicroGrain: false, dpiScale: _host.DpiScale);
        _railGlass.SetChromeVisibility(false, false, false, true);

        _railBottomLineBrush = _loop.Compositor.CreateColorBrush(palette.SpecularBottomLine.ToWinUiColor());
        _railBottomLine = _loop.Compositor.CreateSpriteVisual();
        _railBottomLine.Brush = _railBottomLineBrush;

        _leftIsland = new GlassSurfaceNode(_loop.Graphics, GlassBackdropMode.HostAcrylic, withMicroGrain: true, dpiScale: _host.DpiScale);
        _rightIsland = new GlassSurfaceNode(_loop.Graphics, GlassBackdropMode.HostAcrylic, withMicroGrain: true, dpiScale: _host.DpiScale);
        _leftSurface = new PaintedSurface(_loop.Graphics, 80, 32, _host.DpiScale);
        _rightSurface = new PaintedSurface(_loop.Graphics, 160, 32, _host.DpiScale);
        _leftIsland.ContentContainer.Children.InsertAtTop(_leftSurface.Visual);
        _rightIsland.ContentContainer.Children.InsertAtTop(_rightSurface.Visual);

        layer.Children.InsertAtTop(_railGlass.RootVisual);
        layer.Children.InsertAtTop(_railBottomLine);
        layer.Children.InsertAtTop(_leftIsland.RootVisual);
        layer.Children.InsertAtTop(_rightIsland.RootVisual);

        _workspaces.WorkspaceChanged += OnWorkspaceChanged;
        ApplyTheme(palette);
        UpdateClockAndSchedule();
        ApplySettingsAndLayout();
    }

    private void OnWorkspaceChanged(object? s, WorkspaceSnapshot snap) => _loop.Post(Repaint);

    public void ApplyTheme(CoveThemePalette palette)
    {
        _palette = palette;
        _railGlass.ApplyTheme(palette, palette.GlassTopBarFill, 24f);
        _leftIsland.ApplyTheme(palette, palette.GlassCapsuleFill, 24f);
        _rightIsland.ApplyTheme(palette, palette.GlassCapsuleFill, 24f);
        _railBottomLineBrush.Color = palette.SpecularBottomLine.ToWinUiColor();
        Repaint();
    }

    public void ApplySettingsAndLayout()
    {
        if (_disposed) return;
        var bar = _settingsStore.Current.TopBar;
        float barH = Math.Clamp(bar.HeightPx, 26, 48);
        bool isIslands = bar.Style == TopBarVisualStyle.FloatingIslands;
        bool isRail = bar.Style == TopBarVisualStyle.FrostedRail;

        _railGlass.SetVisible(isRail);
        _railGlass.SnapBoundsDip(0, 0, _host.WidthDip, barH, 0);
        _railBottomLine.IsVisible = isRail;
        _railBottomLine.Offset = new Vector3(0, MathF.Round(barH * _host.DpiScale) - 1f, 0);
        _railBottomLine.Size = new Vector2(_host.Monitor.BoundsPx.Width, 1f);

        _leftIsland.SetChromeVisibility(isIslands, isIslands, isIslands, isIslands);
        _rightIsland.SetChromeVisibility(isIslands, isIslands, isIslands, isIslands);

        UpdateClockAndSchedule();
        Repaint();
    }

    private void Repaint()
    {
        if (_disposed) return;
        var bar = _settingsStore.Current.TopBar;
        float barH = Math.Clamp(bar.HeightPx, 26, 48);
        bool isIslands = bar.Style == TopBarVisualStyle.FloatingIslands;
        float h = isIslands ? barH - 2f : barH;
        float pad = Math.Clamp(bar.HorizontalPaddingPx, 2, 24);
        float topM = isIslands ? Math.Clamp(bar.TopMarginPx, 2, 12) + 1f : 0f;
        float r = isIslands ? Math.Clamp(bar.IslandCornerRadiusPx, 6, 18) : 0f;

        string wsText = $"WS {_workspaces.ActiveWorkspace}";
        float lw = 54f;
        _leftIsland.SnapBoundsDip(pad, topM, lw, h, r);
        _leftSurface.Paint(lw, h, _host.DpiScale, (c, w, bh) =>
        {
            c.Clear();
            c.DrawText(wsText, new RectF(0, 0, w, bh), _palette.TextSecondary, 11.5f, TextFontRole.Primary, TextWeight.SemiBold, tabularNumerals: true, centerH: true);
        });

        float rw = MathF.Max(90f, _clockText.Length * 7.1f + 22f);
        _rightIsland.SnapBoundsDip(_host.WidthDip - pad - rw, topM, rw, h, r);
        _rightSurface.Paint(rw, h, _host.DpiScale, (c, w, bh) =>
        {
            c.Clear();
            c.DrawText(_clockText, new RectF(0, 0, w, bh), _palette.TextPrimary, 12f, TextFontRole.Primary, TextWeight.Medium, tabularNumerals: true, centerH: true);
        });
    }

    private void UpdateClockAndSchedule()
    {
        if (_disposed) return;
        var now = DateTime.Now;
        string fmt = string.IsNullOrWhiteSpace(_settingsStore.Current.TopBar.ClockFormat) ? "ddd MMM d  HH:mm" : _settingsStore.Current.TopBar.ClockFormat;
        try { _clockText = now.ToString(fmt); }
        catch { _clockText = now.ToString("ddd MMM d  HH:mm"); }
        Repaint();

        _loop.StopTimer(ref _clockTimer);
        var delay = ClockScheduleHelper.ComputeNextTickDelay(now, fmt);
        _clockTimer = _loop.StartTimer((uint)Math.Max(250, (int)Math.Ceiling(delay.TotalMilliseconds)), UpdateClockAndSchedule);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _loop.StopTimer(ref _clockTimer);
        _workspaces.WorkspaceChanged -= OnWorkspaceChanged;
        _leftSurface.Dispose();
        _rightSurface.Dispose();
        _leftIsland.Dispose();
        _rightIsland.Dispose();
        _railGlass.Dispose();
        _railBottomLine.Dispose();
        _railBottomLineBrush.Dispose();
    }
}
