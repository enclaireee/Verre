using System.Diagnostics;
using System.Globalization;
using Cove.Compose.Host;
using Cove.Compose.Interop;
using Cove.Compose.Primitives;
using Cove.Compose.Rendering;
using Cove.Core.Compose;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.Core.Focus;
using Cove.Core.Icons;
using Cove.Core.Physics;
using Cove.Core.Theme;

namespace Cove.Compose.Surfaces;

/// <summary>
/// Unified Composition-native Top Bar flyout host anchored below the clicked Top Bar pill.
/// Renders SystemMenu, ActiveApp, WorkspacesMenu, ControlCenter, AudioMixer, Battery,
/// ClockCalendar (with ICS events, Quick-Add natural-language input &amp; To-Dos), SystemTray,
/// Telemetry, and AI Usage on a single reusable GlassSurfaceNode (HostAcrylic).
/// </summary>
public sealed class ComposeFlyoutHost : IDisposable
{
    public const string HitPrefix = "flyout.";

    private readonly ComposeAppLoop _loop;
    private readonly MonitorHost _host;
    private readonly ISettingsStore _settingsStore;
    private readonly ITaskbarGuard _taskbarGuard;
    private readonly IWorkspaceService _workspaces;
    private readonly IForegroundWindowService _foreground;
    private readonly IAudioMixerService _audio;
    private readonly IAudioOutputDeviceService _audioDevices;
    private readonly IBrightnessService _brightness;
    private readonly ISystemStatusService _systemStatus;
    private readonly IPrivacyMonitorService _privacy;
    private readonly ICaffeineService _caffeine;
    private readonly ISystemTelemetryService _telemetry;
    private readonly ISystemTrayHostService _trayHost;
    private readonly IAiUsageService _aiUsage;
    private readonly ICalendarAndTodoService _calendar;
    private readonly IAppUpdateService _updateService;
    private readonly IClipboardHistoryService _clipboard;
    private readonly FocusTimerEngine _focus;
    private readonly IOsdBus _osd;
    private readonly IShellActions _actions;

    private readonly GlassSurfaceNode _glass;
    private readonly PaintedSurface _surface;
    private readonly List<HitNode> _localHits = new(64);
    private readonly Dictionary<string, Action> _clickActions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Action<PointerButton, bool, float, float>> _customPointerActions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (RectF TrackLocal, Action<float> SetValue01)> _sliders = new(StringComparer.Ordinal);

    // Quick-Add event & To-Do text inputs (for ClockCalendar flyout)
    private readonly ComposeTextInput _quickAddInput = new() { Placeholder = "Quick add: Standup tomorrow 10am…" };
    private readonly ComposeTextInput _todoInput = new() { Placeholder = "Add to-do…" };
    private string? _focusedInputId; // "quickadd" or "todo"
    private nuint _caretTimer;
    private nuint _liveRefreshTimer;

    private CoveThemePalette _palette;
    private string? _activeKind;
    private RectF _anchorRect;
    private float _x, _y, _w, _h;
    private string? _hoveredId;
    private string? _draggingSliderId;
    private DateTime _calendarMonth = new(DateTime.Today.Year, DateTime.Today.Month, 1);
    private DateTime _selectedDate = DateTime.Today;
    private IReadOnlyList<AudioSessionInfo> _audioSessions = Array.Empty<AudioSessionInfo>();
    private IReadOnlyList<AudioOutputDeviceInfo> _audioOutputs = Array.Empty<AudioOutputDeviceInfo>();
    private SystemTelemetrySnapshot _telSnap = new(0, 0, 0, 0, 0);
    private IReadOnlyList<TopProcessInfo> _topProcs = Array.Empty<TopProcessInfo>();
    private bool _disposed;

    public bool IsOpen => _activeKind is not null;
    public string? ActiveKind => _activeKind;

    public ComposeFlyoutHost(
        ComposeAppLoop loop,
        MonitorHost host,
        ISettingsStore settingsStore,
        ITaskbarGuard taskbarGuard,
        IWorkspaceService workspaces,
        IForegroundWindowService foreground,
        IAudioMixerService audio,
        IAudioOutputDeviceService audioDevices,
        IBrightnessService brightness,
        ISystemStatusService systemStatus,
        IPrivacyMonitorService privacy,
        ICaffeineService caffeine,
        ISystemTelemetryService telemetry,
        ISystemTrayHostService trayHost,
        IAiUsageService aiUsage,
        ICalendarAndTodoService calendar,
        IAppUpdateService updateService,
        IClipboardHistoryService clipboard,
        FocusTimerEngine focus,
        IOsdBus osd,
        IShellActions actions,
        CoveThemePalette palette)
    {
        _loop = loop;
        _host = host;
        _settingsStore = settingsStore;
        _taskbarGuard = taskbarGuard;
        _workspaces = workspaces;
        _foreground = foreground;
        _audio = audio;
        _audioDevices = audioDevices;
        _brightness = brightness;
        _systemStatus = systemStatus;
        _privacy = privacy;
        _caffeine = caffeine;
        _telemetry = telemetry;
        _trayHost = trayHost;
        _aiUsage = aiUsage;
        _calendar = calendar;
        _updateService = updateService;
        _clipboard = clipboard;
        _focus = focus;
        _osd = osd;
        _actions = actions;
        _palette = palette;

        _quickAddInput.ReadClipboardText = NativeHelpers.TryReadClipboardUnicodeText;
        _quickAddInput.WriteClipboardText = _clipboard.CopyText;
        _todoInput.ReadClipboardText = NativeHelpers.TryReadClipboardUnicodeText;
        _todoInput.WriteClipboardText = _clipboard.CopyText;

        _glass = new GlassSurfaceNode(_loop.Graphics, GlassBackdropMode.HostAcrylic, withMicroGrain: false, dpiScale: _host.DpiScale);
        _glass.SetVisible(false);
        _surface = new PaintedSurface(_loop.Graphics, 4, 4, _host.DpiScale);
        _glass.ContentContainer.Children.InsertAtTop(_surface.Visual);
        _host.GetLayer(ComposeLayers.Flyout).Children.InsertAtTop(_glass.RootVisual);
        ApplyTheme(_palette);
    }

    public void ApplyTheme(CoveThemePalette palette)
    {
        _palette = palette;
        _glass.ApplyTheme(palette, palette.GlassFlyoutFill, 26f);
        _glass.RespectReduceMotion = _settingsStore.Current.Theme.RespectReduceMotion;
        if (IsOpen) Repaint();
    }

    public void SetDpiScale(float dpiScale)
    {
        _glass.SetDpiScale(dpiScale);
        if (IsOpen) Repaint();
    }

    public void Toggle(string kind, RectF anchorDip, IWindowEffectsService? effects = null)
    {
        if (string.Equals(_activeKind, kind, StringComparison.OrdinalIgnoreCase))
        {
            Close();
            return;
        }
        Open(kind, anchorDip, effects);
    }

    public void Open(string kind, RectF anchorDip, IWindowEffectsService? effects = null)
    {
        if (_disposed) return;
        _activeKind = kind;
        _anchorRect = anchorDip;
        _hoveredId = null;
        _draggingSliderId = null;
        SetFocusedInput(null);

        if (kind == "clock-calendar")
        {
            _calendarMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
            _selectedDate = DateTime.Today;
        }
        else if (kind == "audio-quick")
        {
            RefreshAudioData();
        }
        else if (kind == "control-center")
        {
            _ = _brightness.RefreshAsync().ContinueWith(_ => _loop.Post(() => { if (_activeKind == "control-center") Repaint(); }), TaskScheduler.Default);
            _ = _systemStatus.RefreshAsync().ContinueWith(_ => _loop.Post(() => { if (_activeKind == "control-center") Repaint(); }), TaskScheduler.Default);
            RefreshTelemetrySnapshotAsync();
        }
        else if (kind == "telemetry")
        {
            RefreshTelemetrySnapshotAsync();
        }
        else if (kind == "ai-usage")
        {
            _ = _aiUsage.RefreshAsync().ContinueWith(_ => _loop.Post(() => { if (_activeKind == "ai-usage") Repaint(); }), TaskScheduler.Default);
        }

        ComputeDimensions(kind, out _w, out _h);
        bool alignLeft = kind is "system-menu" or "active-app" or "workspaces";
        float desiredX = alignLeft ? anchorDip.Left : (anchorDip.Right - _w);
        _x = MathF.Round(Math.Clamp(desiredX, 8f, MathF.Max(8f, _host.WidthDip - _w - 8f)));
        _y = MathF.Round(anchorDip.Bottom + 6f);

        _glass.SetVisible(true);
        _glass.SnapBoundsDip(_x, _y - 6f, _w, _h, 8f);
        _glass.SnapOpacity(0f);
        _glass.SnapScale(0.972f);
        _glass.AnimateBoundsDip(_x, _y, _w, _h, 8f, SpringConfig.FlyoutOpen);
        _glass.AnimateOpacity(1f, SpringConfig.FlyoutOpen);
        _glass.AnimateScale(1f, SpringConfig.FlyoutOpen);

        bool wantsKeyboard = kind == "clock-calendar";
        _host.SetModalMode(acceptKeyboardFocus: wantsKeyboard, catchOutsideClicks: true, effects);

        StartLiveRefreshIfNeeded(kind);
        Repaint();
    }

    public void Close()
    {
        if (!IsOpen) return;
        _activeKind = null;
        _draggingSliderId = null;
        SetFocusedInput(null);
        _loop.StopTimer(ref _liveRefreshTimer);
        _glass.SetVisible(false);
        _surface.ShrinkToMinimal(trimDevice: true);
        _host.HitTree.RemoveByPrefix(HitPrefix);
        _host.SetModalMode(acceptKeyboardFocus: false, catchOutsideClicks: false);
    }

    public void RefreshIfOpen(DirtyTopics dirty)
    {
        if (!IsOpen || _disposed) return;
        if (_activeKind == "audio-quick" && (dirty & (DirtyTopics.Audio | DirtyTopics.Privacy)) != 0)
        {
            RefreshAudioData();
            Repaint();
        }
        else if (_activeKind == "control-center" && (dirty & (DirtyTopics.Audio | DirtyTopics.Battery)) != 0)
        {
            Repaint();
        }
        else if (_activeKind == "battery-status" && (dirty & DirtyTopics.Battery) != 0)
        {
            Repaint();
        }
        else if (_activeKind == "system-tray" && (dirty & DirtyTopics.Tray) != 0)
        {
            Repaint();
        }
        else if (_activeKind == "clock-calendar" && (dirty & (DirtyTopics.Clock | DirtyTopics.Calendar | DirtyTopics.FocusTimer)) != 0)
        {
            Repaint();
        }
    }

    public bool HandleHover(HoverTransition t)
    {
        if (!IsOpen) return false;
        string? next = t.Current?.Id is { } id && id.StartsWith(HitPrefix, StringComparison.Ordinal) ? id : null;
        if (!string.Equals(_hoveredId, next, StringComparison.Ordinal))
        {
            _hoveredId = next;
            Repaint();
        }
        return next is not null;
    }

    public bool HandlePointerDown(PointerEvent e)
    {
        if (!IsOpen) return false;

        if (e.Target is null || !e.Target.Id.StartsWith(HitPrefix, StringComparison.Ordinal))
        {
            Close();
            return true;
        }

        string id = e.Target.Id;
        if (id == "flyout.input.quickadd")
        {
            SetFocusedInput("quickadd");
            Repaint();
            return true;
        }
        if (id == "flyout.input.todo")
        {
            SetFocusedInput("todo");
            Repaint();
            return true;
        }

        SetFocusedInput(null);

        if (_sliders.TryGetValue(id, out var slider) && e.Button == PointerButton.Left)
        {
            _draggingSliderId = id;
            _host.SetInputCapture(id);
            ApplySliderFromMonitorX(slider, e.XDip);
            Repaint();
            return true;
        }

        if (_customPointerActions.TryGetValue(id, out var customAct))
        {
            customAct(e.Button, e.IsDoubleClick, e.XDip, e.YDip);
            return true;
        }

        if (e.Button == PointerButton.Left && _clickActions.TryGetValue(id, out var act))
        {
            act();
            return true;
        }

        return true;
    }

    public bool HandlePointerMove(float xDip, float yDip)
    {
        if (!IsOpen || _draggingSliderId is null) return false;
        if (_sliders.TryGetValue(_draggingSliderId, out var slider))
        {
            ApplySliderFromMonitorX(slider, xDip);
            Repaint();
        }
        return true;
    }

    public bool HandlePointerUp(PointerEvent e)
    {
        if (!IsOpen || _draggingSliderId is null) return false;
        _draggingSliderId = null;
        _host.SetInputCapture(null);
        return true;
    }

    public bool HandleKeyDown(KeyInputEvent e)
    {
        if (!IsOpen) return false;
        if (e.VirtualKey == 0x1B) // Esc
        {
            Close();
            return true;
        }

        if (_focusedInputId is not null)
        {
            var input = _focusedInputId == "quickadd" ? _quickAddInput : _todoInput;
            if (e.VirtualKey == 0x0D) // Enter
            {
                string txt = input.Text.Trim();
                if (!string.IsNullOrEmpty(txt))
                {
                    if (_focusedInputId == "quickadd")
                    {
                        var ev = _calendar.AddQuickEvent(txt);
                        if (ev is not null)
                            _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE787", $"Added: {ev.Title}", DurationMs: 1400));
                    }
                    else
                    {
                        _calendar.AddTodo(txt);
                    }
                    input.Clear();
                    ComputeDimensions(_activeKind!, out _w, out _h);
                    _glass.SnapBoundsDip(_x, _y, _w, _h, 8f);
                    Repaint();
                }
                return true;
            }
            if (input.HandleKeyDown(e))
            {
                Repaint();
                return true;
            }
        }
        return false;
    }

    public bool HandleChar(char ch)
    {
        if (!IsOpen || _focusedInputId is null) return false;
        var input = _focusedInputId == "quickadd" ? _quickAddInput : _todoInput;
        if (input.HandleChar(ch))
        {
            Repaint();
            return true;
        }
        return false;
    }

    private void SetFocusedInput(string? which)
    {
        _focusedInputId = which;
        _quickAddInput.SetFocused(which == "quickadd");
        _todoInput.SetFocused(which == "todo");
        if (which is not null)
        {
            if (_caretTimer == 0)
            {
                _caretTimer = _loop.StartTimer(530, () =>
                {
                    if (_focusedInputId is null) return;
                    (_focusedInputId == "quickadd" ? _quickAddInput : _todoInput).ToggleCaretBlink();
                    Repaint();
                });
            }
        }
        else
        {
            _loop.StopTimer(ref _caretTimer);
        }
    }

    private void ApplySliderFromMonitorX((RectF TrackLocal, Action<float> SetValue01) slider, float monXDip)
    {
        float localX = monXDip - _x;
        float val01 = Math.Clamp((localX - slider.TrackLocal.Left) / MathF.Max(1f, slider.TrackLocal.Width), 0f, 1f);
        slider.SetValue01(val01);
    }

    private void ComputeDimensions(string kind, out float w, out float h)
    {
        switch (kind)
        {
            case "system-menu": w = 248f; h = 424f; break;
            case "active-app": w = 264f; h = 336f; break;
            case "workspaces": w = 236f; h = 186f; break;
            case "control-center": w = 316f; h = 334f; break;
            case "audio-quick":
                w = 324f;
                int devRows = Math.Min(4, _audioOutputs.Count);
                int appRows = Math.Min(5, _audioSessions.Count);
                h = 128f + (devRows > 0 ? 28f + devRows * 28f : 0f) + (appRows > 0 ? 32f + appRows * 46f : 36f);
                break;
            case "battery-status": w = 286f; h = 238f; break;
            case "clock-calendar": w = 342f; h = 510f; break;
            case "system-tray":
                int count = Math.Max(1, _trayHost.GetIcons().Count);
                w = 276f;
                h = Math.Clamp(48f + count * 34f, 92f, 360f);
                break;
            case "telemetry": w = 304f; h = 316f; break;
            case "ai-usage":
                w = 308f;
                int planCount = Math.Max(1, _aiUsage.Accounts.Count);
                h = Math.Clamp(64f + planCount * 66f, 134f, 360f);
                break;
            default: w = 260f; h = 220f; break;
        }
    }

    private void Repaint()
    {
        if (!IsOpen || _disposed || _activeKind is null) return;

        _localHits.Clear();
        _clickActions.Clear();
        _customPointerActions.Clear();
        _sliders.Clear();

        _surface.Paint(_w, _h, _host.DpiScale, (c, w, h) =>
        {
            c.Clear();
            switch (_activeKind)
            {
                case "system-menu": PaintSystemMenu(c, w, h); break;
                case "active-app": PaintActiveApp(c, w, h); break;
                case "workspaces": PaintWorkspacesMenu(c, w, h); break;
                case "control-center": PaintControlCenter(c, w, h); break;
                case "audio-quick": PaintAudioMixer(c, w, h); break;
                case "battery-status": PaintBattery(c, w, h); break;
                case "clock-calendar": PaintClockCalendar(c, w, h); break;
                case "system-tray": PaintSystemTray(c, w, h); break;
                case "telemetry": PaintTelemetry(c, w, h); break;
                case "ai-usage": PaintAiUsage(c, w, h); break;
            }
        });

        _host.HitTree.RemoveByPrefix(HitPrefix);
        _host.HitTree.Add(new HitNode("flyout.body", ComposeLayers.Flyout, new RectF(_x, _y, _w, _h), CornerRadius: 8f));
        foreach (var hn in _localHits)
            _host.HitTree.Add(hn);
        _host.RebuildInputRegion();
    }

    // -------------------------------------------------------------------------
    // 1. System Menu Flyout
    // -------------------------------------------------------------------------
    private void PaintSystemMenu(Canvas2D c, float w, float h)
    {
        float y = 10f;
        c.DrawIcon(CoveIconPaths.CoveMark, 14f, y + 2f, 15f, _palette.Accent);
        c.DrawText($"Cove Shell", new RectF(36f, y, w - 48f, 18f), _palette.TextPrimary, 13f, TextFontRole.Display, TextWeight.SemiBold);
        y += 26f;
        DrawDivider(c, w, ref y);

        DrawMenuRow(c, "flyout.sys.settings", CoveIconPaths.Settings, "Settings…", "Cove.UI", ref y, w, () => { Close(); _actions.OpenSettings(); });
        DrawMenuRow(c, "flyout.sys.cmd", CoveIconPaths.Search, "Cove Command", "Alt+Space", ref y, w, () => { Close(); _actions.OpenSpotlight(); });
        DrawMenuRow(c, "flyout.sys.clip", CoveIconPaths.Clipboard, "Clipboard History", "Alt+V", ref y, w, () => { Close(); _actions.OpenClipboard(); });
        DrawMenuRow(c, "flyout.sys.pad", CoveIconPaths.Note, "Scratchpad", "Alt+N", ref y, w, () => { Close(); _actions.OpenScratchpad(); });
        DrawDivider(c, w, ref y);

        DrawMenuRow(c, "flyout.sys.ocr", CoveIconPaths.ScanText, "Screen OCR", "Alt+Shift+O", ref y, w, () => { Close(); _actions.StartOcrCapture(); });
        DrawMenuRow(c, "flyout.sys.color", CoveIconPaths.Pipette, "Color Picker", "Alt+Shift+C", ref y, w, () => { Close(); _actions.StartColorPicker(); });
        DrawMenuRow(c, "flyout.sys.snap", CoveIconPaths.Crop, "Region Capture", "Alt+Shift+S", ref y, w, () => { Close(); _actions.StartRegionCapture(); });
        DrawDivider(c, w, ref y);

        var cur = _settingsStore.Current;
        DrawMenuRow(c, "flyout.sys.barstyle", CoveIconPaths.TopBarLayout, $"Bar: {cur.TopBar.Style}", "Cycle", ref y, w, () =>
        {
            cur.TopBar.Style = (TopBarVisualStyle)(((int)cur.TopBar.Style + 1) % 3);
            _settingsStore.Save(cur);
            Repaint();
        });
        DrawMenuRow(c, "flyout.sys.dockstyle", CoveIconPaths.DockLayout, $"Dock: {cur.Dock.Style}", "Cycle", ref y, w, () =>
        {
            cur.Dock.Style = (DockVisualStyle)(((int)cur.Dock.Style + 1) % 3);
            _settingsStore.Save(cur);
            Repaint();
        });
        DrawMenuRow(c, "flyout.sys.taskbar", CoveIconPaths.Layers, _taskbarGuard.IsNativeTaskbarHidden ? "Restore Windows Taskbar" : "Hide Windows Taskbar", null, ref y, w, () =>
        {
            _taskbarGuard.ToggleNativeTaskbar();
            Close();
        });
        DrawDivider(c, w, ref y);

        DrawMenuRow(c, "flyout.sys.lock", CoveIconPaths.Lock, "Lock Screen", null, ref y, w, () => { Close(); _systemStatus.TriggerLock(); });
        DrawMenuRow(c, "flyout.sys.sleep", CoveIconPaths.Moon, "Sleep", null, ref y, w, () => { Close(); _systemStatus.TriggerSleep(); });
        DrawMenuRow(c, "flyout.sys.restart", CoveIconPaths.Refresh, "Restart Cove", null, ref y, w, () => { Close(); _actions.RequestRestart(); });
        DrawMenuRow(c, "flyout.sys.quit", CoveIconPaths.Power, "Quit Cove", null, ref y, w, () => { Close(); _actions.RequestQuit(); }, danger: true);
    }

    // -------------------------------------------------------------------------
    // 2. Active App Flyout
    // -------------------------------------------------------------------------
    private void PaintActiveApp(Canvas2D c, float w, float h)
    {
        var app = _foreground.Current;
        float y = 12f;
        c.DrawText(string.IsNullOrWhiteSpace(app.AppName) ? "Desktop" : app.AppName, new RectF(14f, y, w - 28f, 18f), _palette.TextPrimary, 13.5f, TextFontRole.Display, TextWeight.SemiBold);
        y += 18f;
        c.DrawText(string.IsNullOrWhiteSpace(app.WindowTitle) ? "No active window" : app.WindowTitle, new RectF(14f, y, w - 28f, 15f), _palette.TextMuted, 11f);
        y += 22f;
        DrawDivider(c, w, ref y);

        // Quick Snap 4-button row
        float bw = (w - 28f - 18f) / 4f;
        (string Id, string Icon, string Tip, WindowSnapDirection Dir)[] snaps =
        [
            ("flyout.app.sl", CoveIconPaths.SnapLeft, "Left", WindowSnapDirection.Left),
            ("flyout.app.sr", CoveIconPaths.SnapRight, "Right", WindowSnapDirection.Right),
            ("flyout.app.sm", CoveIconPaths.Maximize, "Max", WindowSnapDirection.Maximize),
            ("flyout.app.sc", CoveIconPaths.LayoutGrid, "Center", WindowSnapDirection.Center)
        ];
        for (int i = 0; i < snaps.Length; i++)
        {
            var r = new RectF(14f + i * (bw + 6f), y, bw, 30f);
            bool hover = _hoveredId == snaps[i].Id;
            c.FillRoundedRect(r, 6f, hover ? _palette.HoverPillFill : _palette.SubtleControlFill);
            c.DrawIcon(snaps[i].Icon, r.CenterX - 6.5f, r.CenterY - 6.5f, 13f, _palette.TextPrimary);
            var dir = snaps[i].Dir;
            AddButtonHit(snaps[i].Id, r, 6f, () => { _workspaces.SnapForegroundWindow(dir); Close(); });
        }
        y += 38f;

        // Move to Workspace 1..9 strip
        c.DrawText("MOVE TO WORKSPACE", new RectF(14f, y, w - 28f, 14f), _palette.TextMuted, 9.5f, TextFontRole.Primary, TextWeight.SemiBold);
        y += 18f;
        float wsW = (w - 28f - 8 * 3f) / 9f;
        for (int i = 1; i <= 9; i++)
        {
            int idx = i;
            var r = new RectF(14f + (i - 1) * (wsW + 3f), y, wsW, 24f);
            bool cur = _workspaces.ActiveWorkspace == idx;
            c.FillRoundedRect(r, 5f, cur ? _palette.AccentSoftFill : (_hoveredId == $"flyout.app.ws.{idx}" ? _palette.HoverPillFill : _palette.SubtleControlFill));
            c.DrawText(idx.ToString(), r, cur ? _palette.Accent : _palette.TextPrimary, 11f, TextFontRole.Primary, TextWeight.SemiBold, tabularNumerals: true, centerH: true);
            AddButtonHit($"flyout.app.ws.{idx}", r, 5f, () => { if (app.WindowHandle != 0) _workspaces.MoveWindowToWorkspace(app.WindowHandle, idx, _settingsStore.Current.Workspaces.FollowMovedWindow); Close(); });
        }
        y += 32f;
        DrawDivider(c, w, ref y);

        DrawMenuRow(c, "flyout.app.pin", app.IsAlwaysOnTop ? CoveIconPaths.Unpin : CoveIconPaths.Pin, app.IsAlwaysOnTop ? "Unpin Always on Top" : "Pin Always on Top", null, ref y, w, () => { if (app.WindowHandle != 0) _foreground.ToggleAlwaysOnTop(app.WindowHandle); Close(); });
        bool muted = app.ProcessId > 0 && _audio.IsProcessMuted(app.ProcessId);
        DrawMenuRow(c, "flyout.app.mute", muted ? CoveIconPaths.SpeakerHigh : CoveIconPaths.SpeakerMute, muted ? "Unmute App Audio" : "Mute App Audio", null, ref y, w, () => { if (app.ProcessId > 0) _audio.ToggleProcessMute(app.ProcessId); Close(); });
        DrawMenuRow(c, "flyout.app.loc", CoveIconPaths.Folder, "Open File Location", null, ref y, w, () =>
        {
            if (!string.IsNullOrWhiteSpace(app.ExecutablePath) && File.Exists(app.ExecutablePath))
                try { using var _ = Process.Start("explorer.exe", $"/select,\"{app.ExecutablePath}\""); } catch { }
            Close();
        });
        DrawMenuRow(c, "flyout.app.min", CoveIconPaths.Minimize, "Minimize Window", null, ref y, w, () => { if (app.WindowHandle != 0) _foreground.MinimizeWindow(app.WindowHandle); Close(); });
        DrawMenuRow(c, "flyout.app.close", CoveIconPaths.Close, "Close Window", null, ref y, w, () => { if (app.WindowHandle != 0) _foreground.CloseWindow(app.WindowHandle); Close(); }, danger: true);
    }

    // -------------------------------------------------------------------------
    // 3. Workspaces Quick Actions Menu
    // -------------------------------------------------------------------------
    private void PaintWorkspacesMenu(Canvas2D c, float w, float h)
    {
        float y = 10f;
        c.DrawText($"Workspace {_workspaces.ActiveWorkspace}", new RectF(14f, y, w - 28f, 18f), _palette.TextPrimary, 12.5f, TextFontRole.Display, TextWeight.SemiBold, tabularNumerals: true);
        y += 24f;
        DrawDivider(c, w, ref y);

        DrawMenuRow(c, "flyout.ws.tile", CoveIconPaths.LayoutGrid, "Toggle Auto-Tiling", "Alt+T", ref y, w, () => { _workspaces.ToggleAutoTiling(); Close(); });
        DrawMenuRow(c, "flyout.ws.float", CoveIconPaths.ExternalWindow, "Toggle Floating Window", "Alt+F", ref y, w, () => { _workspaces.ToggleFloatingForeground(); Close(); });
        DrawMenuRow(c, "flyout.ws.sticky", CoveIconPaths.Pin, "Toggle Sticky (All WS)", "Alt+P", ref y, w, () => { _workspaces.ToggleStickyForeground(); Close(); });
        DrawDivider(c, w, ref y);
        DrawMenuRow(c, "flyout.ws.restore", CoveIconPaths.Refresh, "Restore All Windows", null, ref y, w, () => { _workspaces.RestoreAllWindows(); Close(); });
    }

    // -------------------------------------------------------------------------
    // 4. Control Center Flyout
    // -------------------------------------------------------------------------
    private void PaintControlCenter(Canvas2D c, float w, float h)
    {
        var sys = _systemStatus.Current;
        float y = 12f;

        // 2x2 Active-Circle Quick Toggles
        float tileW = (w - 28f - 8f) * 0.5f;
        float tileH = 48f;
        DrawToggleTile(c, "flyout.cc.wifi", new RectF(14f, y, tileW, tileH), sys.WifiEnabled ? CoveIconPaths.Wifi : CoveIconPaths.WifiOff, "Wi-Fi", sys.WifiEnabled ? (string.IsNullOrWhiteSpace(sys.WifiSsid) ? "Connected" : sys.WifiSsid) : "Off", sys.WifiEnabled, () =>
        {
            _ = _systemStatus.ToggleWifiAsync().ContinueWith(_ => _loop.Post(Repaint), TaskScheduler.Default);
        });
        DrawToggleTile(c, "flyout.cc.bt", new RectF(14f + tileW + 8f, y, tileW, tileH), CoveIconPaths.Bluetooth, "Bluetooth", sys.BluetoothEnabled ? "On" : "Off", sys.BluetoothEnabled, () =>
        {
            _ = _systemStatus.ToggleBluetoothAsync().ContinueWith(_ => _loop.Post(Repaint), TaskScheduler.Default);
        });
        y += tileH + 8f;

        DrawToggleTile(c, "flyout.cc.caff", new RectF(14f, y, tileW, tileH), CoveIconPaths.Coffee, "Keep Awake", _caffeine.IsActive ? _caffeine.StatusLabel : "Off", _caffeine.IsActive, () =>
        {
            _caffeine.Toggle();
            Repaint();
        });
        DrawToggleTile(c, "flyout.cc.disp", new RectF(14f + tileW + 8f, y, tileW, tileH), CoveIconPaths.Sun, "Display", _brightness.IsSupported ? $"{_brightness.CurrentPercent}%" : "Settings", false, () =>
        {
            _systemStatus.OpenWindowsDisplaySettings();
            Close();
        });
        y += tileH + 14f;
        DrawDivider(c, w, ref y);

        // Display Brightness 24px Capsule Slider
        DrawCapsuleSlider(c, "flyout.cc.bright", "Display", CoveIconPaths.Sun,
            _brightness.CurrentPercent / 100f, $"{_brightness.CurrentPercent}%", ref y, w,
            v => { _brightness.SetBrightness((int)MathF.Round(v * 100f)); });

        y += 8f;

        // Master Volume 24px Capsule Slider
        float vol = _audio.IsMasterMuted ? 0f : _audio.MasterVolume;
        DrawCapsuleSlider(c, "flyout.cc.vol", "Sound", _audio.IsMasterMuted ? CoveIconPaths.SpeakerMute : CoveIconPaths.SpeakerHigh,
            vol, _audio.IsMasterMuted ? "Muted" : $"{(int)MathF.Round(vol * 100f)}%", ref y, w,
            v => { _audio.SetMasterVolume(v); _loop.MarkDirty(DirtyTopics.Audio); });

        y += 10f;
        DrawDivider(c, w, ref y);

        // 3-column aligned live telemetry strip
        float colW = (w - 28f) / 3f;
        DrawTelemetryStat(c, new RectF(14f, y, colW, 38f), "CPU", $"{_telSnap.CpuPercent}%");
        DrawTelemetryStat(c, new RectF(14f + colW, y, colW, 38f), "RAM", $"{_telSnap.RamUsedGb:0.0} GB");
        DrawTelemetryStat(c, new RectF(14f + colW * 2f, y, colW, 38f), "NET", _telSnap.DownloadKbps >= 1024 ? $"{_telSnap.DownloadKbps / 1024.0:0.1} MB/s" : $"{_telSnap.DownloadKbps:0} KB/s");
    }

    // -------------------------------------------------------------------------
    // 5. Sound & Per-App WASAPI Audio Mixer Flyout
    // -------------------------------------------------------------------------
    private void PaintAudioMixer(Canvas2D c, float w, float h)
    {
        float y = 12f;
        float vol = _audio.IsMasterMuted ? 0f : _audio.MasterVolume;
        DrawCapsuleSlider(c, "flyout.aud.master", "Master Sound", _audio.IsMasterMuted ? CoveIconPaths.SpeakerMute : CoveIconPaths.SpeakerHigh,
            vol, _audio.IsMasterMuted ? "Muted" : $"{(int)MathF.Round(vol * 100f)}%", ref y, w,
            v => { _audio.SetMasterVolume(v); _loop.MarkDirty(DirtyTopics.Audio); });

        y += 6f;
        // Quick Mute Master + Mute Mic pills
        float halfW = (w - 28f - 8f) * 0.5f;
        DrawPillAction(c, "flyout.aud.mutemaster", new RectF(14f, y, halfW, 26f), _audio.IsMasterMuted ? CoveIconPaths.SpeakerMute : CoveIconPaths.SpeakerHigh, _audio.IsMasterMuted ? "Unmute Sound" : "Mute Sound", _audio.IsMasterMuted, () =>
        {
            _audio.ToggleMasterMute();
            _loop.MarkDirty(DirtyTopics.Audio);
            Repaint();
        });
        bool micMuted = _privacy.Current.IsMicMuted;
        DrawPillAction(c, "flyout.aud.mutemic", new RectF(14f + halfW + 8f, y, halfW, 26f), micMuted ? CoveIconPaths.MicOff : CoveIconPaths.Mic, micMuted ? "Unmute Mic" : "Mute Mic", micMuted, () =>
        {
            _privacy.ToggleMicMute();
            Repaint();
        });
        y += 34f;

        if (_audioOutputs.Count > 0)
        {
            DrawDivider(c, w, ref y);
            c.DrawText("OUTPUT DEVICE", new RectF(14f, y, w - 28f, 14f), _palette.TextMuted, 9.5f, TextFontRole.Primary, TextWeight.SemiBold);
            y += 18f;
            for (int i = 0; i < Math.Min(4, _audioOutputs.Count); i++)
            {
                var dev = _audioOutputs[i];
                var r = new RectF(8f, y, w - 16f, 26f);
                string id = $"flyout.aud.dev.{i}";
                if (dev.IsDefault) c.FillRoundedRect(r, 6f, _palette.AccentSoftFill);
                else if (_hoveredId == id) c.FillRoundedRect(r, 6f, _palette.HoverPillFill);
                c.DrawIcon(dev.IsDefault ? CoveIconPaths.Check : CoveIconPaths.SpeakerHigh, r.Left + 8f, r.CenterY - 6f, 12f, dev.IsDefault ? _palette.Accent : _palette.TextSecondary);
                c.DrawText(dev.FriendlyName, new RectF(r.Left + 26f, r.Top, r.Width - 34f, r.Height), dev.IsDefault ? _palette.TextPrimary : _palette.TextSecondary, 11.5f, TextFontRole.Primary, dev.IsDefault ? TextWeight.SemiBold : TextWeight.Regular);
                string devId = dev.Id;
                AddButtonHit(id, r, 6f, () => { _audioDevices.SetDefaultOutputDevice(devId); RefreshAudioData(); Repaint(); });
                y += 28f;
            }
        }

        DrawDivider(c, w, ref y);
        c.DrawText("APP MIXER", new RectF(14f, y, w - 28f, 14f), _palette.TextMuted, 9.5f, TextFontRole.Primary, TextWeight.SemiBold);
        y += 18f;

        if (_audioSessions.Count == 0)
        {
            c.DrawText("No active application audio streams", new RectF(14f, y, w - 28f, 22f), _palette.TextMuted, 11.5f);
            return;
        }

        for (int i = 0; i < Math.Min(5, _audioSessions.Count); i++)
        {
            var sess = _audioSessions[i];
            string sid = sess.SessionId;
            c.DrawText(sess.DisplayName, new RectF(14f, y, w - 72f, 16f), _palette.TextPrimary, 11.5f, TextFontRole.Primary, TextWeight.Medium);
            string muteId = $"flyout.aud.appmute.{i}";
            var muteR = new RectF(w - 36f, y - 2f, 22f, 20f);
            c.DrawIcon(sess.IsMuted ? CoveIconPaths.SpeakerMute : CoveIconPaths.SpeakerHigh, muteR.CenterX - 5.5f, muteR.CenterY - 5.5f, 11f, sess.IsMuted ? _palette.StateDanger : _palette.TextSecondary);
            AddButtonHit(muteId, muteR, 5f, () => { _audio.ToggleSessionMute(sid); RefreshAudioData(); Repaint(); });

            var track = new RectF(14f, y + 20f, w - 66f, 14f);
            float v01 = sess.IsMuted ? 0f : sess.Volume;
            c.FillRoundedRect(new RectF(track.Left, track.CenterY - 3f, track.Width, 6f), 3f, _palette.SubtleControlFill);
            c.FillRoundedRect(new RectF(track.Left, track.CenterY - 3f, track.Width * v01, 6f), 3f, _palette.Accent);
            c.DrawText($"{(int)MathF.Round(v01 * 100f)}%", new RectF(w - 48f, y + 18f, 34f, 18f), _palette.TextMuted, 10.5f, TextFontRole.Primary, TextWeight.Medium, tabularNumerals: true, rightAlign: true);
            AddSliderHit($"flyout.aud.appslider.{i}", track, v => { _audio.SetSessionVolume(sid, v); RefreshAudioData(); });
            y += 44f;
        }
    }

    // -------------------------------------------------------------------------
    // 6. Battery & Power Flyout
    // -------------------------------------------------------------------------
    private void PaintBattery(Canvas2D c, float w, float h)
    {
        var sys = _systemStatus.Current;
        float y = 14f;
        c.DrawText($"{sys.BatteryPercent}%", new RectF(14f, y, 80f, 32f), _palette.TextPrimary, 26f, TextFontRole.Display, TextWeight.SemiBold, tabularNumerals: true);
        string status = sys.IsCharging ? "Charging" : (sys.BatterySecondsRemaining > 0 ? $"{TimeSpan.FromSeconds(sys.BatterySecondsRemaining):h\\h\\ m\\m} remaining" : "On Battery");
        c.DrawText(status, new RectF(94f, y + 8f, w - 108f, 18f), _palette.TextSecondary, 12f, rightAlign: true);
        y += 40f;
        DrawDivider(c, w, ref y);

        c.DrawText("POWER MODE", new RectF(14f, y, w - 28f, 14f), _palette.TextMuted, 9.5f, TextFontRole.Primary, TextWeight.SemiBold);
        y += 20f;
        (string Label, WindowsPowerMode Mode)[] modes =
        [
            ("Efficiency", WindowsPowerMode.Efficiency),
            ("Balanced", WindowsPowerMode.Balanced),
            ("Performance", WindowsPowerMode.Performance)
        ];
        float segW = (w - 28f - 8f) / 3f;
        for (int i = 0; i < modes.Length; i++)
        {
            var r = new RectF(14f + i * (segW + 4f), y, segW, 28f);
            bool active = sys.PowerMode == modes[i].Mode;
            c.FillRoundedRect(r, 6f, active ? _palette.AccentSoftFill : (_hoveredId == $"flyout.bat.pm.{i}" ? _palette.HoverPillFill : _palette.SubtleControlFill));
            c.DrawText(modes[i].Label, r, active ? _palette.Accent : _palette.TextPrimary, 11f, TextFontRole.Primary, TextWeight.SemiBold, centerH: true);
            var m = modes[i].Mode;
            AddButtonHit($"flyout.bat.pm.{i}", r, 6f, () => { _systemStatus.SetPowerMode(m); _ = _systemStatus.RefreshAsync(); Repaint(); });
        }
        y += 38f;
        DrawDivider(c, w, ref y);

        c.DrawText("KEEP AWAKE (CAFFEINE)", new RectF(14f, y, w - 28f, 14f), _palette.TextMuted, 9.5f, TextFontRole.Primary, TextWeight.SemiBold);
        y += 20f;
        (string Label, TimeSpan? Dur, bool Disable)[] caffs =
        [
            ("Off", null, true),
            ("30m", TimeSpan.FromMinutes(30), false),
            ("1h", TimeSpan.FromHours(1), false),
            ("Forever", null, false)
        ];
        float cw = (w - 28f - 12f) / 4f;
        for (int i = 0; i < caffs.Length; i++)
        {
            var r = new RectF(14f + i * (cw + 4f), y, cw, 26f);
            bool active = caffs[i].Disable ? !_caffeine.IsActive : (_caffeine.IsActive && _caffeine.StatusLabel.Contains(caffs[i].Label, StringComparison.OrdinalIgnoreCase));
            c.FillRoundedRect(r, 6f, active ? _palette.AccentSoftFill : _palette.SubtleControlFill);
            c.DrawText(caffs[i].Label, r, active ? _palette.Accent : _palette.TextPrimary, 11f, TextFontRole.Primary, TextWeight.Medium, centerH: true);
            var spec = caffs[i];
            AddButtonHit($"flyout.bat.cf.{i}", r, 6f, () =>
            {
                if (spec.Disable) _caffeine.Disable();
                else _caffeine.SetDuration(spec.Dur);
                Repaint();
            });
        }
    }

    // -------------------------------------------------------------------------
    // 7. Clock, Calendar (ICS + Quick-Add + To-Dos), Timer & World Clocks
    // -------------------------------------------------------------------------
    private void PaintClockCalendar(Canvas2D c, float w, float h)
    {
        float y = 12f;
        var now = DateTime.Now;
        c.DrawText(now.ToString("HH:mm:ss"), new RectF(14f, y, 140f, 30f), _palette.TextPrimary, 24f, TextFontRole.Display, TextWeight.SemiBold, tabularNumerals: true);
        var dateRect = new RectF(156f, y + 6f, w - 170f, 20f);
        c.DrawText(now.ToString("ddd, MMM d"), dateRect, _palette.TextSecondary, 12f, TextFontRole.Primary, TextWeight.Medium, rightAlign: true);
        AddButtonHit("flyout.cal.copydate", dateRect, 6f, () =>
        {
            _clipboard.CopyText(now.ToString("yyyy-MM-dd"));
            _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE8C8", $"Copied {now:yyyy-MM-dd}", DurationMs: 1200));
        });
        y += 36f;
        DrawDivider(c, w, ref y);

        // Month navigation header
        var prevBtn = new RectF(14f, y, 24f, 22f);
        var nextBtn = new RectF(w - 38f, y, 24f, 22f);
        c.DrawIcon(CoveIconPaths.ChevronLeft, prevBtn.CenterX - 5f, prevBtn.CenterY - 5f, 10f, _palette.TextSecondary);
        c.DrawText(_calendarMonth.ToString("MMMM yyyy", CultureInfo.CurrentCulture), new RectF(40f, y, w - 80f, 22f), _palette.TextPrimary, 12.5f, TextFontRole.Display, TextWeight.SemiBold, centerH: true);
        c.DrawIcon(CoveIconPaths.ChevronRight, nextBtn.CenterX - 5f, nextBtn.CenterY - 5f, 10f, _palette.TextSecondary);
        AddButtonHit("flyout.cal.prev", prevBtn, 6f, () => { _calendarMonth = _calendarMonth.AddMonths(-1); Repaint(); });
        AddButtonHit("flyout.cal.next", nextBtn, 6f, () => { _calendarMonth = _calendarMonth.AddMonths(1); Repaint(); });
        y += 26f;

        // Day-of-week header
        string[] dows = ["Su", "Mo", "Tu", "We", "Th", "Fr", "Sa"];
        float cellW = (w - 28f) / 7f;
        for (int i = 0; i < 7; i++)
            c.DrawText(dows[i], new RectF(14f + i * cellW, y, cellW, 16f), _palette.TextMuted, 10f, TextFontRole.Primary, TextWeight.SemiBold, centerH: true);
        y += 18f;

        // Month grid (up to 6 rows)
        int firstDow = (int)_calendarMonth.DayOfWeek;
        int daysInMonth = DateTime.DaysInMonth(_calendarMonth.Year, _calendarMonth.Month);
        var monthEvents = _calendar.GetEventsInRange(_calendarMonth, _calendarMonth.AddMonths(1));
        var eventDays = new HashSet<int>(monthEvents.Select(e => e.StartLocal.Day));

        int totalCells = firstDow + daysInMonth;
        int rows = (totalCells + 6) / 7;
        for (int day = 1; day <= daysInMonth; day++)
        {
            int slot = firstDow + (day - 1);
            int row = slot / 7;
            int col = slot % 7;
            var dt = new DateTime(_calendarMonth.Year, _calendarMonth.Month, day);
            var cell = new RectF(14f + col * cellW + 4f, y + row * 24f, cellW - 8f, 22f);
            bool isToday = dt == DateTime.Today;
            bool isSelected = dt == _selectedDate;

            if (isToday)
                c.FillRoundedRect(cell, 6f, _palette.Accent);
            else if (isSelected)
                c.FillRoundedRect(cell, 6f, _palette.AccentSoftFill);

            RgbaColor fg = isToday ? _palette.AccentForeground : _palette.TextPrimary;
            c.DrawText(day.ToString(), cell, fg, 11f, TextFontRole.Primary, isToday ? TextWeight.SemiBold : TextWeight.Medium, tabularNumerals: true, centerH: true);
            if (eventDays.Contains(day))
                c.FillEllipse(cell.CenterX, cell.Bottom - 2.5f, 1.8f, 1.8f, isToday ? _palette.AccentForeground : _palette.Accent);

            var capturedDate = dt;
            AddButtonHit($"flyout.cal.day.{day}", cell, 6f, () => { _selectedDate = capturedDate; Repaint(); });
        }
        y += rows * 24f + 6f;
        DrawDivider(c, w, ref y);

        // Quick-Add Natural-Language Event Input
        var qaRect = new RectF(14f, y, w - 28f, 26f);
        c.FillRoundedRect(qaRect, 6f, _palette.SubtleControlFill);
        c.StrokeRoundedRect(qaRect, 6f, _focusedInputId == "quickadd" ? _palette.AccentBorder : _palette.Divider, 1f);
        _quickAddInput.Render(c, new RectF(qaRect.Left + 8f, qaRect.Top, qaRect.Width - 16f, qaRect.Height), _palette, 11.5f, TextFontRole.Primary);
        _localHits.Add(new HitNode("flyout.input.quickadd", ComposeLayers.Flyout, qaRect.Translate(_x, _y), CornerRadius: 6f, AcceptsFocus: true, Cursor: HitCursor.IBeam));
        y += 32f;

        // Events on selected date (up to 3)
        var dayEvents = _calendar.GetEventsInRange(_selectedDate, _selectedDate.AddDays(1).AddTicks(-1));
        if (dayEvents.Count == 0)
        {
            c.DrawText($"No events on {_selectedDate:MMM d}", new RectF(14f, y, w - 28f, 18f), _palette.TextMuted, 11f);
            y += 22f;
        }
        else
        {
            foreach (var ev in dayEvents.Take(3))
            {
                string t = ev.IsAllDay ? "All day" : ev.StartLocal.ToString("HH:mm");
                c.DrawText(t, new RectF(14f, y, 46f, 18f), _palette.Accent, 11f, TextFontRole.Primary, TextWeight.SemiBold, tabularNumerals: true);
                c.DrawText(ev.Title, new RectF(64f, y, w - 98f, 18f), _palette.TextPrimary, 11.5f);
                if (ev.IsLocal)
                {
                    var delR = new RectF(w - 30f, y, 16f, 18f);
                    c.DrawIcon(CoveIconPaths.Close, delR.CenterX - 4f, delR.CenterY - 4f, 8f, _palette.TextMuted);
                    string eid = ev.Id;
                    AddButtonHit($"flyout.cal.delev.{eid}", delR, 4f, () => { _calendar.DeleteLocalEvent(eid); Repaint(); });
                }
                y += 20f;
            }
        }

        DrawDivider(c, w, ref y);

        // Local To-Dos
        var todoBox = new RectF(14f, y, w - 28f, 24f);
        c.FillRoundedRect(todoBox, 6f, _palette.SubtleControlFill);
        c.StrokeRoundedRect(todoBox, 6f, _focusedInputId == "todo" ? _palette.AccentBorder : _palette.Divider, 1f);
        _todoInput.Render(c, new RectF(todoBox.Left + 8f, todoBox.Top, todoBox.Width - 16f, todoBox.Height), _palette, 11.5f, TextFontRole.Primary);
        _localHits.Add(new HitNode("flyout.input.todo", ComposeLayers.Flyout, todoBox.Translate(_x, _y), CornerRadius: 6f, AcceptsFocus: true, Cursor: HitCursor.IBeam));
        y += 28f;

        var todos = _calendar.GetTodos();
        for (int i = 0; i < Math.Min(3, todos.Count); i++)
        {
            var td = todos[i];
            var chk = new RectF(14f, y + 2f, 16f, 16f);
            c.StrokeRoundedRect(chk, 4f, td.IsCompleted ? _palette.Accent : _palette.TextMuted, 1.2f);
            if (td.IsCompleted) c.DrawIcon(CoveIconPaths.Check, chk.Left + 3f, chk.Top + 3f, 10f, _palette.Accent);
            c.DrawText(td.Title, new RectF(36f, y, w - 68f, 20f), td.IsCompleted ? _palette.TextMuted : _palette.TextPrimary, 11.5f);
            string tid = td.Id;
            AddButtonHit($"flyout.cal.td.{i}", new RectF(14f, y, w - 48f, 20f), 4f, () => { _calendar.ToggleTodo(tid); Repaint(); });

            var del = new RectF(w - 30f, y, 16f, 20f);
            c.DrawIcon(CoveIconPaths.Close, del.CenterX - 4f, del.CenterY - 4f, 8f, _palette.TextMuted);
            AddButtonHit($"flyout.cal.tddel.{i}", del, 4f, () => { _calendar.DeleteTodo(tid); Repaint(); });
            y += 22f;
        }

        // World Clocks footer
        float wy = h - 30f;
        c.FillRect(new RectF(14f, wy - 6f, w - 28f, 1f), _palette.Divider);
        var utcNow = DateTime.UtcNow;
        c.DrawText($"UTC {utcNow:HH:mm}  ·  NYC {utcNow.AddHours(-5):HH:mm}  ·  TYO {utcNow.AddHours(9):HH:mm}",
            new RectF(14f, wy, w - 28f, 20f), _palette.TextMuted, 10.5f, TextFontRole.Primary, TextWeight.Medium, tabularNumerals: true, centerH: true);
    }

    // -------------------------------------------------------------------------
    // 8. System Tray Overflow Flyout
    // -------------------------------------------------------------------------
    private void PaintSystemTray(Canvas2D c, float w, float h)
    {
        float y = 12f;
        c.DrawText("System Tray", new RectF(14f, y, w - 28f, 18f), _palette.TextPrimary, 13f, TextFontRole.Display, TextWeight.SemiBold);
        y += 24f;
        DrawDivider(c, w, ref y);

        var icons = _trayHost.GetIcons();
        if (icons.Count == 0)
        {
            c.DrawText("No background tray icons detected", new RectF(14f, y, w - 28f, 24f), _palette.TextMuted, 11.5f);
            return;
        }

        var pinned = new HashSet<string>(_settingsStore.Current.TopBar.PinnedTrayIcons, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < Math.Min(9, icons.Count); i++)
        {
            var icon = icons[i];
            var row = new RectF(8f, y, w - 16f, 30f);
            string rowId = $"flyout.tray.item.{i}";
            if (_hoveredId == rowId)
                c.FillRoundedRect(row, 6f, _palette.HoverPillFill);

            var bmp = icon.IconPngBytes is not null ? _loop.Graphics.IconCache.DecodeBytes(icon.IconPngBytes, 24) : null;
            if (bmp is not null)
                c.DrawBitmap(bmp, new RectF(row.Left + 8f, row.CenterY - 8f, 16f, 16f), cornerRadius: 3f);
            else
                c.DrawIcon(CoveIconPaths.Sparkles, row.Left + 8f, row.CenterY - 7f, 14f, _palette.TextSecondary);

            string label = string.IsNullOrWhiteSpace(icon.Tooltip) ? icon.ProcessName : icon.Tooltip;
            c.DrawText(label, new RectF(row.Left + 30f, row.Top, row.Width - 64f, row.Height), _palette.TextPrimary, 11.5f, TextFontRole.Primary, TextWeight.Medium);

            var capturedIcon = icon;
            _localHits.Add(new HitNode(rowId, ComposeLayers.Flyout, new RectF(row.Left, row.Top, row.Width - 32f, row.Height).Translate(_x, _y), CornerRadius: 6f, Cursor: HitCursor.Hand));
            _customPointerActions[rowId] = (btn, dbl, mx, my) =>
            {
                int sx = _host.Monitor.BoundsPx.Left + (int)MathF.Round(mx * _host.DpiScale);
                int sy = _host.Monitor.BoundsPx.Top + (int)MathF.Round(my * _host.DpiScale);
                _trayHost.SendClick(capturedIcon, rightClick: btn == PointerButton.Right, doubleClick: dbl, sx, sy);
                Close();
            };

            bool isPinned = pinned.Contains(icon.Key);
            var pinR = new RectF(row.Right - 26f, row.CenterY - 10f, 20f, 20f);
            c.DrawIcon(isPinned ? CoveIconPaths.Pin : CoveIconPaths.Unpin, pinR.CenterX - 5.5f, pinR.CenterY - 5.5f, 11f, isPinned ? _palette.Accent : _palette.TextMuted);
            AddButtonHit($"flyout.tray.pin.{i}", pinR, 5f, () =>
            {
                var cur = _settingsStore.Current;
                if (cur.TopBar.PinnedTrayIcons.Contains(capturedIcon.Key, StringComparer.OrdinalIgnoreCase))
                    cur.TopBar.PinnedTrayIcons.RemoveAll(k => string.Equals(k, capturedIcon.Key, StringComparison.OrdinalIgnoreCase));
                else
                    cur.TopBar.PinnedTrayIcons.Add(capturedIcon.Key);
                _settingsStore.Save(cur);
                _loop.MarkDirty(DirtyTopics.Tray);
                Repaint();
            });

            y += 32f;
        }
    }

    // -------------------------------------------------------------------------
    // 9. Telemetry & Top Processes Flyout
    // -------------------------------------------------------------------------
    private void PaintTelemetry(Canvas2D c, float w, float h)
    {
        float y = 12f;
        c.DrawText("System Activity", new RectF(14f, y, w - 28f, 18f), _palette.TextPrimary, 13f, TextFontRole.Display, TextWeight.SemiBold);
        y += 26f;

        float colW = (w - 28f) / 3f;
        DrawTelemetryStat(c, new RectF(14f, y, colW, 38f), "CPU", $"{_telSnap.CpuPercent}%");
        DrawTelemetryStat(c, new RectF(14f + colW, y, colW, 38f), "RAM", $"{_telSnap.RamUsedGb:0.1}/{_telSnap.RamTotalGb:0}G");
        DrawTelemetryStat(c, new RectF(14f + colW * 2f, y, colW, 38f), "DOWN", $"{_telSnap.DownloadKbps:0} KB/s");
        y += 46f;
        DrawDivider(c, w, ref y);

        c.DrawText("TOP PROCESSES", new RectF(14f, y, w - 28f, 14f), _palette.TextMuted, 9.5f, TextFontRole.Primary, TextWeight.SemiBold);
        y += 18f;

        for (int i = 0; i < Math.Min(6, _topProcs.Count); i++)
        {
            var p = _topProcs[i];
            var row = new RectF(10f, y, w - 20f, 28f);
            c.DrawText(p.Name, new RectF(row.Left + 4f, row.Top, row.Width - 96f, row.Height), _palette.TextPrimary, 11.5f, TextFontRole.Primary, TextWeight.Medium);
            c.DrawText($"{p.MemoryMb:0} MB", new RectF(row.Right - 92f, row.Top, 60f, row.Height), _palette.TextMuted, 11f, TextFontRole.Primary, TextWeight.Medium, tabularNumerals: true, rightAlign: true);

            var killR = new RectF(row.Right - 24f, row.CenterY - 10f, 20f, 20f);
            string kid = $"flyout.tel.kill.{i}";
            if (_hoveredId == kid) c.FillRoundedRect(killR, 5f, _palette.StateDangerSoftFill);
            c.DrawIcon(CoveIconPaths.Close, killR.CenterX - 4.5f, killR.CenterY - 4.5f, 9f, _hoveredId == kid ? _palette.StateDanger : _palette.TextMuted);
            int pid = p.ProcessId;
            AddButtonHit(kid, killR, 5f, () => { _telemetry.TryKillProcess(pid); RefreshTelemetrySnapshotAsync(); });
            y += 30f;
        }
    }

    // -------------------------------------------------------------------------
    // 10. AI Usage Flyout
    // -------------------------------------------------------------------------
    private void PaintAiUsage(Canvas2D c, float w, float h)
    {
        float y = 12f;
        c.DrawText("AI Plan Limits", new RectF(14f, y, w - 60f, 18f), _palette.TextPrimary, 13f, TextFontRole.Display, TextWeight.SemiBold);
        var refBtn = new RectF(w - 36f, y - 2f, 22f, 22f);
        c.DrawIcon(CoveIconPaths.Refresh, refBtn.CenterX - 6f, refBtn.CenterY - 6f, 12f, _palette.TextSecondary);
        AddButtonHit("flyout.ai.refresh", refBtn, 6f, () =>
            _ = _aiUsage.RefreshAsync().ContinueWith(_ => _loop.Post(Repaint), TaskScheduler.Default));
        y += 26f;
        DrawDivider(c, w, ref y);

        var accounts = _aiUsage.Accounts;
        if (accounts.Count == 0)
        {
            c.DrawText("No AI usage providers found.", new RectF(14f, y, w - 28f, 20f), _palette.TextMuted, 11.5f);
            return;
        }

        foreach (var acc in accounts.Take(4))
        {
            c.DrawText($"{acc.Name} ({acc.Provider})", new RectF(14f, y, w - 28f, 18f), _palette.TextPrimary, 12f, TextFontRole.Primary, TextWeight.SemiBold);
            y += 20f;
            foreach (var win in acc.Windows.Take(2))
            {
                double pct = _settingsStore.Current.AiUsage.ShowUsedInsteadOfRemaining ? win.UsedPercent : win.RemainingPercent;
                c.DrawText(win.Label, new RectF(14f, y, 120f, 16f), _palette.TextSecondary, 10.5f);
                c.DrawText($"{pct:0}%", new RectF(w - 60f, y, 46f, 16f), _palette.TextPrimary, 10.5f, TextFontRole.Primary, TextWeight.SemiBold, tabularNumerals: true, rightAlign: true);
                var bar = new RectF(14f, y + 17f, w - 28f, 5f);
                c.FillRoundedRect(bar, 2.5f, _palette.SubtleControlFill);
                RgbaColor col = win.RemainingPercent < 10 ? _palette.StateDanger : (win.RemainingPercent < 25 ? _palette.StateWarning : _palette.Accent);
                c.FillRoundedRect(new RectF(bar.Left, bar.Top, bar.Width * Math.Clamp((float)(pct / 100.0), 0f, 1f), bar.Height), 2.5f, col);
                y += 26f;
            }
        }
    }

    // -------------------------------------------------------------------------
    // Shared Painting Helpers
    // -------------------------------------------------------------------------
    private void DrawMenuRow(Canvas2D c, string id, string icon, string label, string? hint, ref float y, float w, Action onClick, bool danger = false)
    {
        var r = new RectF(6f, y, w - 12f, 26f);
        if (_hoveredId == id)
            c.FillRoundedRect(r, 6f, danger ? _palette.StateDangerSoftFill : _palette.HoverPillFill);

        RgbaColor fg = danger ? _palette.StateDanger : _palette.TextPrimary;
        c.DrawIcon(icon, r.Left + 8f, r.CenterY - 6.5f, 13f, danger ? _palette.StateDanger : _palette.TextSecondary);
        float labelW = string.IsNullOrEmpty(hint) ? r.Width - 36f : r.Width - 96f;
        c.DrawText(label, new RectF(r.Left + 28f, r.Top, labelW, r.Height), fg, 12f, TextFontRole.Primary, TextWeight.Medium);
        if (!string.IsNullOrEmpty(hint))
            c.DrawText(hint, new RectF(r.Right - 66f, r.Top, 58f, r.Height), _palette.TextMuted, 10f, TextFontRole.Mono, TextWeight.Regular, rightAlign: true);

        AddButtonHit(id, r, 6f, onClick);
        y += 27f;
    }

    private void DrawToggleTile(Canvas2D c, string id, RectF r, string icon, string title, string sub, bool active, Action onClick)
    {
        bool hover = _hoveredId == id;
        c.FillRoundedRect(r, 8f, hover ? _palette.HoverPillFill : _palette.SubtleControlFill);
        c.StrokeRoundedRect(r, 8f, active ? _palette.AccentBorder : _palette.Divider, 1f);

        var circle = new RectF(r.Left + 10f, r.CenterY - 13f, 26f, 26f);
        c.FillRoundedRect(circle, 13f, active ? _palette.Accent : _palette.HoverPillFill);
        c.DrawIcon(icon, circle.CenterX - 6.5f, circle.CenterY - 6.5f, 13f, active ? _palette.AccentForeground : _palette.TextPrimary);

        c.DrawText(title, new RectF(circle.Right + 8f, r.Top + 8f, r.Right - circle.Right - 14f, 16f), _palette.TextPrimary, 12f, TextFontRole.Primary, TextWeight.SemiBold);
        c.DrawText(sub, new RectF(circle.Right + 8f, r.Top + 24f, r.Right - circle.Right - 14f, 15f), _palette.TextMuted, 10.5f);
        AddButtonHit(id, r, 8f, onClick);
    }

    private void DrawCapsuleSlider(Canvas2D c, string id, string title, string icon, float val01, string readout, ref float y, float w, Action<float> onSet)
    {
        c.DrawText(title, new RectF(14f, y, w - 70f, 16f), _palette.TextSecondary, 11f, TextFontRole.Primary, TextWeight.SemiBold);
        c.DrawText(readout, new RectF(w - 60f, y, 46f, 16f), _palette.TextPrimary, 11f, TextFontRole.Primary, TextWeight.SemiBold, tabularNumerals: true, rightAlign: true);
        y += 20f;

        var track = new RectF(14f, y, w - 28f, 24f);
        c.FillRoundedRect(track, 12f, _palette.SubtleControlFill);
        c.StrokeRoundedRect(track, 12f, _palette.Divider, 1f);

        float clamped = Math.Clamp(val01, 0f, 1f);
        float fillW = MathF.Max(24f, track.Width * clamped);
        if (clamped > 0.005f)
            c.FillRoundedRect(new RectF(track.Left, track.Top, fillW, track.Height), 12f, _palette.Accent);

        c.DrawIcon(icon, track.Left + 7f, track.CenterY - 6f, 12f, clamped > 0.08f ? _palette.AccentForeground : _palette.TextSecondary);
        AddSliderHit(id, track, onSet);
        y += 28f;
    }

    private void DrawPillAction(Canvas2D c, string id, RectF r, string icon, string label, bool active, Action onClick)
    {
        c.FillRoundedRect(r, 6f, active ? _palette.StateDangerSoftFill : (_hoveredId == id ? _palette.HoverPillFill : _palette.SubtleControlFill));
        c.DrawIcon(icon, r.Left + 10f, r.CenterY - 6f, 12f, active ? _palette.StateDanger : _palette.TextSecondary);
        c.DrawText(label, new RectF(r.Left + 26f, r.Top, r.Width - 32f, r.Height), active ? _palette.StateDanger : _palette.TextPrimary, 11f, TextFontRole.Primary, TextWeight.Medium);
        AddButtonHit(id, r, 6f, onClick);
    }

    private void DrawTelemetryStat(Canvas2D c, RectF r, string label, string value)
    {
        c.DrawText(label, new RectF(r.Left, r.Top, r.Width, 14f), _palette.TextMuted, 9.5f, TextFontRole.Primary, TextWeight.SemiBold, centerH: true);
        c.DrawText(value, new RectF(r.Left, r.Top + 16f, r.Width, 20f), _palette.TextPrimary, 13f, TextFontRole.Display, TextWeight.SemiBold, tabularNumerals: true, centerH: true);
    }

    private void DrawDivider(Canvas2D c, float w, ref float y)
    {
        c.FillRect(new RectF(12f, y + 3f, w - 24f, 1f), _palette.Divider);
        y += 9f;
    }

    private void AddButtonHit(string id, RectF localRect, float radius, Action onClick)
    {
        _clickActions[id] = onClick;
        _localHits.Add(new HitNode(id, ComposeLayers.Flyout, localRect.Translate(_x, _y), CornerRadius: radius, Cursor: HitCursor.Hand));
    }

    private void AddSliderHit(string id, RectF localRect, Action<float> onSet)
    {
        _sliders[id] = (localRect, onSet);
        _localHits.Add(new HitNode(id, ComposeLayers.Flyout, localRect.Translate(_x, _y), CornerRadius: localRect.Height * 0.5f, Cursor: HitCursor.Hand));
    }

    private void RefreshAudioData()
    {
        try
        {
            _audioOutputs = _audioDevices.GetOutputDevices();
            _audioSessions = _audio.GetSessions();
        }
        catch { }
    }

    private void RefreshTelemetrySnapshotAsync()
    {
        _ = Task.Run(() =>
        {
            try
            {
                var snap = _telemetry.Sample();
                var procs = _activeKind == "telemetry" ? _telemetry.GetTopProcesses(6) : Array.Empty<TopProcessInfo>();
                _loop.Post(() =>
                {
                    _telSnap = snap;
                    if (procs.Count > 0) _topProcs = procs;
                    if (_activeKind is "control-center" or "telemetry")
                        Repaint();
                });
            }
            catch { }
        });
    }

    private void StartLiveRefreshIfNeeded(string kind)
    {
        _loop.StopTimer(ref _liveRefreshTimer);
        if (kind == "clock-calendar")
            _liveRefreshTimer = _loop.StartTimer(1000, Repaint);
        else if (kind is "control-center" or "telemetry")
            _liveRefreshTimer = _loop.StartTimer(1800, RefreshTelemetrySnapshotAsync);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Close();
        _loop.StopTimer(ref _caretTimer);
        _loop.StopTimer(ref _liveRefreshTimer);
        _surface.Dispose();
        _glass.Dispose();
    }
}
