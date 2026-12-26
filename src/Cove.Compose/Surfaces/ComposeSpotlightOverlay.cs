using Cove.Compose.Host;
using Cove.Compose.Interop;
using Cove.Compose.Primitives;
using Cove.Compose.Rendering;
using Cove.Core.Compose;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.Core.Icons;
using Cove.Core.Physics;
using Cove.Core.Spotlight;
using Cove.Core.Theme;

namespace Cove.Compose.Surfaces;

/// <summary>
/// Composition-native Cove Command Spotlight launcher (Alt+Space).
/// Compact 600px floating search bar that expands smoothly on keystroke with fuzzy-match
/// character highlights, two-phase instant + async Everything IPC merging, smart on-demand
/// Preview Pane (860px, Ctrl+P), and a Raycast-style Action Panel (Ctrl+K / Tab) rendered
/// with live NestedAcrylic blur above the Spotlight glass panel.
/// </summary>
public sealed class ComposeSpotlightOverlay : IDisposable
{
    public const string HitPrefix = "spot.";
    public const string ActionHitPrefix = "spot.act.";

    private const float CompactWidth = 600f;
    private const float ExpandedWidth = 860f;
    private const float PreviewPaneWidth = 260f;
    private const float SearchBarHeight = 56f;
    private const float RowHeight = 40f;
    private const int MaxVisibleRows = 8;
    private const float ResultsPadV = 12f;
    private const float FooterHeight = 30f;
    private const long DeactivateGraceMs = 180;

    private readonly ComposeAppLoop _loop;
    private readonly MonitorHost _host;
    private readonly SpotlightSearchCoordinator _coordinator;
    private readonly ISettingsStore _settingsStore;
    private readonly IClipboardHistoryService _clipboard;
    private readonly IWindowEffectsService _effects;
    private readonly IOsdBus _osd;

    private readonly GlassSurfaceNode _glass;
    private readonly PaintedSurface _surface;
    private readonly GlassSurfaceNode _actionGlass;
    private readonly PaintedSurface _actionSurface;
    private readonly ComposeTextInput _queryInput = new() { Placeholder = "Search apps, files, math, commands…" };
    private readonly List<HitNode> _localHits = new(32);

    private CoveThemePalette _palette;
    private IReadOnlyList<SpotlightResult> _results = Array.Empty<SpotlightResult>();
    private IReadOnlyList<SpotlightAction> _actions = Array.Empty<SpotlightAction>();
    private SpotlightPreview? _activePreview;
    private DecodedBitmap? _previewImage;

    private int _selectedIndex;
    private int _scrollOffsetRows;
    private int _selectedActionIndex;
    private bool _isOpen;
    private bool _isActionPanelOpen;
    private bool _isPreviewOpen;
    private bool? _manualPreviewOverride;
    private long _openedAtTickMs;
    private long _searchGen;
    private long _previewGen;
    private CancellationTokenSource? _asyncSearchCts;
    private CancellationTokenSource? _previewCts;
    private string? _hoveredId;
    private nuint _caretTimer;
    private float _x, _y, _w, _h;
    private float _actX, _actY, _actW, _actH;
    private bool _disposed;

    public bool IsOpen => _isOpen;

    public ComposeSpotlightOverlay(
        ComposeAppLoop loop,
        MonitorHost host,
        SpotlightSearchCoordinator coordinator,
        ISettingsStore settingsStore,
        IClipboardHistoryService clipboard,
        IWindowEffectsService effects,
        IOsdBus osd,
        CoveThemePalette palette)
    {
        _loop = loop;
        _host = host;
        _coordinator = coordinator;
        _settingsStore = settingsStore;
        _clipboard = clipboard;
        _effects = effects;
        _osd = osd;
        _palette = palette;

        _queryInput.ReadClipboardText = NativeHelpers.TryReadClipboardUnicodeText;
        _queryInput.WriteClipboardText = _clipboard.CopyText;
        _queryInput.TextChanged += OnQueryChanged;

        _glass = new GlassSurfaceNode(_loop.Graphics, GlassBackdropMode.HostAcrylic, withMicroGrain: false, dpiScale: _host.DpiScale);
        _glass.SetVisible(false);
        _surface = new PaintedSurface(_loop.Graphics, 4, 4, _host.DpiScale);
        _glass.ContentContainer.Children.InsertAtTop(_surface.Visual);
        _host.GetLayer(ComposeLayers.Overlay).Children.InsertAtTop(_glass.RootVisual);

        // NestedAcrylic Action Panel mounted on ComposeLayers.NestedMenu for live blur-over-blur
        _actionGlass = new GlassSurfaceNode(_loop.Graphics, GlassBackdropMode.NestedAcrylic, withMicroGrain: false, dpiScale: _host.DpiScale);
        _actionGlass.SetVisible(false);
        _actionSurface = new PaintedSurface(_loop.Graphics, 4, 4, _host.DpiScale);
        _actionGlass.ContentContainer.Children.InsertAtTop(_actionSurface.Visual);
        _host.GetLayer(ComposeLayers.NestedMenu).Children.InsertAtTop(_actionGlass.RootVisual);

        ApplyTheme(_palette);
    }

    public void ApplyTheme(CoveThemePalette palette)
    {
        _palette = palette;
        _glass.ApplyTheme(palette, palette.GlassFlyoutFill, 26f);
        _actionGlass.ApplyTheme(palette, palette.ContextMenuFill, 18f);
        _glass.RespectReduceMotion = _settingsStore.Current.Theme.RespectReduceMotion;
        _actionGlass.RespectReduceMotion = _settingsStore.Current.Theme.RespectReduceMotion;
        if (_isOpen)
        {
            RepaintMain();
            if (_isActionPanelOpen) RepaintActionPanel();
        }
    }

    public void SetDpiScale(float dpiScale)
    {
        _glass.SetDpiScale(dpiScale);
        _actionGlass.SetDpiScale(dpiScale);
        if (_isOpen)
        {
            SyncLayout(animate: false);
            RepaintMain();
            if (_isActionPanelOpen) RepaintActionPanel();
        }
    }

    public void Toggle()
    {
        if (_isOpen) Close();
        else Open();
    }

    public void Open()
    {
        if (_disposed) return;

        _isOpen = true;
        _openedAtTickMs = Environment.TickCount64;
        _isActionPanelOpen = false;
        _actionGlass.SetVisible(false);
        _manualPreviewOverride = null;
        _isPreviewOpen = false;
        _activePreview = null;
        _previewImage = null;
        _results = Array.Empty<SpotlightResult>();
        _selectedIndex = 0;
        _scrollOffsetRows = 0;
        _hoveredId = null;

        _queryInput.Clear();
        _queryInput.SetFocused(true);

        ComputeLayout(out _x, out _y, out _w, out _h);
        _glass.SetVisible(true);
        _glass.SnapBoundsDip(_x, _y - 10f, _w, _h, 8f);
        _glass.SnapOpacity(0f);
        _glass.SnapScale(0.975f);
        _glass.AnimateBoundsDip(_x, _y, _w, _h, 8f, SpringConfig.SpotlightOpen);
        _glass.AnimateOpacity(1f, SpringConfig.SpotlightOpen);
        _glass.AnimateScale(1f, SpringConfig.SpotlightOpen);

        _host.SetModalMode(acceptKeyboardFocus: true, catchOutsideClicks: true, _effects);
        _host.PositionImeWindow(_x + 48f, _y + 42f);

        _loop.StopTimer(ref _caretTimer);
        _caretTimer = _loop.StartTimer(530, () =>
        {
            if (_isOpen && !_isActionPanelOpen)
            {
                _queryInput.ToggleCaretBlink();
                RepaintMain();
            }
        });

        RepaintMain();
    }

    public void Close()
    {
        if (!_isOpen) return;
        _isOpen = false;
        _isActionPanelOpen = false;
        _queryInput.SetFocused(false);
        _loop.StopTimer(ref _caretTimer);
        CancelAsyncTasks();

        // Release preview bitmap memory immediately when hidden
        _activePreview = null;
        _previewImage = null;
        _results = Array.Empty<SpotlightResult>();
        _actions = Array.Empty<SpotlightAction>();

        _actionGlass.SetVisible(false);
        _glass.SetVisible(false);
        _actionSurface.ShrinkToMinimal();
        _surface.ShrinkToMinimal(trimDevice: true);
        _host.HitTree.RemoveByPrefix(HitPrefix);
        _host.SetModalMode(acceptKeyboardFocus: false, catchOutsideClicks: false);
    }

    public void HandleEscapeAsync() => _loop.Post(HandleEscape);

    private void HandleEscape()
    {
        if (!_isOpen) return;
        if (_isActionPanelOpen)
        {
            CloseActionPanel();
            return;
        }
        Close();
    }

    public void HandleWindowDeactivated()
    {
        if (!_isOpen) return;
        if (Environment.TickCount64 - _openedAtTickMs < DeactivateGraceMs)
            return;
        Close();
    }

    private void OnQueryChanged(string rawQuery)
    {
        if (!_isOpen) return;
        CloseActionPanel();

        long gen = Interlocked.Increment(ref _searchGen);
        _asyncSearchCts?.Cancel();
        _asyncSearchCts?.Dispose();
        _asyncSearchCts = null;

        string q = rawQuery.Trim();
        if (string.IsNullOrEmpty(q))
        {
            _results = Array.Empty<SpotlightResult>();
            _selectedIndex = 0;
            _scrollOffsetRows = 0;
            _isPreviewOpen = false;
            _activePreview = null;
            _previewImage = null;
            SyncLayout(animate: true);
            RepaintMain();
            return;
        }

        // Phase 1: synchronous instant search (<2ms)
        var instant = _coordinator.SearchInstant(q);
        ApplyResults(instant);

        // Phase 2: async Everything IPC or process enumeration
        bool needProc = _coordinator.NeedsAsyncProcessSearch(q);
        bool needFiles = !needProc && _coordinator.NeedsAsyncFileSearch(q);
        if (!needProc && !needFiles) return;

        var cts = new CancellationTokenSource();
        _asyncSearchCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                if (needProc)
                {
                    var procs = await _coordinator.SearchProcessesAsync(q, cts.Token).ConfigureAwait(false);
                    if (cts.IsCancellationRequested || Volatile.Read(ref _searchGen) != gen) return;
                    _loop.Post(() =>
                    {
                        if (_isOpen && Volatile.Read(ref _searchGen) == gen)
                            ApplyResults(procs);
                    });
                }
                else
                {
                    await Task.Delay(55, cts.Token).ConfigureAwait(false);
                    var files = await _coordinator.SearchEverythingAsync(q, cts.Token).ConfigureAwait(false);
                    if (cts.IsCancellationRequested || Volatile.Read(ref _searchGen) != gen) return;
                    var merged = _coordinator.MergeWithEverything(q, instant, files);
                    _loop.Post(() =>
                    {
                        if (_isOpen && Volatile.Read(ref _searchGen) == gen)
                            ApplyResults(merged);
                    });
                }
            }
            catch (OperationCanceledException) { }
            catch { }
        }, cts.Token);
    }

    private void ApplyResults(IReadOnlyList<SpotlightResult> results)
    {
        _results = results;
        _selectedIndex = results.Count > 0 ? Math.Clamp(_selectedIndex, 0, results.Count - 1) : 0;
        if (_selectedIndex < _scrollOffsetRows) _scrollOffsetRows = _selectedIndex;
        if (_selectedIndex >= _scrollOffsetRows + MaxVisibleRows) _scrollOffsetRows = _selectedIndex - MaxVisibleRows + 1;

        foreach (var r in results)
        {
            if (!string.IsNullOrWhiteSpace(r.IconSourcePath))
            {
                _ = _loop.Graphics.IconCache.GetOrLoadAsync(r.IconSourcePath, 0, 36)
                    .ContinueWith(_ => _loop.Post(() => { if (_isOpen) RepaintMain(); }), TaskScheduler.Default);
            }
        }

        UpdatePreviewState();
        SyncLayout(animate: true);
        RepaintMain();
    }

    private void UpdatePreviewState()
    {
        var sel = SelectedResult;
        bool hasPreview = sel is not null && (sel.Preview is not null || sel.LoadPreview is not null);
        bool autoOpen = sel?.AutoOpenPreview == true && _settingsStore.Current.Spotlight.EnablePreviewPane;
        _isPreviewOpen = hasPreview && (_manualPreviewOverride ?? autoOpen);

        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = null;
        _previewImage = null;

        if (!_isPreviewOpen || sel is null)
        {
            _activePreview = null;
            return;
        }

        if (sel.Preview is not null)
        {
            _activePreview = sel.Preview;
            DecodePreviewImageIfAny(sel.Preview);
            return;
        }

        if (sel.LoadPreview is not null)
        {
            long pGen = Interlocked.Increment(ref _previewGen);
            var cts = new CancellationTokenSource();
            _previewCts = cts;
            var loader = sel.LoadPreview;
            _ = Task.Run(() =>
            {
                try
                {
                    var loaded = loader();
                    if (cts.IsCancellationRequested || Volatile.Read(ref _previewGen) != pGen) return;
                    DecodedBitmap? img = loaded?.ImageBytes is { Length: > 0 } bytes
                        ? _loop.Graphics.IconCache.DecodeBytes(bytes, 240)
                        : null;
                    _loop.Post(() =>
                    {
                        if (_isOpen && _isPreviewOpen && Volatile.Read(ref _previewGen) == pGen)
                        {
                            _activePreview = loaded;
                            _previewImage = img;
                            RepaintMain();
                        }
                    });
                }
                catch { }
            }, cts.Token);
        }
    }

    private void DecodePreviewImageIfAny(SpotlightPreview preview)
    {
        if (preview.ImageBytes is not { Length: > 0 } bytes) return;
        long pGen = Interlocked.Increment(ref _previewGen);
        _ = Task.Run(() =>
        {
            var img = _loop.Graphics.IconCache.DecodeBytes(bytes, 240);
            _loop.Post(() =>
            {
                if (_isOpen && _isPreviewOpen && Volatile.Read(ref _previewGen) == pGen)
                {
                    _previewImage = img;
                    RepaintMain();
                }
            });
        });
    }

    private SpotlightResult? SelectedResult =>
        _selectedIndex >= 0 && _selectedIndex < _results.Count ? _results[_selectedIndex] : null;

    private void ComputeLayout(out float x, out float y, out float w, out float h)
    {
        bool hasQuery = !string.IsNullOrWhiteSpace(_queryInput.Text);
        w = _isPreviewOpen && hasQuery ? ExpandedWidth : CompactWidth;

        if (!hasQuery)
        {
            h = SearchBarHeight;
        }
        else
        {
            int visibleRows = _results.Count == 0 ? 1 : Math.Min(MaxVisibleRows, _results.Count);
            float bodyH = visibleRows * RowHeight + ResultsPadV;
            if (_isPreviewOpen) bodyH = MathF.Max(bodyH, 248f);
            h = SearchBarHeight + 1f + bodyH + 1f + FooterHeight;
        }

        x = MathF.Round((_host.WidthDip - w) * 0.5f);
        y = MathF.Round(MathF.Max(84f, _host.HeightDip * 0.21f));
    }

    private void SyncLayout(bool animate)
    {
        ComputeLayout(out _x, out _y, out _w, out _h);
        if (animate)
            _glass.AnimateBoundsDip(_x, _y, _w, _h, 8f, SpringConfig.FlyoutOpen);
        else
            _glass.SnapBoundsDip(_x, _y, _w, _h, 8f);
    }

    private void OpenActionPanel()
    {
        var sel = SelectedResult;
        if (sel?.BuildActions is null) return;
        _actions = sel.BuildActions();
        if (_actions.Count == 0) return;

        _isActionPanelOpen = true;
        _selectedActionIndex = 0;

        _actW = 286f;
        _actH = MathF.Min(280f, _actions.Count * 30f + 10f);
        _actX = MathF.Round(_x + _w - _actW - 12f);
        _actY = MathF.Round(_y + _h - FooterHeight - _actH - 6f);

        _actionGlass.SetVisible(true);
        _actionGlass.SnapBoundsDip(_actX, _actY + 6f, _actW, _actH, 8f);
        _actionGlass.SnapOpacity(0f);
        _actionGlass.AnimateBoundsDip(_actX, _actY, _actW, _actH, 8f, SpringConfig.FlyoutOpen);
        _actionGlass.AnimateOpacity(1f, SpringConfig.FlyoutOpen);
        RepaintActionPanel();
    }

    private void CloseActionPanel()
    {
        if (!_isActionPanelOpen) return;
        _isActionPanelOpen = false;
        _actionGlass.SetVisible(false);
        _host.HitTree.RemoveByPrefix(ActionHitPrefix);
        _host.RebuildInputRegion();
    }

    private void ExecutePrimary(bool secondaryShift = false)
    {
        var sel = SelectedResult;
        if (sel is null) return;

        string q = _queryInput.Text.Trim();
        _coordinator.Frecency.RecordUse(sel.Id, q);

        Action? toRun = sel.ExecutePrimary;
        if (secondaryShift && sel.BuildActions is not null)
        {
            var acts = sel.BuildActions();
            if (acts.Count > 1)
                toRun = acts[1].Execute;
        }

        Close();
        try { toRun?.Invoke(); } catch { }
    }

    private void ExecuteSelectedAction()
    {
        if (!_isActionPanelOpen || _selectedActionIndex < 0 || _selectedActionIndex >= _actions.Count)
            return;

        var act = _actions[_selectedActionIndex];
        if (SelectedResult is { } sel)
            _coordinator.Frecency.RecordUse(sel.Id, _queryInput.Text.Trim());

        Close();
        try { act.Execute(); } catch { }
    }

    private void RepaintMain()
    {
        if (_disposed || !_isOpen) return;
        _localHits.Clear();

        _surface.Paint(_w, _h, _host.DpiScale, (c, w, h) =>
        {
            c.Clear();

            // 1. Search Bar
            c.DrawIcon(CoveIconPaths.Search, 18f, (SearchBarHeight - 16f) * 0.5f, 16f, string.IsNullOrEmpty(_queryInput.Text) ? _palette.TextMuted : _palette.Accent);

            string scopeTag = DetectScopeTag(_queryInput.Text.Trim());
            float scopeW = string.IsNullOrEmpty(scopeTag) ? 0f : scopeTag.Length * 6.5f + 20f;
            var inputRect = new RectF(46f, 0f, w - 62f - scopeW, SearchBarHeight);
            _queryInput.Render(c, inputRect, _palette, fontSize: 17f, role: TextFontRole.Display, weight: TextWeight.Regular);

            if (!string.IsNullOrEmpty(scopeTag))
            {
                var sr = new RectF(w - 16f - scopeW, (SearchBarHeight - 22f) * 0.5f, scopeW, 22f);
                c.FillRoundedRect(sr, 6f, _palette.SubtleControlFill);
                c.DrawText(scopeTag, sr, _palette.TextSecondary, 10.5f, TextFontRole.Primary, TextWeight.Medium, centerH: true);
            }

            if (string.IsNullOrWhiteSpace(_queryInput.Text))
                return;

            // 2. Top Divider
            c.FillRect(new RectF(12f, SearchBarHeight, w - 24f, 1f), _palette.Divider);

            float bodyTop = SearchBarHeight + 1f;
            float bodyH = h - bodyTop - 1f - FooterHeight;
            float listW = _isPreviewOpen ? (w - PreviewPaneWidth - 1f) : w;

            // 3. Results List
            if (_results.Count == 0)
            {
                c.DrawText("No matching results", new RectF(16f, bodyTop + (bodyH - 20f) * 0.5f, listW - 32f, 20f), _palette.TextMuted, 12.5f, centerH: true);
            }
            else
            {
                int visibleCount = Math.Min(MaxVisibleRows, _results.Count - _scrollOffsetRows);
                for (int vi = 0; vi < visibleCount; vi++)
                {
                    int idx = _scrollOffsetRows + vi;
                    var item = _results[idx];
                    float ry = bodyTop + 6f + vi * RowHeight;
                    var rowRect = new RectF(8f, ry, listW - 16f, RowHeight - 2f);
                    string rowId = $"spot.row.{idx}";
                    bool selected = idx == _selectedIndex;
                    bool hovered = _hoveredId == rowId;

                    if (selected)
                    {
                        c.FillRoundedRect(rowRect, 6f, _palette.AccentSoftFill);
                        c.StrokeRoundedRect(rowRect, 6f, _palette.AccentBorder, 1f);
                    }
                    else if (hovered)
                    {
                        c.FillRoundedRect(rowRect, 6f, _palette.HoverPillFill);
                    }

                    // Icon or color swatch
                    var iconBox = new RectF(rowRect.Left + 10f, rowRect.CenterY - 11f, 22f, 22f);
                    if (item.Kind == SpotlightItemKind.Color && TryParseHexColor(item.AccentHex, out var swatch))
                    {
                        c.FillRoundedRect(iconBox, 6f, swatch);
                        c.StrokeRoundedRect(iconBox, 6f, _palette.SpecularRimTop, 1f);
                    }
                    else if (!string.IsNullOrWhiteSpace(item.IconSourcePath) &&
                             _loop.Graphics.IconCache.TryGet(item.IconSourcePath, 0, 36, out var bmp) && bmp is not null)
                    {
                        c.DrawBitmap(bmp, iconBox, 1f, 4f);
                    }
                    else
                    {
                        string svg = CoveIconPaths.FromLegacyGlyph(item.IconGlyph ?? "\uE721");
                        c.DrawIcon(svg, iconBox.Left + 3f, iconBox.Top + 3f, 16f, selected ? _palette.Accent : _palette.TextSecondary);
                    }

                    // Right badge
                    float badgeW = 0f;
                    if (!string.IsNullOrWhiteSpace(item.BadgeText))
                    {
                        string badge = item.BadgeText.Length > 20 ? item.BadgeText[..19] + "…" : item.BadgeText;
                        badgeW = Math.Clamp(badge.Length * 6.2f + 14f, 36f, 132f);
                        var br = new RectF(rowRect.Right - badgeW - 8f, rowRect.CenterY - 10f, badgeW, 20f);
                        c.FillRoundedRect(br, 5f, _palette.SubtleControlFill);
                        c.DrawText(badge, br, _palette.TextMuted, 10f, centerH: true);
                    }

                    float textX = iconBox.Right + 10f;
                    float textW = MathF.Max(60f, rowRect.Right - textX - badgeW - 18f);
                    c.DrawHighlightedText(
                        item.Title,
                        item.MatchedTitleIndices,
                        new RectF(textX, rowRect.Top + 3f, textW, 18f),
                        _palette.TextPrimary,
                        _palette.Accent,
                        fontSize: 13f,
                        role: TextFontRole.Primary,
                        weight: TextWeight.Medium);

                    if (!string.IsNullOrWhiteSpace(item.Subtitle))
                    {
                        c.DrawText(item.Subtitle, new RectF(textX, rowRect.Top + 21f, textW, 14f), _palette.TextMuted, 10.5f);
                    }

                    _localHits.Add(new HitNode(rowId, ComposeLayers.Overlay, rowRect.Translate(_x, _y), CornerRadius: 6f, AllowWheel: true, Cursor: HitCursor.Hand));
                }
            }

            // 4. Contextual Preview Pane
            if (_isPreviewOpen)
            {
                c.FillRect(new RectF(listW, bodyTop + 10f, 1f, bodyH - 20f), _palette.Divider);
                DrawPreviewPane(c, new RectF(listW + 1f, bodyTop, PreviewPaneWidth, bodyH));
            }

            // 5. Minimal Footer
            float footY = h - FooterHeight;
            c.FillRect(new RectF(12f, footY - 1f, w - 24f, 1f), _palette.Divider);
            string status = SelectedResult is { } sel ? sel.Subtitle : (_coordinator.IsEverythingConnected ? "Everything Ready" : "Instant Search");
            c.DrawText(status, new RectF(16f, footY, w - 240f, FooterHeight), _palette.TextMuted, 10.5f);

            DrawFooterKeys(c, w, footY);
        });

        SyncHitNodes();
    }

    private void DrawPreviewPane(Canvas2D c, RectF box)
    {
        var p = _activePreview;
        if (p is null)
        {
            c.DrawText("Loading preview…", new RectF(box.Left + 14f, box.Top + 20f, box.Width - 28f, 18f), _palette.TextMuted, 11.5f);
            return;
        }

        float x = box.Left + 14f;
        float y = box.Top + 14f;
        float cw = box.Width - 28f;

        if (!string.IsNullOrEmpty(p.ColorHex) && TryParseHexColor(p.ColorHex, out var swatch))
        {
            var sr = new RectF(x, y, cw, 64f);
            c.FillRoundedRect(sr, 8f, swatch);
            c.StrokeRoundedRect(sr, 8f, _palette.SpecularRimTop, 1f);
            y += 74f;
        }
        else if (_previewImage is not null)
        {
            float aspect = (float)_previewImage.Width / Math.Max(1, _previewImage.Height);
            float ih = MathF.Min(120f, cw / MathF.Max(0.4f, aspect));
            float iw = MathF.Min(cw, ih * aspect);
            c.DrawBitmap(_previewImage, new RectF(x + (cw - iw) * 0.5f, y, iw, ih), 1f, 6f);
            y += ih + 10f;
        }

        c.DrawText(p.Title, new RectF(x, y, cw, 20f), _palette.TextPrimary, 13.5f, TextFontRole.Display, TextWeight.SemiBold);
        y += 22f;
        if (!string.IsNullOrWhiteSpace(p.Subtitle))
        {
            c.DrawText(p.Subtitle, new RectF(x, y, cw, 16f), _palette.TextSecondary, 11f);
            y += 20f;
        }

        if (!string.IsNullOrWhiteSpace(p.BodyText))
        {
            float bh = MathF.Min(110f, box.Bottom - y - 12f);
            if (bh > 24f)
            {
                var bodyRect = new RectF(x, y, cw, bh);
                c.FillRoundedRect(bodyRect, 6f, _palette.SubtleControlFill);
                c.DrawText(p.BodyText, bodyRect.Inflate(-8f, -6f), _palette.TextSecondary, 10.5f, TextFontRole.Mono, TextWeight.Regular, centerV: false);
                y += bh + 8f;
            }
        }

        if (p.Metadata is not null)
        {
            foreach (var kv in p.Metadata)
            {
                if (y + 18f > box.Bottom - 8f) break;
                c.DrawText(kv.Key, new RectF(x, y, 76f, 16f), _palette.TextMuted, 10.5f);
                c.DrawText(kv.Value, new RectF(x + 80f, y, cw - 80f, 16f), _palette.TextPrimary, 10.5f, rightAlign: true);
                y += 18f;
            }
        }
    }

    private void DrawFooterKeys(Canvas2D c, float w, float footY)
    {
        (string K, string L)[] hints = [("↵", "Open"), ("Ctrl+K", "Actions"), ("Ctrl+P", "Preview")];
        float x = w - 14f;
        for (int i = hints.Length - 1; i >= 0; i--)
        {
            var (k, l) = hints[i];
            float lw = l.Length * 5.8f + 6f;
            x -= lw;
            c.DrawText(l, new RectF(x, footY, lw, FooterHeight), _palette.TextMuted, 10f);
            float kw = MathF.Max(20f, k.Length * 6f + 8f);
            x -= kw + 4f;
            var kr = new RectF(x, footY + 6f, kw, 18f);
            c.FillRoundedRect(kr, 4f, _palette.SubtleControlFill);
            c.DrawText(k, kr, _palette.TextPrimary, 9.5f, TextFontRole.Mono, TextWeight.Medium, centerH: true);
            x -= 8f;
        }
    }

    private void RepaintActionPanel()
    {
        if (!_isActionPanelOpen || _disposed) return;
        _host.HitTree.RemoveByPrefix(ActionHitPrefix);

        _actionSurface.Paint(_actW, _actH, _host.DpiScale, (c, w, h) =>
        {
            c.Clear();
            float y = 5f;
            for (int i = 0; i < _actions.Count; i++)
            {
                if (y + 30f > h) break;
                var a = _actions[i];
                var r = new RectF(5f, y, w - 10f, 28f);
                string id = $"{ActionHitPrefix}{i}";
                bool selected = i == _selectedActionIndex || _hoveredId == id;

                if (selected)
                    c.FillRoundedRect(r, 6f, a.IsDanger ? _palette.StateDangerSoftFill : _palette.AccentSoftFill);

                RgbaColor fg = a.IsDanger ? _palette.StateDanger : _palette.TextPrimary;
                c.DrawIcon(CoveIconPaths.FromLegacyGlyph(a.IconGlyph), r.Left + 8f, r.CenterY - 6f, 12f, a.IsDanger ? _palette.StateDanger : _palette.TextSecondary);
                c.DrawText(a.Label, new RectF(r.Left + 26f, r.Top, r.Width - 104f, r.Height), fg, 11.5f, TextFontRole.Primary, TextWeight.Medium);

                if (!string.IsNullOrEmpty(a.ShortcutHint))
                    c.DrawText(a.ShortcutHint, new RectF(r.Right - 72f, r.Top, 64f, r.Height), _palette.TextMuted, 9.5f, TextFontRole.Mono, TextWeight.Regular, rightAlign: true);

                _host.HitTree.Add(new HitNode(id, ComposeLayers.NestedMenu, r.Translate(_actX, _actY), CornerRadius: 6f, Cursor: HitCursor.Hand));
                y += 30f;
            }
        });

        _host.HitTree.Add(new HitNode("spot.act.panel", ComposeLayers.NestedMenu, new RectF(_actX, _actY, _actW, _actH), CornerRadius: 8f));
        _host.RebuildInputRegion();
    }

    private void SyncHitNodes()
    {
        _host.HitTree.RemoveByPrefix(HitPrefix);
        if (!_isOpen) return;

        _host.HitTree.Add(new HitNode("spot.panel", ComposeLayers.Overlay, new RectF(_x, _y, _w, _h), CornerRadius: 8f, AllowWheel: true, AcceptsFocus: true));
        foreach (var h in _localHits)
            _host.HitTree.Add(h);
        if (_isActionPanelOpen)
            RepaintActionPanel();
        else
            _host.RebuildInputRegion();
    }

    public bool HandleHover(HoverTransition t)
    {
        if (!_isOpen) return false;
        string? next = t.Current?.Id is { } id && id.StartsWith(HitPrefix, StringComparison.Ordinal) ? id : null;
        if (!string.Equals(_hoveredId, next, StringComparison.Ordinal))
        {
            _hoveredId = next;
            if (_isActionPanelOpen && next is not null && next.StartsWith(ActionHitPrefix, StringComparison.Ordinal) &&
                int.TryParse(next.AsSpan(ActionHitPrefix.Length), out int aIdx) && aIdx >= 0 && aIdx < _actions.Count)
            {
                _selectedActionIndex = aIdx;
                RepaintActionPanel();
            }
            else
            {
                RepaintMain();
            }
        }
        return next is not null;
    }

    public bool HandlePointerDown(PointerEvent e)
    {
        if (!_isOpen) return false;

        if (_isActionPanelOpen)
        {
            if (e.Target?.Id is { } aid && aid.StartsWith(ActionHitPrefix, StringComparison.Ordinal))
            {
                if (int.TryParse(aid.AsSpan(ActionHitPrefix.Length), out int aIdx) && aIdx >= 0 && aIdx < _actions.Count)
                {
                    _selectedActionIndex = aIdx;
                    ExecuteSelectedAction();
                }
                return true;
            }
            CloseActionPanel();
            if (e.Target is null || !e.Target.Id.StartsWith(HitPrefix, StringComparison.Ordinal))
            {
                Close();
                return true;
            }
            return true;
        }

        if (e.Target is null || !e.Target.Id.StartsWith(HitPrefix, StringComparison.Ordinal))
        {
            Close();
            return true;
        }

        if (e.Target.Id.StartsWith("spot.row.", StringComparison.Ordinal) &&
            int.TryParse(e.Target.Id.AsSpan("spot.row.".Length), out int idx) &&
            idx >= 0 && idx < _results.Count)
        {
            _selectedIndex = idx;
            ExecutePrimary(secondaryShift: false);
            return true;
        }

        return true;
    }

    public bool HandleWheel(WheelEvent e)
    {
        if (!_isOpen || _results.Count == 0) return false;
        MoveSelection(e.Delta < 0 ? +1 : -1);
        return true;
    }

    public bool HandleKeyDown(KeyInputEvent e)
    {
        if (!_isOpen) return false;

        if (e.VirtualKey == 0x1B) // Esc
        {
            HandleEscape();
            return true;
        }

        if (_isActionPanelOpen)
        {
            switch (e.VirtualKey)
            {
                case 0x26: // Up
                    _selectedActionIndex = (_selectedActionIndex - 1 + _actions.Count) % _actions.Count;
                    RepaintActionPanel();
                    return true;
                case 0x28: // Down
                    _selectedActionIndex = (_selectedActionIndex + 1) % _actions.Count;
                    RepaintActionPanel();
                    return true;
                case 0x0D: // Enter
                    ExecuteSelectedAction();
                    return true;
                case 0x09: // Tab
                case 'K' when e.Ctrl:
                    CloseActionPanel();
                    return true;
            }
            return true;
        }

        if (e.Ctrl && e.VirtualKey == 'K' || e.VirtualKey == 0x09) // Ctrl+K or Tab -> Action Panel
        {
            OpenActionPanel();
            return true;
        }

        if (e.Ctrl && e.VirtualKey == 'P') // Toggle Preview Pane
        {
            _manualPreviewOverride = !_isPreviewOpen;
            UpdatePreviewState();
            SyncLayout(animate: true);
            RepaintMain();
            return true;
        }

        if (e.Ctrl && e.VirtualKey == 'C' && !_queryInput.HasSelection && SelectedResult?.QuickCopyText is { } quickCopy)
        {
            _clipboard.CopyText(quickCopy);
            _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE8C8", "Copied", DurationMs: 900));
            Close();
            return true;
        }

        switch (e.VirtualKey)
        {
            case 0x26: // Up
                MoveSelection(-1);
                return true;
            case 0x28: // Down
                MoveSelection(+1);
                return true;
            case 0x0D: // Enter
                ExecutePrimary(secondaryShift: e.Shift);
                return true;
        }

        if (_queryInput.HandleKeyDown(e))
        {
            RepaintMain();
            return true;
        }

        return true;
    }

    public bool HandleChar(char ch)
    {
        if (!_isOpen || _isActionPanelOpen) return false;
        if (_queryInput.HandleChar(ch))
        {
            RepaintMain();
            return true;
        }
        return false;
    }

    private void MoveSelection(int delta)
    {
        if (_results.Count == 0) return;
        _selectedIndex = (_selectedIndex + delta + _results.Count) % _results.Count;
        if (_selectedIndex < _scrollOffsetRows) _scrollOffsetRows = _selectedIndex;
        if (_selectedIndex >= _scrollOffsetRows + MaxVisibleRows) _scrollOffsetRows = _selectedIndex - MaxVisibleRows + 1;
        UpdatePreviewState();
        SyncLayout(animate: true);
        RepaintMain();
    }

    private static string DetectScopeTag(string q)
    {
        if (q.StartsWith('>')) return "Shell";
        if (q.StartsWith("f ", StringComparison.OrdinalIgnoreCase)) return "Files";
        if (q.StartsWith("cb ", StringComparison.OrdinalIgnoreCase) || q.Equals("cb", StringComparison.OrdinalIgnoreCase)) return "Clipboard";
        if (q.StartsWith(';')) return "Snippets";
        if (q.StartsWith("b ", StringComparison.OrdinalIgnoreCase)) return "Bookmarks";
        if (q.StartsWith("s ", StringComparison.OrdinalIgnoreCase)) return "Settings";
        if (q.StartsWith("kill", StringComparison.OrdinalIgnoreCase)) return "Processes";
        if (q.StartsWith('!')) return "Web";
        return string.Empty;
    }

    private static bool TryParseHexColor(string? hex, out RgbaColor color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        string s = hex.TrimStart('#');
        if (s.Length == 6 &&
            byte.TryParse(s[0..2], System.Globalization.NumberStyles.HexNumber, null, out byte r) &&
            byte.TryParse(s[2..4], System.Globalization.NumberStyles.HexNumber, null, out byte g) &&
            byte.TryParse(s[4..6], System.Globalization.NumberStyles.HexNumber, null, out byte b))
        {
            color = RgbaColor.FromRgb(r, g, b);
            return true;
        }
        return false;
    }

    private void CancelAsyncTasks()
    {
        _asyncSearchCts?.Cancel();
        _asyncSearchCts?.Dispose();
        _asyncSearchCts = null;
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _queryInput.TextChanged -= OnQueryChanged;
        Close();
        _actionSurface.Dispose();
        _actionGlass.Dispose();
        _surface.Dispose();
        _glass.Dispose();
    }
}
