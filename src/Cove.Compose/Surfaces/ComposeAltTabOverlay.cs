using Cove.Compose.Host;
using Cove.Compose.Primitives;
using Cove.Compose.Rendering;
using Cove.Core.Compose;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.Core.Icons;
using Cove.Core.Physics;
using Cove.Core.Theme;
using Cove.Core.Workspaces;

namespace Cove.Compose.Surfaces;

/// <summary>
/// Composition-native Cove Indirect Glass Alt+Tab &amp; Alt+` window switcher.
/// Combines a HostAcrylic GlassSurfaceNode, live DwmRegisterThumbnail overlays with horizontal
/// source-crop clipping, spring-gliding concentric accent selection halo, type-to-filter,
/// 1-9 instant jump, close/minimize/move-to-workspace actions, and zero GPU driver overhead.
/// </summary>
public sealed class ComposeAltTabOverlay : IDisposable
{
    public const string HitPrefix = "alttab.";

    private const float CardWidth = 228f;
    private const float CardHeight = 172f;
    private const float CardGap = 12f;
    private const float PreviewWidth = 212f;
    private const float PreviewHeight = 119f;
    private const float HeaderHeight = 40f;
    private const float StripPadTop = 12f;
    private const float StripPadBottom = 10f;
    private const float StripPadX = 14f;
    private const float ScrollRowHeight = 10f;
    private const float FooterHeight = 34f;
    private const float MinPanelWidth = 580f;

    private readonly ComposeAppLoop _loop;
    private readonly MonitorHost _host;
    private readonly IWorkspaceService _workspaces;
    private readonly ISettingsStore _settingsStore;
    private readonly IGlobalInputService _input;
    private readonly DwmThumbnailHost _thumbs;

    private readonly GlassSurfaceNode _glass;
    private readonly PaintedSurface _surface;
    private readonly List<HitNode> _localHits = new(32);
    private readonly List<string> _registeredThumbKeys = new(16);
    private readonly HashSet<nint> _closingHandles = new();

    private readonly DampedSpring _scrollXSpring = new(0, SpringConfig.SelectionGlide);
    private readonly DampedSpring _haloXSpring = new(0, SpringConfig.SelectionGlide);

    private CoveThemePalette _palette;
    private IReadOnlyList<WorkspaceWindowInfo> _windows = Array.Empty<WorkspaceWindowInfo>();
    private int _selectedIndex;
    private bool _showAllWorkspaces;
    private string? _sameAppFilterExe;
    private string _filterQuery = string.Empty;
    private bool _isOpen;
    private bool _frameLoopActive;
    private string? _hoveredId;
    private float _x, _y, _w, _h;
    private float _viewportW;
    private float _contentW;
    private bool _hasOverflow;
    private bool _disposed;

    public bool IsOpen => _isOpen;

    public ComposeAltTabOverlay(
        ComposeAppLoop loop,
        MonitorHost host,
        IWorkspaceService workspaces,
        ISettingsStore settingsStore,
        IGlobalInputService input,
        DwmThumbnailHost thumbs,
        CoveThemePalette palette)
    {
        _loop = loop;
        _host = host;
        _workspaces = workspaces;
        _settingsStore = settingsStore;
        _input = input;
        _thumbs = thumbs;
        _palette = palette;

        _glass = new GlassSurfaceNode(_loop.Graphics, GlassBackdropMode.HostAcrylic, withMicroGrain: false, dpiScale: _host.DpiScale);
        _glass.SetVisible(false);
        _surface = new PaintedSurface(_loop.Graphics, 4, 4, _host.DpiScale);
        _glass.ContentContainer.Children.InsertAtTop(_surface.Visual);
        _host.GetLayer(ComposeLayers.Overlay).Children.InsertAtTop(_glass.RootVisual);

        _input.SwitcherInput += OnSwitcherInput;
        ApplyTheme(_palette);
    }

    public void ApplyTheme(CoveThemePalette palette)
    {
        _palette = palette;
        _glass.ApplyTheme(palette, palette.GlassFlyoutFill, 26f);
        _glass.RespectReduceMotion = _settingsStore.Current.Theme.RespectReduceMotion;
        if (_isOpen) Repaint();
    }

    public void SetDpiScale(float dpiScale)
    {
        _glass.SetDpiScale(dpiScale);
        if (_isOpen)
        {
            ComputeGeometry();
            Repaint();
            SyncThumbnails();
        }
    }

    private void OnSwitcherInput(object? sender, SwitcherKeyEventArgs e)
    {
        _loop.Post(() => HandleSwitcherInput(e));
    }

    private void HandleSwitcherInput(SwitcherKeyEventArgs e)
    {
        if (_disposed) return;

        switch (e.Action)
        {
            case SwitcherAction.Next:
                if (!_isOpen) OpenSession(allWorkspaces: !_settingsStore.Current.AltTab.CurrentWorkspaceOnlyDefault, sameAppExe: null, step: +1);
                else StepSelection(+1);
                break;

            case SwitcherAction.Previous:
                if (!_isOpen) OpenSession(allWorkspaces: !_settingsStore.Current.AltTab.CurrentWorkspaceOnlyDefault, sameAppExe: null, step: -1);
                else StepSelection(-1);
                break;

            case SwitcherAction.SameAppNext:
                if (!_isOpen) OpenSameAppSession(step: +1);
                else StepSelection(+1);
                break;

            case SwitcherAction.SameAppPrevious:
                if (!_isOpen) OpenSameAppSession(step: -1);
                else StepSelection(-1);
                break;

            case SwitcherAction.ToggleScope:
                if (_isOpen)
                {
                    _sameAppFilterExe = null;
                    _showAllWorkspaces = !_showAllWorkspaces;
                    RebuildWindowList(preserveHandle: SelectedWindow?.Handle ?? 0);
                }
                break;

            case SwitcherAction.JumpToIndex:
                if (_isOpen && e.WorkspaceNumber >= 1 && e.WorkspaceNumber <= _windows.Count)
                {
                    _selectedIndex = e.WorkspaceNumber - 1;
                    CommitAndClose();
                }
                break;

            case SwitcherAction.CloseSelected:
                if (_isOpen && SelectedWindow is { } toClose)
                {
                    CloseWindowCard(toClose);
                }
                break;

            case SwitcherAction.MinimizeSelected:
                if (_isOpen && SelectedWindow is { } toMin)
                {
                    _workspaces.MinimizeWindow(toMin.Handle);
                    RebuildWindowList(preserveHandle: toMin.Handle);
                }
                break;

            case SwitcherAction.MoveToWorkspace:
                if (_isOpen && SelectedWindow is { } toMove && e.WorkspaceNumber is >= 1 and <= 9)
                {
                    _workspaces.MoveWindowToWorkspace(toMove.Handle, e.WorkspaceNumber, follow: false);
                    RebuildWindowList(preserveHandle: toMove.Handle);
                }
                break;

            case SwitcherAction.FilterAppendChar:
                if (_isOpen && e.TypedChar >= 0x20 && _filterQuery.Length < 32)
                {
                    _filterQuery += e.TypedChar;
                    RebuildWindowList(preserveHandle: SelectedWindow?.Handle ?? 0);
                }
                break;

            case SwitcherAction.FilterBackspace:
                if (_isOpen && _filterQuery.Length > 0)
                {
                    _filterQuery = _filterQuery[..^1];
                    RebuildWindowList(preserveHandle: SelectedWindow?.Handle ?? 0);
                }
                break;

            case SwitcherAction.FilterClear:
                if (_isOpen && _filterQuery.Length > 0)
                {
                    _filterQuery = string.Empty;
                    RebuildWindowList(preserveHandle: SelectedWindow?.Handle ?? 0);
                }
                break;

            case SwitcherAction.Commit:
                if (_isOpen) CommitAndClose();
                break;

            case SwitcherAction.Cancel:
                if (_isOpen) Close();
                break;
        }
    }

    private WorkspaceWindowInfo? SelectedWindow =>
        _selectedIndex >= 0 && _selectedIndex < _windows.Count ? _windows[_selectedIndex] : null;

    private void OpenSameAppSession(int step)
    {
        var currentList = _workspaces.GetSwitcherWindows(allWorkspaces: false);
        string? exe = currentList.FirstOrDefault(w => w.IsFocused)?.ExecutablePath
                      ?? currentList.FirstOrDefault()?.ExecutablePath;
        OpenSession(allWorkspaces: true, sameAppExe: exe, step: step);
    }

    public void OpenSession(bool allWorkspaces, string? sameAppExe, int step = 1)
    {
        _closingHandles.Clear();
        _showAllWorkspaces = allWorkspaces;
        _sameAppFilterExe = sameAppExe;
        _filterQuery = string.Empty;
        _hoveredId = null;

        FetchAndFilterWindows();
        _selectedIndex = _windows.Count > 1
            ? (step >= 0 ? 1 : _windows.Count - 1)
            : 0;

        _isOpen = true;
        _input.IsSwitcherSessionActive = true;

        ComputeGeometry();
        float targetHaloX = _selectedIndex * (CardWidth + CardGap);
        _haloXSpring.SnapTo(targetHaloX);
        float targetScroll = ComputeDesiredScrollX(_selectedIndex);
        _scrollXSpring.SnapTo(targetScroll);

        _glass.SetVisible(true);
        _glass.SnapBoundsDip(_x, _y, _w, _h, 8f);
        _glass.SnapOpacity(0f);
        _glass.SnapScale(0.968f);
        _glass.AnimateOpacity(1f, SpringConfig.SwitcherOpen);
        _glass.AnimateScale(1f, SpringConfig.SwitcherOpen);

        RegisterThumbnails();
        PreloadVisibleIcons();
        Repaint();
        SyncThumbnails();
    }

    public void Close()
    {
        if (!_isOpen) return;
        _isOpen = false;
        _input.IsSwitcherSessionActive = false;
        _frameLoopActive = false;
        _loop.CancelFrameLoop(StepSprings);
        UnregisterThumbnails();
        _glass.SetVisible(false);
        _surface.ShrinkToMinimal(trimDevice: true);
        _host.HitTree.RemoveByPrefix(HitPrefix);
        _host.RebuildInputRegion();
        _windows = Array.Empty<WorkspaceWindowInfo>();
    }

    private void CommitAndClose()
    {
        var target = SelectedWindow;
        Close();
        if (target is not null)
            _workspaces.ActivateWindow(target.Handle);
    }

    private void CloseWindowCard(WorkspaceWindowInfo win)
    {
        _closingHandles.Add(win.Handle);
        _workspaces.CloseWindow(win.Handle);
        RebuildWindowList(preserveHandle: 0);
    }

    private void StepSelection(int delta)
    {
        if (_windows.Count == 0) return;
        _selectedIndex = (_selectedIndex + delta + _windows.Count) % _windows.Count;
        RetargetSelectionSprings();
        Repaint();
    }

    private void RebuildWindowList(nint preserveHandle)
    {
        FetchAndFilterWindows();
        if (_windows.Count == 0)
        {
            _selectedIndex = 0;
        }
        else if (preserveHandle != 0)
        {
            int idx = -1;
            for (int i = 0; i < _windows.Count; i++)
            {
                if (_windows[i].Handle == preserveHandle) { idx = i; break; }
            }
            _selectedIndex = idx >= 0 ? idx : Math.Clamp(_selectedIndex, 0, _windows.Count - 1);
        }
        else
        {
            _selectedIndex = Math.Clamp(_selectedIndex, 0, _windows.Count - 1);
        }

        ComputeGeometry();
        _glass.AnimateBoundsDip(_x, _y, _w, _h, 8f, SpringConfig.FlyoutOpen);
        RetargetSelectionSprings();
        RegisterThumbnails();
        PreloadVisibleIcons();
        Repaint();
        SyncThumbnails();
    }

    private void FetchAndFilterWindows()
    {
        var raw = _workspaces.GetSwitcherWindows(_showAllWorkspaces, _sameAppFilterExe);
        var list = new List<WorkspaceWindowInfo>(raw.Count);
        foreach (var w in raw)
        {
            if (_closingHandles.Contains(w.Handle)) continue;
            if (!string.IsNullOrEmpty(_filterQuery))
            {
                bool match = w.AppName.Contains(_filterQuery, StringComparison.OrdinalIgnoreCase) ||
                             w.WindowTitle.Contains(_filterQuery, StringComparison.OrdinalIgnoreCase);
                if (!match) continue;
            }
            list.Add(w);
        }
        _windows = list;
    }

    private void ComputeGeometry()
    {
        int count = Math.Max(1, _windows.Count);
        _contentW = count * CardWidth + Math.Max(0, count - 1) * CardGap;
        float maxPanelW = MathF.Max(MinPanelWidth, _host.WidthDip - 80f);
        float maxViewportW = maxPanelW - StripPadX * 2f;

        _hasOverflow = _contentW > maxViewportW;
        _viewportW = MathF.Min(_contentW, maxViewportW);
        _w = MathF.Round(MathF.Max(MinPanelWidth, _viewportW + StripPadX * 2f));
        _viewportW = _w - StripPadX * 2f;

        float bodyH = StripPadTop + CardHeight + StripPadBottom + (_hasOverflow ? ScrollRowHeight : 0f);
        _h = MathF.Round(HeaderHeight + 1f + bodyH + 1f + FooterHeight);
        _x = MathF.Round((_host.WidthDip - _w) * 0.5f);
        _y = MathF.Round((_host.HeightDip - _h) * 0.5f);
    }

    private float ComputeDesiredScrollX(int index)
    {
        if (!_hasOverflow || _windows.Count == 0) return 0f;
        float maxScroll = MathF.Max(0f, _contentW - _viewportW);
        float cardLeft = index * (CardWidth + CardGap);
        float cardRight = cardLeft + CardWidth;
        float cur = (float)_scrollXSpring.Target;
        if (cardLeft < cur + 12f)
            return Math.Clamp(cardLeft - 12f, 0f, maxScroll);
        if (cardRight > cur + _viewportW - 12f)
            return Math.Clamp(cardRight - _viewportW + 12f, 0f, maxScroll);
        return Math.Clamp(cur, 0f, maxScroll);
    }

    private void RetargetSelectionSprings()
    {
        float targetHalo = _selectedIndex * (CardWidth + CardGap);
        float targetScroll = ComputeDesiredScrollX(_selectedIndex);
        bool reduce = _settingsStore.Current.Theme.RespectReduceMotion;
        if (reduce)
        {
            _haloXSpring.SnapTo(targetHalo);
            _scrollXSpring.SnapTo(targetScroll);
            SyncThumbnails();
            return;
        }
        _haloXSpring.SetTarget(targetHalo, SpringConfig.SelectionGlide);
        _scrollXSpring.SetTarget(targetScroll, SpringConfig.SelectionGlide);
        if (!_frameLoopActive)
        {
            _frameLoopActive = true;
            _loop.RequestFrameLoop(StepSprings);
        }
    }

    private bool StepSprings(double dt)
    {
        if (!_isOpen || _disposed)
        {
            _frameLoopActive = false;
            return false;
        }

        _haloXSpring.Step(dt);
        _scrollXSpring.Step(dt);
        Repaint();
        SyncThumbnails();

        bool moving = !_haloXSpring.IsSettled || !_scrollXSpring.IsSettled;
        if (!moving) _frameLoopActive = false;
        return moving;
    }

    private void RegisterThumbnails()
    {
        UnregisterThumbnails();
        if (!_settingsStore.Current.AltTab.ShowLiveThumbnails) return;

        for (int i = 0; i < _windows.Count; i++)
        {
            var win = _windows[i];
            if (win.IsMinimized || win.IsCloaked) continue;
            string key = $"alttab.{win.Handle}";
            if (_thumbs.TryRegister(key, win.Handle, out _, out _))
                _registeredThumbKeys.Add(key);
        }
    }

    private void UnregisterThumbnails()
    {
        foreach (string key in _registeredThumbKeys)
            _thumbs.Unregister(key);
        _registeredThumbKeys.Clear();
    }

    private void PreloadVisibleIcons()
    {
        foreach (var win in _windows)
        {
            _ = _loop.Graphics.IconCache.GetOrLoadAsync(win.ExecutablePath, win.Handle, 48)
                .ContinueWith(_ => _loop.Post(() => { if (_isOpen) Repaint(); }), TaskScheduler.Default);
        }
    }

    private void SyncThumbnails()
    {
        if (!_isOpen || _registeredThumbKeys.Count == 0) return;

        float scrollX = (float)_scrollXSpring.Value;
        float stripLeft = _x + StripPadX;
        float stripRight = stripLeft + _viewportW;
        float stripTop = _y + HeaderHeight + 1f + StripPadTop;
        float cardsOriginX = _hasOverflow
            ? stripLeft - scrollX
            : stripLeft + (_viewportW - _contentW) * 0.5f;

        float dpi = _host.DpiScale;

        for (int i = 0; i < _windows.Count; i++)
        {
            var win = _windows[i];
            string key = $"alttab.{win.Handle}";
            if (!_registeredThumbKeys.Contains(key)) continue;

            float cardX = cardsOriginX + i * (CardWidth + CardGap);
            var previewBox = new RectF(cardX + 8f, stripTop + 8f, PreviewWidth, PreviewHeight);

            if (previewBox.Right <= stripLeft || previewBox.Left >= stripRight)
            {
                _thumbs.UpdateDip(key, default, dpi, opacity: 0);
                continue;
            }

            var fitted = _thumbs.ComputeFittedRectDip(key, previewBox);
            float visLeft = MathF.Max(fitted.Left, stripLeft);
            float visRight = MathF.Min(fitted.Right, stripRight);
            if (visRight - visLeft < 4f)
            {
                _thumbs.UpdateDip(key, default, dpi, opacity: 0);
                continue;
            }

            ScreenRect? srcCrop = null;
            if ((visLeft > fitted.Left + 0.5f || visRight < fitted.Right - 0.5f) &&
                _thumbs.TryRegister(key, win.Handle, out int srcW, out int srcH) && srcW > 0 && srcH > 0)
            {
                float fracL = Math.Clamp((visLeft - fitted.Left) / MathF.Max(1f, fitted.Width), 0f, 1f);
                float fracR = Math.Clamp((visRight - fitted.Left) / MathF.Max(1f, fitted.Width), 0f, 1f);
                srcCrop = new ScreenRect(
                    (int)MathF.Round(fracL * srcW),
                    0,
                    (int)MathF.Round(fracR * srcW),
                    srcH);
            }

            var clippedDest = new RectF(visLeft, fitted.Top, visRight - visLeft, fitted.Height);
            _thumbs.UpdateDip(key, clippedDest, dpi, opacity: 255, sourceCropPx: srcCrop);
        }
    }

    private void Repaint()
    {
        if (_disposed || !_isOpen) return;
        _localHits.Clear();

        _surface.Paint(_w, _h, _host.DpiScale, (c, w, h) =>
        {
            c.Clear();

            // 1. Header Bar
            DrawHeader(c, w);
            c.FillRect(new RectF(12f, HeaderHeight, w - 24f, 1f), _palette.Divider);

            // 2. Cards Strip
            float stripTop = HeaderHeight + 1f + StripPadTop;
            var stripClip = new RectF(StripPadX, HeaderHeight + 2f, _viewportW, CardHeight + StripPadTop + StripPadBottom);

            if (_windows.Count == 0)
            {
                string msg = string.IsNullOrEmpty(_filterQuery) ? "No open windows in this scope" : $"No windows match \"{_filterQuery}\"";
                c.DrawText(msg, new RectF(StripPadX, stripTop + 44f, _viewportW, 24f), _palette.TextPrimary, 13f, TextFontRole.Display, TextWeight.SemiBold, centerH: true);
                c.DrawText("Press Space to switch workspace scope or Esc to close", new RectF(StripPadX, stripTop + 72f, _viewportW, 18f), _palette.TextMuted, 11f, centerH: true);
            }
            else
            {
                float scrollX = (float)_scrollXSpring.Value;
                float cardsOriginX = _hasOverflow
                    ? StripPadX - scrollX
                    : StripPadX + (_viewportW - _contentW) * 0.5f;

                c.PushRectClip(stripClip);
                try
                {
                    // Concentric gliding selection halo (CornerRadius 8 = Card 6 + 2px halo expansion)
                    float haloX = cardsOriginX + (float)_haloXSpring.Value - 2f;
                    var haloRect = new RectF(haloX, stripTop - 2f, CardWidth + 4f, CardHeight + 4f);
                    c.FillRoundedRect(haloRect, 8f, _palette.AccentSoftFill);
                    c.StrokeRoundedRect(haloRect, 8f, _palette.Accent, 1.5f);

                    for (int i = 0; i < _windows.Count; i++)
                    {
                        float cx = cardsOriginX + i * (CardWidth + CardGap);
                        if (cx + CardWidth < StripPadX - 10f || cx > StripPadX + _viewportW + 10f)
                            continue;

                        DrawCard(c, i, _windows[i], new RectF(cx, stripTop, CardWidth, CardHeight));
                    }
                }
                finally
                {
                    c.PopRectClip();
                }

                // Overflow scroll pill track
                if (_hasOverflow)
                {
                    float trackY = stripTop + CardHeight + StripPadBottom + 2f;
                    float trackW = MathF.Min(260f, _viewportW * 0.6f);
                    float trackX = (w - trackW) * 0.5f;
                    c.FillRoundedRect(new RectF(trackX, trackY, trackW, 4f), 2f, _palette.SubtleControlFill);

                    float thumbW = MathF.Max(28f, trackW * (_viewportW / MathF.Max(1f, _contentW)));
                    float frac = Math.Clamp((float)_scrollXSpring.Value / MathF.Max(1f, _contentW - _viewportW), 0f, 1f);
                    float thumbX = trackX + (trackW - thumbW) * frac;
                    c.FillRoundedRect(new RectF(thumbX, trackY, thumbW, 4f), 2f, _palette.Accent);
                }
            }

            // 3. Footer Keycap Legend
            float footY = h - FooterHeight;
            c.FillRect(new RectF(12f, footY - 1f, w - 24f, 1f), _palette.Divider);
            DrawFooterLegend(c, w, footY);
        });

        SyncHitNodes();
    }

    private void DrawHeader(Canvas2D c, float w)
    {
        float x = 14f;
        string scopeLabel = _sameAppFilterExe is not null
            ? "Same App"
            : (_showAllWorkspaces ? "All Workspaces" : $"Workspace {_workspaces.ActiveWorkspace}");
        string countLabel = _windows.Count.ToString();

        float scopeW = MathF.Max(110f, scopeLabel.Length * 6.8f + countLabel.Length * 7f + 42f);
        var scopeRect = new RectF(x, 8f, scopeW, 24f);
        c.FillRoundedRect(scopeRect, 6f, _hoveredId == "alttab.scope" ? _palette.HoverPillFill : _palette.SubtleControlFill);
        c.StrokeRoundedRect(scopeRect, 6f, _palette.Divider, 1f);
        c.DrawIcon(CoveIconPaths.Layers, scopeRect.Left + 8f, scopeRect.CenterY - 6f, 12f, _palette.TextSecondary);
        c.DrawText(scopeLabel, new RectF(scopeRect.Left + 25f, scopeRect.Top, scopeW - 52f, scopeRect.Height), _palette.TextPrimary, 11.5f, TextFontRole.Primary, TextWeight.SemiBold);
        c.DrawText(countLabel, new RectF(scopeRect.Right - 26f, scopeRect.Top, 18f, scopeRect.Height), _palette.TextMuted, 11f, TextFontRole.Primary, TextWeight.Medium, tabularNumerals: true, rightAlign: true);
        _localHits.Add(new HitNode("alttab.scope", ComposeLayers.Overlay, scopeRect.Translate(_x, _y), CornerRadius: 6f, Cursor: HitCursor.Hand));
        x = scopeRect.Right + 8f;

        if (!string.IsNullOrEmpty(_filterQuery))
        {
            float fw = Math.Clamp(_filterQuery.Length * 7.2f + 46f, 64f, 170f);
            var fRect = new RectF(x, 8f, fw, 24f);
            c.FillRoundedRect(fRect, 6f, _palette.AccentSoftFill);
            c.StrokeRoundedRect(fRect, 6f, _palette.Accent, 1f);
            c.DrawIcon(CoveIconPaths.Search, fRect.Left + 7f, fRect.CenterY - 5.5f, 11f, _palette.Accent);
            c.DrawText(_filterQuery, new RectF(fRect.Left + 22f, fRect.Top, fw - 42f, fRect.Height), _palette.Accent, 11.5f, TextFontRole.Mono, TextWeight.SemiBold);
            var clearRect = new RectF(fRect.Right - 20f, fRect.Top + 4f, 16f, 16f);
            c.DrawIcon(CoveIconPaths.Close, clearRect.CenterX - 4.5f, clearRect.CenterY - 4.5f, 9f, _palette.Accent);
            _localHits.Add(new HitNode("alttab.filter.clear", ComposeLayers.Overlay, clearRect.Translate(_x, _y), CornerRadius: 4f, Cursor: HitCursor.Hand));
            x = fRect.Right + 8f;
        }

        // Right-aligned active selection inspector
        if (SelectedWindow is { } sel)
        {
            float availW = MathF.Max(120f, w - x - 16f);
            string badge = sel.IsMinimized ? "Min" : (sel.IsSticky ? "Sticky" : $"WS {sel.WorkspaceIndex}");
            float badgeW = badge.Length * 6.5f + 14f;
            var badgeRect = new RectF(w - 14f - badgeW, 10f, badgeW, 20f);
            c.FillRoundedRect(badgeRect, 4f, _palette.SubtleControlFill);
            c.DrawText(badge, badgeRect, _palette.TextSecondary, 10.5f, TextFontRole.Primary, TextWeight.Medium, tabularNumerals: true, centerH: true);

            float titleW = MathF.Max(60f, availW - badgeW - 30f);
            var titleRect = new RectF(badgeRect.Left - 8f - titleW, 8f, titleW, 24f);
            string display = string.IsNullOrWhiteSpace(sel.WindowTitle) ? sel.AppName : sel.WindowTitle;
            c.DrawText(display, titleRect, _palette.TextPrimary, 12.5f, TextFontRole.Display, TextWeight.SemiBold, rightAlign: true);
        }
    }

    private void DrawCard(Canvas2D c, int index, WorkspaceWindowInfo win, RectF r)
    {
        bool isSelected = index == _selectedIndex;
        string cardId = $"alttab.card.{index}";
        string closeId = $"alttab.close.{index}";
        bool isHover = _hoveredId == cardId || _hoveredId == closeId;

        RgbaColor cardBg = isSelected ? _palette.GlassCardFill : (isHover ? _palette.HoverPillFill : _palette.GlassCardFill.ScaleAlpha(0.75));
        c.FillRoundedRect(r, 6f, cardBg);
        c.StrokeRoundedRect(r, 6f, isSelected ? _palette.AccentBorder : _palette.Divider, 1f);

        // Preview well (DWM thumbnail overlays directly above this box when live)
        var previewBox = new RectF(r.Left + 8f, r.Top + 8f, PreviewWidth, PreviewHeight);
        c.FillRoundedRect(previewBox, 4f, RgbaColor.FromArgb(46, 0, 0, 0));

        bool hasLiveThumb = _registeredThumbKeys.Contains($"alttab.{win.Handle}");
        _loop.Graphics.IconCache.TryGet(win.ExecutablePath, win.Handle, 48, out var icon);
        if (!hasLiveThumb)
        {
            if (icon is not null)
                c.DrawBitmap(icon, new RectF(previewBox.CenterX - 20f, previewBox.CenterY - 24f, 40f, 40f), 0.92f, 6f);
            else
                c.DrawIcon(CoveIconPaths.Maximize, previewBox.CenterX - 16f, previewBox.CenterY - 20f, 32f, _palette.TextMuted);

            string fallbackLabel = win.IsMinimized ? "Minimized" : (win.IsCloaked ? $"Workspace {win.WorkspaceIndex}" : win.AppName);
            c.DrawText(fallbackLabel, new RectF(previewBox.Left + 8f, previewBox.CenterY + 22f, previewBox.Width - 16f, 16f), _palette.TextMuted, 10.5f, centerH: true);
        }

        // Number badge (1-9) at top-left of card
        if (index < 9)
        {
            var numRect = new RectF(r.Left + 12f, r.Top + 12f, 18f, 18f);
            c.FillRoundedRect(numRect, 4f, RgbaColor.FromArgb(180, 14, 15, 20));
            c.DrawText((index + 1).ToString(), numRect, RgbaColor.White, 10f, TextFontRole.Mono, TextWeight.SemiBold, tabularNumerals: true, centerH: true);
        }

        // Close button on hover/selection
        var closeRect = new RectF(r.Right - 28f, r.Top + 12f, 18f, 18f);
        if (isHover || isSelected)
        {
            c.FillRoundedRect(closeRect, 9f, _hoveredId == closeId ? _palette.StateDanger : RgbaColor.FromArgb(180, 14, 15, 20));
            c.DrawIcon(CoveIconPaths.Close, closeRect.CenterX - 4.5f, closeRect.CenterY - 4.5f, 9f, RgbaColor.White);
            _localHits.Add(new HitNode(closeId, ComposeLayers.Overlay, closeRect.Translate(_x, _y), CornerRadius: 9f, Cursor: HitCursor.Hand));
        }

        // Footer caption row (app icon + app name + window title)
        float capY = previewBox.Bottom + 6f;
        if (icon is not null)
            c.DrawBitmap(icon, new RectF(r.Left + 10f, capY + 6f, 20f, 20f), 1f, 4f);
        else
            c.DrawIcon(CoveIconPaths.Maximize, r.Left + 11f, capY + 7f, 18f, _palette.TextSecondary);

        c.DrawText(win.AppName, new RectF(r.Left + 36f, capY, r.Width - 46f, 15f), _palette.TextPrimary, 11.5f, TextFontRole.Primary, TextWeight.SemiBold);
        c.DrawText(win.WindowTitle, new RectF(r.Left + 36f, capY + 15f, r.Width - 46f, 14f), _palette.TextMuted, 10f);

        _localHits.Add(new HitNode(cardId, ComposeLayers.Overlay, r.Translate(_x, _y), CornerRadius: 6f, AllowWheel: true, Cursor: HitCursor.Hand));
    }

    private void DrawFooterLegend(Canvas2D c, float w, float footY)
    {
        (string Key, string Desc)[] items =
        [
            ("Tab", "Next"),
            ("Space", "Scope"),
            ("1–9", "Jump"),
            ("Del", "Close"),
            ("M", "Minimize"),
            ("Type", "Filter"),
            ("Esc", "Cancel")
        ];

        float x = 14f;
        foreach (var (key, desc) in items)
        {
            float kw = MathF.Max(22f, key.Length * 6.2f + 10f);
            var kr = new RectF(x, footY + 8f, kw, 18f);
            c.FillRoundedRect(kr, 4f, _palette.SubtleControlFill);
            c.StrokeRoundedRect(kr, 4f, _palette.Divider, 1f);
            c.DrawText(key, kr, _palette.TextPrimary, 9.5f, TextFontRole.Mono, TextWeight.Medium, centerH: true);

            float dw = desc.Length * 6f + 10f;
            c.DrawText(desc, new RectF(kr.Right + 5f, footY, dw, FooterHeight), _palette.TextMuted, 10.5f);
            x = kr.Right + dw + 6f;
            if (x > w - 40f) break;
        }
    }

    private void SyncHitNodes()
    {
        _host.HitTree.RemoveByPrefix(HitPrefix);
        if (!_isOpen) return;

        _host.HitTree.Add(new HitNode("alttab.panel", ComposeLayers.Overlay, new RectF(_x, _y, _w, _h), CornerRadius: 8f, AllowWheel: true));
        foreach (var h in _localHits)
            _host.HitTree.Add(h);
        _host.RebuildInputRegion();
    }

    public bool HandleHover(HoverTransition t)
    {
        if (!_isOpen) return false;
        string? next = t.Current?.Id is { } id && id.StartsWith(HitPrefix, StringComparison.Ordinal) ? id : null;
        if (!string.Equals(_hoveredId, next, StringComparison.Ordinal))
        {
            _hoveredId = next;
            if (next is not null && next.StartsWith("alttab.card.", StringComparison.Ordinal) &&
                int.TryParse(next.AsSpan("alttab.card.".Length), out int idx) &&
                idx >= 0 && idx < _windows.Count && idx != _selectedIndex)
            {
                _selectedIndex = idx;
                RetargetSelectionSprings();
            }
            Repaint();
        }
        return next is not null;
    }

    public bool HandlePointerDown(PointerEvent e)
    {
        if (!_isOpen) return false;
        if (e.Target is null || !e.Target.Id.StartsWith(HitPrefix, StringComparison.Ordinal))
        {
            Close();
            return true;
        }

        string id = e.Target.Id;
        if (id == "alttab.scope")
        {
            _sameAppFilterExe = null;
            _showAllWorkspaces = !_showAllWorkspaces;
            RebuildWindowList(preserveHandle: SelectedWindow?.Handle ?? 0);
            return true;
        }
        if (id == "alttab.filter.clear")
        {
            _filterQuery = string.Empty;
            RebuildWindowList(preserveHandle: SelectedWindow?.Handle ?? 0);
            return true;
        }
        if (id.StartsWith("alttab.close.", StringComparison.Ordinal) &&
            int.TryParse(id.AsSpan("alttab.close.".Length), out int cIdx) &&
            cIdx >= 0 && cIdx < _windows.Count)
        {
            CloseWindowCard(_windows[cIdx]);
            return true;
        }
        if (id.StartsWith("alttab.card.", StringComparison.Ordinal) &&
            int.TryParse(id.AsSpan("alttab.card.".Length), out int idx) &&
            idx >= 0 && idx < _windows.Count)
        {
            if (e.Button == PointerButton.Middle)
            {
                CloseWindowCard(_windows[idx]);
            }
            else if (e.Button == PointerButton.Left)
            {
                _selectedIndex = idx;
                CommitAndClose();
            }
            return true;
        }

        return true;
    }

    public bool HandleWheel(WheelEvent e)
    {
        if (!_isOpen) return false;
        StepSelection(e.Delta < 0 ? +1 : -1);
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _input.SwitcherInput -= OnSwitcherInput;
        Close();
        _surface.Dispose();
        _glass.Dispose();
    }
}
