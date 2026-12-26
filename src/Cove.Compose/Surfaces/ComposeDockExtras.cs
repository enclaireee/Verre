using Cove.Compose.Host;
using Cove.Compose.Primitives;
using Cove.Compose.Rendering;
using Cove.Core.Compose;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.Core.Dock;
using Cove.Core.Icons;
using Cove.Core.Physics;
using Cove.Core.Theme;

namespace Cove.Compose.Surfaces;

/// <summary>
/// Live DwmRegisterThumbnail window preview popup anchored above a hovered Dock icon.
/// Supports up to 5 live thumbnail cards, click-to-focus, header x close, drag-preview-out
/// to reposition the window across monitors (Esc cancels), and inline SMTC media transport controls.
/// </summary>
public sealed class ComposeDockPreviewSurface : IDisposable
{
    private const string HitPrefix = "dockprev.";
    private const float CardWidth = 196f;
    private const float CardHeight = 138f;
    private const float HeaderHeight = 28f;
    private const float PreviewWidth = 184f;
    private const float PreviewHeight = 100f;
    private const float CardGap = 8f;
    private const float Pad = 10f;
    private const float MediaBarHeight = 36f;
    private const int MaxCards = 5;

    private readonly ComposeAppLoop _loop;
    private readonly MonitorHost _host;
    private readonly IRunningAppsService _runningApps;
    private readonly IMediaService _media;
    private readonly DwmThumbnailHost _thumbHost;
    private readonly Action _onPointerEntered;
    private readonly Action _onPointerLeft;
    private readonly Action _onDismissed;

    private readonly GlassSurfaceNode _glass;
    private readonly PaintedSurface _surface;
    private readonly List<DockWindowItem> _cards = new(MaxCards);
    private readonly List<HitNode> _localHits = new(20);

    private CoveThemePalette _palette;
    private DockAppInfo? _app;
    private bool _showMediaBar;
    private bool _isOpen;
    private bool _pointerInside;
    private string? _hoveredId;
    private float _x, _y, _w, _h;

    // Drag-card-out to move window
    private nint _dragCandidateHwnd;
    private float _dragStartX, _dragStartY;
    private bool _isHauling;
    private bool _disposed;

    public bool IsOpen => _isOpen;
    public bool IsHauling => _isHauling;

    public ComposeDockPreviewSurface(
        ComposeAppLoop loop,
        MonitorHost host,
        IRunningAppsService runningApps,
        IMediaService media,
        DwmThumbnailHost thumbHost,
        CoveThemePalette palette,
        Action onPointerEntered,
        Action onPointerLeft,
        Action onDismissed)
    {
        _loop = loop;
        _host = host;
        _runningApps = runningApps;
        _media = media;
        _thumbHost = thumbHost;
        _palette = palette;
        _onPointerEntered = onPointerEntered;
        _onPointerLeft = onPointerLeft;
        _onDismissed = onDismissed;

        _glass = new GlassSurfaceNode(_loop.Graphics, GlassBackdropMode.HostAcrylic, withMicroGrain: false, dpiScale: _host.DpiScale);
        _glass.SetVisible(false);
        _surface = new PaintedSurface(_loop.Graphics, 400, 180, _host.DpiScale);
        _glass.ContentContainer.Children.InsertAtTop(_surface.Visual);
        _host.GetLayer(ComposeLayers.Flyout).Children.InsertAtTop(_glass.RootVisual);
        ApplyTheme(_palette);
    }

    public void ApplyTheme(CoveThemePalette palette)
    {
        _palette = palette;
        _glass.ApplyTheme(palette, palette.GlassFlyoutFill, 24f);
        if (_isOpen) RepaintAndSyncThumbs();
    }

    public void SetDpiScale(float dpiScale)
    {
        _glass.SetDpiScale(dpiScale);
        if (_isOpen) RepaintAndSyncThumbs();
    }

    public void ShowForApp(DockAppInfo app, float anchorXDip, float dockTopYDip, bool allowMediaControls)
    {
        if (_disposed) return;
        UnregisterThumbs();
        _app = app;
        _cards.Clear();

        if (app.Windows is { Count: > 0 } wins)
        {
            for (int i = 0; i < Math.Min(MaxCards, wins.Count); i++)
                _cards.Add(wins[i]);
        }
        else
        {
            for (int i = 0; i < Math.Min(MaxCards, app.WindowHandles.Count); i++)
                _cards.Add(new DockWindowItem(app.WindowHandles[i], app.Name, app.IsFocused, false));
        }

        if (_cards.Count == 0)
        {
            Hide();
            return;
        }

        _showMediaBar = allowMediaControls && DockMediaMatcher.Matches(app, _media.Current);
        _w = Pad * 2f + _cards.Count * CardWidth + (_cards.Count - 1) * CardGap;
        _h = Pad * 2f + CardHeight + (_showMediaBar ? MediaBarHeight + 8f : 0f);
        _x = Math.Clamp(anchorXDip - _w * 0.5f, 8f, MathF.Max(8f, _host.WidthDip - _w - 8f));
        _y = MathF.Max(8f, dockTopYDip - _h - 10f);

        _isOpen = true;
        _glass.SetVisible(true);
        _glass.SnapBoundsDip(_x, _y + 6f, _w, _h, 10f);
        _glass.SnapOpacity(0f);
        _glass.AnimateBoundsDip(_x, _y, _w, _h, 10f, SpringConfig.FlyoutOpen);
        _glass.AnimateOpacity(1f, SpringConfig.FlyoutOpen);

        RepaintAndSyncThumbs();
    }

    public void Hide()
    {
        if (!_isOpen) return;
        _isOpen = false;
        _pointerInside = false;
        CancelHaul();
        UnregisterThumbs();
        _glass.SetVisible(false);
        _host.HitTree.RemoveByPrefix(HitPrefix);
        _host.RebuildInputRegion();
        _onDismissed();
    }

    public void CancelHaul()
    {
        if (_isHauling)
        {
            _isHauling = false;
            _host.SetInputCapture(null);
        }
        _dragCandidateHwnd = 0;
    }

    public bool HandleHover(HoverTransition t)
    {
        if (!_isOpen) return false;
        bool inside = t.Current?.Id is { } id && id.StartsWith(HitPrefix, StringComparison.Ordinal);
        if (inside != _pointerInside)
        {
            _pointerInside = inside;
            if (inside) _onPointerEntered();
            else _onPointerLeft();
        }
        string? next = inside ? t.Current?.Id : null;
        if (!string.Equals(_hoveredId, next, StringComparison.Ordinal))
        {
            _hoveredId = next;
            RepaintAndSyncThumbs();
        }
        return inside;
    }

    public bool HandlePointerDown(PointerEvent e)
    {
        if (!_isOpen || e.Target is null || !e.Target.Id.StartsWith(HitPrefix, StringComparison.Ordinal))
            return false;

        string id = e.Target.Id;
        if (e.Button != PointerButton.Left) return true;

        if (id == "dockprev.media.prev") { _ = _media.PreviousAsync(); return true; }
        if (id == "dockprev.media.play") { _ = _media.TogglePlayPauseAsync(); RepaintAndSyncThumbs(); return true; }
        if (id == "dockprev.media.next") { _ = _media.NextAsync(); return true; }

        if (id.StartsWith("dockprev.close.", StringComparison.Ordinal) &&
            int.TryParse(id.AsSpan("dockprev.close.".Length), out int cIdx) &&
            cIdx >= 0 && cIdx < _cards.Count)
        {
            _runningApps.CloseWindow(_cards[cIdx].Handle);
            _cards.RemoveAt(cIdx);
            if (_cards.Count == 0) Hide();
            else RepaintAndSyncThumbs();
            return true;
        }

        if (id.StartsWith("dockprev.card.", StringComparison.Ordinal) &&
            int.TryParse(id.AsSpan("dockprev.card.".Length), out int idx) &&
            idx >= 0 && idx < _cards.Count)
        {
            _dragCandidateHwnd = _cards[idx].Handle;
            _dragStartX = e.XDip;
            _dragStartY = e.YDip;
            _isHauling = false;
            return true;
        }

        return true;
    }

    public bool HandlePointerMove(float xDip, float yDip)
    {
        if (!_isOpen || _dragCandidateHwnd == 0) return false;
        if (!_isHauling)
        {
            float dx = xDip - _dragStartX;
            float dy = yDip - _dragStartY;
            if (dx * dx + dy * dy >= 144f) // 12px drag threshold
            {
                _isHauling = true;
                _host.SetInputCapture("dockprev.body");
            }
        }
        return _isHauling;
    }

    public bool HandlePointerUp(PointerEvent e)
    {
        if (!_isOpen || _dragCandidateHwnd == 0) return false;
        nint hwnd = _dragCandidateHwnd;
        _dragCandidateHwnd = 0;

        if (_isHauling)
        {
            _isHauling = false;
            _host.SetInputCapture(null);
            int sx = _host.Monitor.BoundsPx.Left + (int)MathF.Round(e.XDip * _host.DpiScale);
            int sy = _host.Monitor.BoundsPx.Top + (int)MathF.Round(e.YDip * _host.DpiScale);
            _runningApps.MoveWindowToScreenPoint(hwnd, sx, sy);
            Hide();
            return true;
        }

        _runningApps.ActivateWindow(hwnd);
        Hide();
        return true;
    }

    private void RepaintAndSyncThumbs()
    {
        if (!_isOpen || _disposed) return;
        _localHits.Clear();
        UnregisterThumbs();

        _surface.Paint(_w, _h, _host.DpiScale, (c, w, h) =>
        {
            c.Clear();

            for (int i = 0; i < _cards.Count; i++)
            {
                var win = _cards[i];
                float cx = Pad + i * (CardWidth + CardGap);
                var cardRect = new RectF(cx, Pad, CardWidth, CardHeight);
                bool hoverCard = _hoveredId == $"dockprev.card.{i}";
                c.FillRoundedRect(cardRect, 6f, hoverCard ? _palette.HoverPillFill : _palette.GlassCardFill);
                c.StrokeRoundedRect(cardRect, 6f, win.IsFocused ? _palette.AccentBorder : _palette.Divider, 1f);

                // Header strip (above DWM thumbnail rect -> zero Z-order overlap!)
                c.DrawText(string.IsNullOrWhiteSpace(win.Title) ? (_app?.Name ?? "Window") : win.Title,
                    new RectF(cx + 8f, Pad + 4f, CardWidth - 32f, 20f),
                    _palette.TextPrimary, 11f, TextFontRole.Primary, TextWeight.Medium);

                var closeRect = new RectF(cardRect.Right - 22f, Pad + 4f, 18f, 18f);
                bool hoverClose = _hoveredId == $"dockprev.close.{i}";
                if (hoverClose)
                    c.FillRoundedRect(closeRect, 4f, _palette.StateDangerSoftFill);
                c.DrawIcon(CoveIconPaths.Close, closeRect.CenterX - 4.5f, closeRect.CenterY - 4.5f, 9f, hoverClose ? _palette.StateDanger : _palette.TextMuted);

                // Preview frame (live DwmRegisterThumbnail renders above this painted frame!)
                var thumbBox = new RectF(cx + 6f, Pad + HeaderHeight, PreviewWidth, PreviewHeight);
                c.FillRoundedRect(thumbBox, 5f, _palette.SubtleControlFill);

                var monThumbBox = thumbBox.Translate(_x, _y);
                string slotKey = $"dockprev.{i}";
                bool liveOk = !win.IsMinimized && _thumbHost.TryRegister(slotKey, win.Handle, out _, out _);
                if (liveOk)
                {
                    var fitted = _thumbHost.ComputeFittedRectDip(slotKey, monThumbBox);
                    _thumbHost.UpdateDip(slotKey, fitted, _host.DpiScale, 255);
                }
                else
                {
                    // Clean fallback icon for minimized / cloaked windows
                    c.DrawIcon(CoveIconPaths.ExternalWindow, thumbBox.CenterX - 11f, thumbBox.CenterY - 11f, 22f, _palette.TextMuted);
                }

                _localHits.Add(new HitNode($"dockprev.card.{i}", ComposeLayers.Flyout, cardRect.Translate(_x, _y), CornerRadius: 6f, Cursor: HitCursor.Hand));
                _localHits.Add(new HitNode($"dockprev.close.{i}", ComposeLayers.Flyout, closeRect.Translate(_x, _y), CornerRadius: 4f, Cursor: HitCursor.Hand));
            }

            if (_showMediaBar)
            {
                float my = Pad + CardHeight + 8f;
                c.FillRect(new RectF(Pad, my - 4f, w - Pad * 2f, 1f), _palette.Divider);
                var snap = _media.Current;
                c.DrawText(snap.Title, new RectF(Pad + 2f, my, w - Pad * 2f - 104f, 16f), _palette.TextPrimary, 11.5f, TextFontRole.Primary, TextWeight.SemiBold);
                c.DrawText(snap.Artist, new RectF(Pad + 2f, my + 16f, w - Pad * 2f - 104f, 14f), _palette.TextMuted, 10f);

                float bx = w - Pad - 94f;
                PaintMediaBtn(c, "dockprev.media.prev", new RectF(bx, my + 3f, 26f, 26f), CoveIconPaths.PrevFilled);
                PaintMediaBtn(c, "dockprev.media.play", new RectF(bx + 32f, my + 3f, 28f, 26f), snap.IsPlaying ? CoveIconPaths.PauseFilled : CoveIconPaths.PlayFilled);
                PaintMediaBtn(c, "dockprev.media.next", new RectF(bx + 66f, my + 3f, 26f, 26f), CoveIconPaths.NextFilled);
            }
        });

        _host.HitTree.RemoveByPrefix(HitPrefix);
        _host.HitTree.Add(new HitNode("dockprev.body", ComposeLayers.Flyout, new RectF(_x, _y, _w, _h), CornerRadius: 10f));
        foreach (var hn in _localHits)
            _host.HitTree.Add(hn);
        _host.RebuildInputRegion();
    }

    private void PaintMediaBtn(Canvas2D c, string id, RectF rect, string icon)
    {
        if (_hoveredId == id)
            c.FillRoundedRect(rect, 6f, _palette.HoverPillFill);
        c.DrawIcon(icon, rect.CenterX - 5.5f, rect.CenterY - 5.5f, 11f, _palette.TextPrimary, filled: true);
        _localHits.Add(new HitNode(id, ComposeLayers.Flyout, rect.Translate(_x, _y), CornerRadius: 6f, Cursor: HitCursor.Hand));
    }

    private void UnregisterThumbs()
    {
        for (int i = 0; i < MaxCards; i++)
            _thumbHost.Unregister($"dockprev.{i}");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Hide();
        _surface.Dispose();
        _glass.Dispose();
    }
}

/// <summary>
/// Nested-blur Cove Indirect Glass context menu anchored above a right-clicked Dock icon.
/// Uses GlassBackdropMode.NestedAcrylic (CompositionBackdropBrush) for crisp menus over panels.
/// </summary>
public sealed class ComposeDockContextMenu : IDisposable
{
    private const string HitPrefix = "dockctx.";
    private const float MenuWidth = 248f;
    private const float RowHeight = 30f;

    private readonly record struct MenuAction(string Label, string Icon, bool IsDanger, Action Execute);

    private readonly ComposeAppLoop _loop;
    private readonly MonitorHost _host;
    private readonly IRunningAppsService _runningApps;
    private readonly ISettingsStore _settingsStore;
    private readonly Action _onSettingsMutated;
    private readonly Action _onDismissed;

    private readonly GlassSurfaceNode _glass;
    private readonly PaintedSurface _surface;
    private readonly List<MenuAction> _actions = new(12);

    private CoveThemePalette _palette;
    private DockAppInfo? _app;
    private int _selectedIndex = -1;
    private bool _isOpen;
    private float _x, _y, _h;
    private bool _disposed;

    public bool IsOpen => _isOpen;

    public ComposeDockContextMenu(
        ComposeAppLoop loop,
        MonitorHost host,
        IRunningAppsService runningApps,
        ISettingsStore settingsStore,
        CoveThemePalette palette,
        Action onSettingsMutated,
        Action onDismissed)
    {
        _loop = loop;
        _host = host;
        _runningApps = runningApps;
        _settingsStore = settingsStore;
        _palette = palette;
        _onSettingsMutated = onSettingsMutated;
        _onDismissed = onDismissed;

        _glass = new GlassSurfaceNode(_loop.Graphics, GlassBackdropMode.NestedAcrylic, withMicroGrain: false, dpiScale: _host.DpiScale);
        _glass.SetVisible(false);
        _surface = new PaintedSurface(_loop.Graphics, (int)MenuWidth, 240, _host.DpiScale);
        _glass.ContentContainer.Children.InsertAtTop(_surface.Visual);
        _host.GetLayer(ComposeLayers.NestedMenu).Children.InsertAtTop(_glass.RootVisual);
        ApplyTheme(_palette);
    }

    public void ApplyTheme(CoveThemePalette palette)
    {
        _palette = palette;
        _glass.ApplyTheme(palette, palette.ContextMenuFill, 18f);
        if (_isOpen) Repaint();
    }

    public void SetDpiScale(float dpiScale)
    {
        _glass.SetDpiScale(dpiScale);
        if (_isOpen) Repaint();
    }

    public void ShowForApp(DockAppInfo app, float anchorXDip, float dockTopYDip)
    {
        _app = app;
        _actions.Clear();

        if (app.Windows is { Count: > 0 } wins)
        {
            foreach (var w in wins.Take(4))
            {
                nint hwnd = w.Handle;
                string title = string.IsNullOrWhiteSpace(w.Title) ? app.Name : w.Title;
                _actions.Add(new MenuAction(title, CoveIconPaths.ExternalWindow, false, () => _runningApps.ActivateWindow(hwnd)));
            }
        }

        _actions.Add(new MenuAction("Open New Window", CoveIconPaths.Plus, false, () => _runningApps.LaunchNewInstance(app)));

        bool pinned = app.IsPinned;
        _actions.Add(new MenuAction(pinned ? "Unpin from Dock" : "Pin to Dock", pinned ? CoveIconPaths.Unpin : CoveIconPaths.Pin, false, () =>
        {
            var cur = _settingsStore.Current;
            if (pinned)
                cur.Dock.PinnedApps.RemoveAll(p => string.Equals(p.Id, app.Id, StringComparison.OrdinalIgnoreCase) || string.Equals(p.ExecutablePath, app.ExecutablePath, StringComparison.OrdinalIgnoreCase));
            else
                cur.Dock.PinnedApps.Add(new PinnedAppEntry(app.Id, app.Name, app.ExecutablePath, app.Arguments));
            _settingsStore.Save(cur);
            _onSettingsMutated();
        }));

        if (app.IsRunning)
            _actions.Add(new MenuAction("Close All Windows", CoveIconPaths.Close, true, () => _runningApps.CloseAllWindows(app)));

        _h = 44f + _actions.Count * RowHeight + 12f;
        _x = Math.Clamp(anchorXDip - MenuWidth * 0.5f, 8f, MathF.Max(8f, _host.WidthDip - MenuWidth - 8f));
        _y = MathF.Max(8f, dockTopYDip - _h - 10f);
        _selectedIndex = -1;
        _isOpen = true;

        _glass.SetVisible(true);
        _glass.SnapBoundsDip(_x, _y + 6f, MenuWidth, _h, 8f);
        _glass.SnapOpacity(0f);
        _glass.AnimateBoundsDip(_x, _y, MenuWidth, _h, 8f, SpringConfig.FlyoutOpen);
        _glass.AnimateOpacity(1f, SpringConfig.FlyoutOpen);

        Repaint();
    }

    public void Hide()
    {
        if (!_isOpen) return;
        _isOpen = false;
        _glass.SetVisible(false);
        _host.HitTree.RemoveByPrefix(HitPrefix);
        _host.RebuildInputRegion();
        _onDismissed();
    }

    public bool HandleHover(HoverTransition t)
    {
        if (!_isOpen) return false;
        if (t.Current?.Id is { } id && id.StartsWith("dockctx.row.", StringComparison.Ordinal) &&
            int.TryParse(id.AsSpan("dockctx.row.".Length), out int idx))
        {
            if (_selectedIndex != idx)
            {
                _selectedIndex = idx;
                Repaint();
            }
            return true;
        }
        return t.Current?.Id == "dockctx.body";
    }

    public bool HandlePointerDown(PointerEvent e)
    {
        if (!_isOpen) return false;
        if (e.Target?.Id is { } id && id.StartsWith("dockctx.row.", StringComparison.Ordinal) &&
            int.TryParse(id.AsSpan("dockctx.row.".Length), out int idx) &&
            idx >= 0 && idx < _actions.Count)
        {
            var act = _actions[idx].Execute;
            Hide();
            act();
            return true;
        }
        return e.Target?.Id == "dockctx.body";
    }

    public bool HandleKeyDown(KeyInputEvent e)
    {
        if (!_isOpen) return false;
        if (e.VirtualKey == 0x1B) { Hide(); return true; }
        if (e.VirtualKey == 0x26 && _actions.Count > 0) // Up
        {
            _selectedIndex = _selectedIndex <= 0 ? _actions.Count - 1 : _selectedIndex - 1;
            Repaint();
            return true;
        }
        if (e.VirtualKey == 0x28 && _actions.Count > 0) // Down
        {
            _selectedIndex = (_selectedIndex + 1) % _actions.Count;
            Repaint();
            return true;
        }
        if (e.VirtualKey == 0x0D && _selectedIndex >= 0 && _selectedIndex < _actions.Count) // Enter
        {
            var act = _actions[_selectedIndex].Execute;
            Hide();
            act();
            return true;
        }
        return false;
    }

    private void Repaint()
    {
        if (!_isOpen || _disposed) return;

        _host.HitTree.RemoveByPrefix(HitPrefix);
        _host.HitTree.Add(new HitNode("dockctx.body", ComposeLayers.NestedMenu, new RectF(_x, _y, MenuWidth, _h), CornerRadius: 8f));

        _surface.Paint(MenuWidth, _h, _host.DpiScale, (c, w, h) =>
        {
            c.Clear();
            c.DrawText(_app?.Name ?? "Application", new RectF(12f, 10f, w - 24f, 20f), _palette.TextPrimary, 12.5f, TextFontRole.Display, TextWeight.SemiBold);
            c.FillRect(new RectF(10f, 36f, w - 20f, 1f), _palette.Divider);

            float ry = 42f;
            for (int i = 0; i < _actions.Count; i++)
            {
                var act = _actions[i];
                var r = new RectF(6f, ry, w - 12f, RowHeight);
                if (i == _selectedIndex)
                    c.FillRoundedRect(r, 6f, act.IsDanger ? _palette.StateDangerSoftFill : _palette.HoverPillFill);

                var fg = act.IsDanger ? _palette.StateDanger : _palette.TextPrimary;
                c.DrawIcon(act.Icon, r.Left + 8f, r.CenterY - 6.5f, 13f, act.IsDanger ? _palette.StateDanger : _palette.TextSecondary);
                c.DrawText(act.Label, new RectF(r.Left + 28f, r.Top, r.Width - 36f, r.Height), fg, 12f, TextFontRole.Primary, TextWeight.Medium);

                _host.HitTree.Add(new HitNode($"dockctx.row.{i}", ComposeLayers.NestedMenu, r.Translate(_x, _y), CornerRadius: 6f, Cursor: HitCursor.Hand));
                ry += RowHeight;
            }
        });

        _host.RebuildInputRegion();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Hide();
        _surface.Dispose();
        _glass.Dispose();
    }
}
