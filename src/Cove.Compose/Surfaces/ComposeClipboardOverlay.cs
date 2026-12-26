using Cove.Compose.Host;
using Cove.Compose.Interop;
using Cove.Compose.Primitives;
using Cove.Compose.Rendering;
using Cove.Core.Compose;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.Core.Icons;
using Cove.Core.Physics;
using Cove.Core.Theme;

namespace Cove.Compose.Surfaces;

/// <summary>
/// Composition-native Cove Indirect Glass Clipboard History &amp; Quick Snippets popup (Alt+V).
/// 768x472 split-pane glass overlay with debounced search, 5 segmented filter tabs,
/// scrollable list, pause/clear controls, and a bounded 12-entry LRU image preview cache
/// that clears completely on hide so 0 MB is retained while closed.
/// </summary>
public sealed class ComposeClipboardOverlay : IDisposable
{
    public const string HitPrefix = "clip.";

    private const float PanelWidth = 768f;
    private const float PanelHeight = 472f;
    private const float SearchHeight = 48f;
    private const float TabsHeight = 36f;
    private const float FooterHeight = 32f;
    private const float ListPaneWidth = 336f;
    private const float RowHeight = 52f;
    private const int MaxPreviewCache = 12;
    private const long DeactivateGraceMs = 180;

    private enum FilterTab : byte { All, Text, Images, Pinned, Snippets }

    private sealed record DisplayRow(
        string Key,
        string Title,
        string Subtitle,
        string IconSvg,
        bool IsPinned,
        ClipboardEntry? Entry,
        SnippetItem? Snippet);

    private readonly ComposeAppLoop _loop;
    private readonly MonitorHost _host;
    private readonly IClipboardHistoryService _clipboard;
    private readonly ISnippetStore _snippets;
    private readonly ISettingsStore _settingsStore;
    private readonly IWindowEffectsService _effects;
    private readonly IOsdBus _osd;

    private readonly GlassSurfaceNode _glass;
    private readonly PaintedSurface _surface;
    private readonly ComposeTextInput _searchInput = new() { Placeholder = "Search clipboard history & snippets…" };
    private readonly List<HitNode> _localHits = new(64);
    private readonly List<DisplayRow> _rows = new(64);

    // Bounded 12-entry LRU preview bitmap cache — cleared completely on hide!
    private readonly Dictionary<string, LinkedListNode<(string Key, DecodedBitmap Bmp)>> _previewMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<(string Key, DecodedBitmap Bmp)> _previewLru = new();

    private CoveThemePalette _palette;
    private FilterTab _activeTab = FilterTab.All;
    private int _selectedIndex;
    private int _scrollRow;
    private bool _isOpen;
    private long _openedAtTickMs;
    private string? _hoveredId;
    private nuint _caretTimer;
    private nuint _debounceTimer;
    private float _x, _y;
    private bool _disposed;

    public bool IsOpen => _isOpen;

    public ComposeClipboardOverlay(
        ComposeAppLoop loop,
        MonitorHost host,
        IClipboardHistoryService clipboard,
        ISnippetStore snippets,
        ISettingsStore settingsStore,
        IWindowEffectsService effects,
        IOsdBus osd,
        CoveThemePalette palette)
    {
        _loop = loop;
        _host = host;
        _clipboard = clipboard;
        _snippets = snippets;
        _settingsStore = settingsStore;
        _effects = effects;
        _osd = osd;
        _palette = palette;

        _searchInput.ReadClipboardText = NativeHelpers.TryReadClipboardUnicodeText;
        _searchInput.WriteClipboardText = _clipboard.CopyText;
        _searchInput.TextChanged += OnSearchTextChanged;
        _clipboard.HistoryChanged += OnHistoryChanged;

        _glass = new GlassSurfaceNode(_loop.Graphics, GlassBackdropMode.HostAcrylic, withMicroGrain: false, dpiScale: _host.DpiScale);
        _glass.SetVisible(false);
        _surface = new PaintedSurface(_loop.Graphics, 4, 4, _host.DpiScale);
        _glass.ContentContainer.Children.InsertAtTop(_surface.Visual);
        _host.GetLayer(ComposeLayers.Overlay).Children.InsertAtTop(_glass.RootVisual);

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
        if (_isOpen) Repaint();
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
        _activeTab = FilterTab.All;
        _selectedIndex = 0;
        _scrollRow = 0;
        _hoveredId = null;

        _searchInput.Clear();
        _searchInput.SetFocused(true);

        _x = MathF.Round((_host.WidthDip - PanelWidth) * 0.5f);
        _y = MathF.Round((_host.HeightDip - PanelHeight) * 0.5f);

        _glass.SetVisible(true);
        _glass.SnapBoundsDip(_x, _y - 8f, PanelWidth, PanelHeight, 8f);
        _glass.SnapOpacity(0f);
        _glass.SnapScale(0.972f);
        _glass.AnimateBoundsDip(_x, _y, PanelWidth, PanelHeight, 8f, SpringConfig.SpotlightOpen);
        _glass.AnimateOpacity(1f, SpringConfig.SpotlightOpen);
        _glass.AnimateScale(1f, SpringConfig.SpotlightOpen);

        _host.SetModalMode(acceptKeyboardFocus: true, catchOutsideClicks: true, _effects);
        _host.PositionImeWindow(_x + 48f, _y + 38f);

        _loop.StopTimer(ref _caretTimer);
        _caretTimer = _loop.StartTimer(530, () =>
        {
            if (_isOpen)
            {
                _searchInput.ToggleCaretBlink();
                Repaint();
            }
        });

        RebuildList();
    }

    public void Close()
    {
        if (!_isOpen) return;
        _isOpen = false;
        _searchInput.SetFocused(false);
        _loop.StopTimer(ref _caretTimer);
        _loop.StopTimer(ref _debounceTimer);

        // Zero RAM retained when closed: evict all decoded image previews
        _previewMap.Clear();
        _previewLru.Clear();
        _rows.Clear();

        _glass.SetVisible(false);
        _surface.ShrinkToMinimal(trimDevice: true);
        _host.HitTree.RemoveByPrefix(HitPrefix);
        _host.SetModalMode(acceptKeyboardFocus: false, catchOutsideClicks: false);
    }

    public void HandleEscapeAsync() => _loop.Post(Close);

    public void HandleWindowDeactivated()
    {
        if (!_isOpen) return;
        if (Environment.TickCount64 - _openedAtTickMs < DeactivateGraceMs)
            return;
        Close();
    }

    private void OnSearchTextChanged(string _)
    {
        if (!_isOpen) return;
        _loop.StopTimer(ref _debounceTimer);
        _debounceTimer = _loop.StartTimer(60, () =>
        {
            _loop.StopTimer(ref _debounceTimer);
            if (_isOpen) RebuildList();
        });
    }

    private void OnHistoryChanged(object? sender, EventArgs e)
    {
        if (_isOpen)
            _loop.Post(RebuildList);
    }

    private void RebuildList()
    {
        _rows.Clear();
        string q = _searchInput.Text.Trim();

        if (_activeTab == FilterTab.Snippets)
        {
            foreach (var s in _snippets.GetAll())
            {
                if (!string.IsNullOrEmpty(q) &&
                    !s.Title.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                    !s.Keyword.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                    !s.Content.Contains(q, StringComparison.OrdinalIgnoreCase))
                    continue;

                _rows.Add(new DisplayRow(
                    $"snip:{s.Id}",
                    s.Title,
                    $"{s.Keyword} · Snippet",
                    CoveIconPaths.Code,
                    IsPinned: true,
                    Entry: null,
                    Snippet: s));
            }
        }
        else
        {
            foreach (var e in _clipboard.GetEntries())
            {
                if (_activeTab == FilterTab.Text && e.Kind is not (ClipboardContentKind.Text or ClipboardContentKind.Code or ClipboardContentKind.Url))
                    continue;
                if (_activeTab == FilterTab.Images && e.Kind != ClipboardContentKind.Image)
                    continue;
                if (_activeTab == FilterTab.Pinned && !e.IsPinned)
                    continue;

                if (!string.IsNullOrEmpty(q))
                {
                    string hay = e.FullText ?? e.PreviewText;
                    if (!hay.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                        !(e.SourceApp?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false))
                        continue;
                }

                string icon = e.Kind switch
                {
                    ClipboardContentKind.Image => CoveIconPaths.ImageFrame,
                    ClipboardContentKind.Code => CoveIconPaths.Code,
                    ClipboardContentKind.Url => CoveIconPaths.Globe,
                    ClipboardContentKind.Files => CoveIconPaths.Folder,
                    _ => CoveIconPaths.Clipboard
                };
                string sub = $"{e.SourceApp ?? "Clipboard"} · {FormatRelTime(e.CapturedAtUtc)}";
                _rows.Add(new DisplayRow($"cb:{e.Id}", e.PreviewText, sub, icon, e.IsPinned, e, null));
            }
        }

        _selectedIndex = _rows.Count > 0 ? Math.Clamp(_selectedIndex, 0, _rows.Count - 1) : 0;
        EnsureSelectionVisible();
        EnsureSelectedPreviewImageLoaded();
        Repaint();
    }

    private void EnsureSelectionVisible()
    {
        int visibleRows = ComputeVisibleRowCapacity();
        if (_selectedIndex < _scrollRow) _scrollRow = _selectedIndex;
        if (_selectedIndex >= _scrollRow + visibleRows) _scrollRow = Math.Max(0, _selectedIndex - visibleRows + 1);
    }

    private static int ComputeVisibleRowCapacity()
    {
        float bodyH = PanelHeight - SearchHeight - TabsHeight - 1f - 1f - FooterHeight - 12f;
        return Math.Max(1, (int)(bodyH / RowHeight));
    }

    private void EnsureSelectedPreviewImageLoaded()
    {
        if (_selectedIndex < 0 || _selectedIndex >= _rows.Count) return;
        var entry = _rows[_selectedIndex].Entry;
        if (entry?.Kind != ClipboardContentKind.Image || string.IsNullOrEmpty(entry.ImagePath))
            return;

        string path = entry.ImagePath;
        if (_previewMap.TryGetValue(path, out var existing))
        {
            _previewLru.Remove(existing);
            _previewLru.AddFirst(existing);
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                if (!File.Exists(path)) return;
                byte[] bytes = File.ReadAllBytes(path);
                var bmp = _loop.Graphics.IconCache.DecodeBytes(bytes, 400);
                if (bmp is null) return;

                _loop.Post(() =>
                {
                    if (!_isOpen || _disposed) return;
                    if (_previewMap.TryGetValue(path, out var node))
                    {
                        _previewLru.Remove(node);
                        _previewLru.AddFirst(node);
                    }
                    else
                    {
                        while (_previewLru.Count >= MaxPreviewCache && _previewLru.Last is { } oldest)
                        {
                            _previewLru.RemoveLast();
                            _previewMap.Remove(oldest.Value.Key);
                        }
                        var added = _previewLru.AddFirst((path, bmp));
                        _previewMap[path] = added;
                    }
                    Repaint();
                });
            }
            catch { }
        });
    }

    private void PasteSelected(bool plainText)
    {
        if (_selectedIndex < 0 || _selectedIndex >= _rows.Count) return;
        var row = _rows[_selectedIndex];
        Close();
        if (row.Entry is not null)
            _clipboard.PasteEntry(row.Entry, plainTextOnly: plainText);
        else if (row.Snippet is not null)
            _clipboard.PasteTextDirectly(_snippets.ExpandTokens(row.Snippet.Content));
    }

    private void Repaint()
    {
        if (_disposed || !_isOpen) return;
        _localHits.Clear();

        _surface.Paint(PanelWidth, PanelHeight, _host.DpiScale, (c, w, h) =>
        {
            c.Clear();

            // 1. Search header
            c.DrawIcon(CoveIconPaths.Clipboard, 16f, (SearchHeight - 16f) * 0.5f, 16f, _palette.Accent);
            _searchInput.Render(c, new RectF(44f, 0f, w - 122f, SearchHeight), _palette, fontSize: 15f, role: TextFontRole.Display);

            // Pause + Clear Unpinned buttons
            var pauseRect = new RectF(w - 72f, 10f, 28f, 28f);
            bool paused = _clipboard.IsPaused;
            c.FillRoundedRect(pauseRect, 6f, paused ? _palette.AccentSoftFill : (_hoveredId == "clip.pause" ? _palette.HoverPillFill : RgbaColor.Transparent));
            c.DrawIcon(paused ? CoveIconPaths.PlayOutline : CoveIconPaths.PauseOutline, pauseRect.CenterX - 6.5f, pauseRect.CenterY - 6.5f, 13f, paused ? _palette.Accent : _palette.TextSecondary);
            _localHits.Add(new HitNode("clip.pause", ComposeLayers.Overlay, pauseRect.Translate(_x, _y), CornerRadius: 6f, Cursor: HitCursor.Hand));

            var clearRect = new RectF(w - 40f, 10f, 28f, 28f);
            c.FillRoundedRect(clearRect, 6f, _hoveredId == "clip.clear" ? _palette.StateDangerSoftFill : RgbaColor.Transparent);
            c.DrawIcon(CoveIconPaths.Trash, clearRect.CenterX - 6.5f, clearRect.CenterY - 6.5f, 13f, _hoveredId == "clip.clear" ? _palette.StateDanger : _palette.TextSecondary);
            _localHits.Add(new HitNode("clip.clear", ComposeLayers.Overlay, clearRect.Translate(_x, _y), CornerRadius: 6f, Cursor: HitCursor.Hand));

            // 2. Segmented Filter Track
            float tabY = SearchHeight + 2f;
            (FilterTab Tab, string Label)[] tabs =
            [
                (FilterTab.All, "All"),
                (FilterTab.Text, "Text"),
                (FilterTab.Images, "Images"),
                (FilterTab.Pinned, "Pinned"),
                (FilterTab.Snippets, "Snippets")
            ];
            float trackW = 356f;
            var trackRect = new RectF(12f, tabY, trackW, 28f);
            c.FillRoundedRect(trackRect, 8f, _palette.GlassCardFill);
            c.StrokeRoundedRect(trackRect, 8f, _palette.Divider, 1f);

            float tw = (trackW - 4f) / tabs.Length;
            for (int i = 0; i < tabs.Length; i++)
            {
                var (tab, label) = tabs[i];
                var tr = new RectF(trackRect.Left + 2f + i * tw, trackRect.Top + 2f, tw, 24f);
                string tid = $"clip.tab.{tab}";
                bool active = tab == _activeTab;
                if (active)
                {
                    c.FillRoundedRect(tr, 6f, _palette.AccentSoftFill);
                    c.StrokeRoundedRect(tr, 6f, _palette.AccentBorder, 1f);
                }
                else if (_hoveredId == tid)
                {
                    c.FillRoundedRect(tr, 6f, _palette.HoverPillFill);
                }
                c.DrawText(label, tr, active ? _palette.Accent : _palette.TextSecondary, 11.5f, TextFontRole.Primary, active ? TextWeight.SemiBold : TextWeight.Medium, centerH: true);
                _localHits.Add(new HitNode(tid, ComposeLayers.Overlay, tr.Translate(_x, _y), CornerRadius: 6f, Cursor: HitCursor.Hand));
            }

            // 3. Top Divider
            float bodyTop = SearchHeight + TabsHeight + 1f;
            float bodyH = h - bodyTop - 1f - FooterHeight;
            c.FillRect(new RectF(12f, bodyTop - 1f, w - 24f, 1f), _palette.Divider);

            // 4. Left List Pane
            int cap = ComputeVisibleRowCapacity();
            if (_rows.Count == 0)
            {
                c.DrawText("No items in this filter", new RectF(16f, bodyTop + 32f, ListPaneWidth - 32f, 20f), _palette.TextMuted, 12f, centerH: true);
            }
            else
            {
                int count = Math.Min(cap, _rows.Count - _scrollRow);
                for (int vi = 0; vi < count; vi++)
                {
                    int idx = _scrollRow + vi;
                    var row = _rows[idx];
                    var rr = new RectF(8f, bodyTop + 6f + vi * RowHeight, ListPaneWidth - 16f, RowHeight - 4f);
                    string rid = $"clip.row.{idx}";
                    bool selected = idx == _selectedIndex;
                    bool hover = _hoveredId == rid;

                    if (selected)
                    {
                        c.FillRoundedRect(rr, 6f, _palette.AccentSoftFill);
                        c.StrokeRoundedRect(rr, 6f, _palette.AccentBorder, 1f);
                    }
                    else if (hover)
                    {
                        c.FillRoundedRect(rr, 6f, _palette.HoverPillFill);
                    }

                    c.DrawIcon(row.IconSvg, rr.Left + 10f, rr.CenterY - 7f, 14f, selected ? _palette.Accent : _palette.TextSecondary);
                    c.DrawText(row.Title, new RectF(rr.Left + 32f, rr.Top + 6f, rr.Width - 58f, 18f), _palette.TextPrimary, 12f, TextFontRole.Primary, TextWeight.Medium);
                    c.DrawText(row.Subtitle, new RectF(rr.Left + 32f, rr.Top + 26f, rr.Width - 58f, 15f), _palette.TextMuted, 10f);

                    if (row.IsPinned)
                        c.DrawIcon(CoveIconPaths.Pin, rr.Right - 22f, rr.CenterY - 5.5f, 11f, _palette.Accent);

                    _localHits.Add(new HitNode(rid, ComposeLayers.Overlay, rr.Translate(_x, _y), CornerRadius: 6f, AllowWheel: true, Cursor: HitCursor.Hand));
                }
            }

            // Vertical divider
            c.FillRect(new RectF(ListPaneWidth, bodyTop + 8f, 1f, bodyH - 16f), _palette.Divider);

            // 5. Right Preview Pane
            DrawPreviewPane(c, new RectF(ListPaneWidth + 1f, bodyTop, w - ListPaneWidth - 1f, bodyH));

            // 6. Footer
            float footY = h - FooterHeight;
            c.FillRect(new RectF(12f, footY - 1f, w - 24f, 1f), _palette.Divider);
            string info = paused ? "Capture paused" : $"{_rows.Count} items";
            c.DrawText(info, new RectF(16f, footY, 200f, FooterHeight), paused ? _palette.StateWarning : _palette.TextMuted, 11f, tabularNumerals: true);

            (string K, string L)[] hints = [("↵", "Paste"), ("⇧↵", "Plain"), ("Ctrl+P", "Pin"), ("Del", "Remove"), ("Esc", "Close")];
            float hx = w - 14f;
            for (int i = hints.Length - 1; i >= 0; i--)
            {
                var (k, l) = hints[i];
                float lw = l.Length * 5.8f + 6f;
                hx -= lw;
                c.DrawText(l, new RectF(hx, footY, lw, FooterHeight), _palette.TextMuted, 10f);
                float kw = MathF.Max(20f, k.Length * 6f + 8f);
                hx -= kw + 4f;
                var kr = new RectF(hx, footY + 7f, kw, 18f);
                c.FillRoundedRect(kr, 4f, _palette.SubtleControlFill);
                c.DrawText(k, kr, _palette.TextPrimary, 9.5f, TextFontRole.Mono, TextWeight.Medium, centerH: true);
                hx -= 8f;
            }
        });

        SyncHitNodes();
    }

    private void DrawPreviewPane(Canvas2D c, RectF box)
    {
        if (_selectedIndex < 0 || _selectedIndex >= _rows.Count)
        {
            c.DrawText("Select a clip to preview", box, _palette.TextMuted, 12f, centerH: true);
            return;
        }

        var row = _rows[_selectedIndex];
        float x = box.Left + 16f;
        float y = box.Top + 14f;
        float cw = box.Width - 32f;

        if (row.Entry is { } entry)
        {
            string head = $"{entry.SourceApp ?? "Clipboard"} · {entry.CapturedAtUtc.ToLocalTime():ddd HH:mm}";
            c.DrawText(head, new RectF(x, y, cw - 72f, 18f), _palette.TextSecondary, 11.5f, TextFontRole.Primary, TextWeight.SemiBold);

            // Inline Paste button
            var pBtn = new RectF(box.Right - 82f, y - 3f, 66f, 24f);
            c.FillRoundedRect(pBtn, 6f, _hoveredId == "clip.paste" ? _palette.Accent : _palette.AccentSoftFill);
            c.DrawText("Paste", pBtn, _hoveredId == "clip.paste" ? _palette.AccentForeground : _palette.Accent, 11f, TextFontRole.Primary, TextWeight.SemiBold, centerH: true);
            _localHits.Add(new HitNode("clip.paste", ComposeLayers.Overlay, pBtn.Translate(_x, _y), CornerRadius: 6f, Cursor: HitCursor.Hand));
            y += 28f;

            if (entry.Kind == ClipboardContentKind.Image && !string.IsNullOrEmpty(entry.ImagePath))
            {
                if (_previewMap.TryGetValue(entry.ImagePath, out var node))
                {
                    var bmp = node.Value.Bmp;
                    float maxH = box.Bottom - y - 16f;
                    float aspect = (float)bmp.Width / Math.Max(1, bmp.Height);
                    float ih = MathF.Min(maxH, cw / MathF.Max(0.25f, aspect));
                    float iw = MathF.Min(cw, ih * aspect);
                    c.DrawBitmap(bmp, new RectF(x + (cw - iw) * 0.5f, y, iw, ih), 1f, 8f);
                }
                else
                {
                    c.DrawText("Loading image…", new RectF(x, y + 20f, cw, 20f), _palette.TextMuted, 11.5f);
                }
            }
            else
            {
                string body = entry.FullText ?? entry.PreviewText;
                var card = new RectF(x, y, cw, box.Bottom - y - 14f);
                c.FillRoundedRect(card, 8f, _palette.SubtleControlFill);
                var role = entry.Kind == ClipboardContentKind.Code ? TextFontRole.Mono : TextFontRole.Primary;
                c.DrawText(body, card.Inflate(-10f, -8f), _palette.TextPrimary, 11.5f, role, TextWeight.Regular, centerV: false, ellipsis: false);
            }
        }
        else if (row.Snippet is { } snip)
        {
            c.DrawText(snip.Title, new RectF(x, y, cw, 20f), _palette.TextPrimary, 13.5f, TextFontRole.Display, TextWeight.SemiBold);
            y += 22f;
            c.DrawText($"Keyword: {snip.Keyword}", new RectF(x, y, cw, 16f), _palette.Accent, 11f, TextFontRole.Mono);
            y += 24f;
            string expanded = _snippets.ExpandTokens(snip.Content);
            var card = new RectF(x, y, cw, box.Bottom - y - 14f);
            c.FillRoundedRect(card, 8f, _palette.SubtleControlFill);
            c.DrawText(expanded, card.Inflate(-10f, -8f), _palette.TextPrimary, 11.5f, TextFontRole.Primary, TextWeight.Regular, centerV: false, ellipsis: false);
        }
    }

    private void SyncHitNodes()
    {
        _host.HitTree.RemoveByPrefix(HitPrefix);
        if (!_isOpen) return;

        _host.HitTree.Add(new HitNode("clip.panel", ComposeLayers.Overlay, new RectF(_x, _y, PanelWidth, PanelHeight), CornerRadius: 8f, AllowWheel: true, AcceptsFocus: true));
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
        if (id == "clip.pause")
        {
            _clipboard.IsPaused = !_clipboard.IsPaused;
            _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE77F", _clipboard.IsPaused ? "Clipboard paused" : "Clipboard active", DurationMs: 1000));
            Repaint();
            return true;
        }
        if (id == "clip.clear")
        {
            _clipboard.ClearUnpinned();
            RebuildList();
            return true;
        }
        if (id == "clip.paste")
        {
            PasteSelected(plainText: false);
            return true;
        }
        if (id.StartsWith("clip.tab.", StringComparison.Ordinal) &&
            Enum.TryParse<FilterTab>(id.AsSpan("clip.tab.".Length), out var tab))
        {
            _activeTab = tab;
            _selectedIndex = 0;
            _scrollRow = 0;
            RebuildList();
            return true;
        }
        if (id.StartsWith("clip.row.", StringComparison.Ordinal) &&
            int.TryParse(id.AsSpan("clip.row.".Length), out int idx) &&
            idx >= 0 && idx < _rows.Count)
        {
            if (idx == _selectedIndex || e.IsDoubleClick)
            {
                _selectedIndex = idx;
                PasteSelected(plainText: false);
            }
            else
            {
                _selectedIndex = idx;
                EnsureSelectedPreviewImageLoaded();
                Repaint();
            }
            return true;
        }

        return true;
    }

    public bool HandleWheel(WheelEvent e)
    {
        if (!_isOpen || _rows.Count == 0) return false;
        MoveSelection(e.Delta < 0 ? +1 : -1);
        return true;
    }

    public bool HandleKeyDown(KeyInputEvent e)
    {
        if (!_isOpen) return false;

        if (e.VirtualKey == 0x1B) // Esc
        {
            Close();
            return true;
        }
        if (e.VirtualKey == 0x26) // Up
        {
            MoveSelection(-1);
            return true;
        }
        if (e.VirtualKey == 0x28) // Down
        {
            MoveSelection(+1);
            return true;
        }
        if (e.VirtualKey == 0x0D) // Enter
        {
            PasteSelected(plainText: e.Shift);
            return true;
        }
        if (e.VirtualKey == 0x09) // Tab cycles filter tabs
        {
            int next = ((int)_activeTab + (e.Shift ? 4 : 1)) % 5;
            _activeTab = (FilterTab)next;
            _selectedIndex = 0;
            _scrollRow = 0;
            RebuildList();
            return true;
        }
        if (e.Ctrl && e.VirtualKey == 'P' && _selectedIndex < _rows.Count && _rows[_selectedIndex].Entry is { } pe)
        {
            _clipboard.TogglePin(pe.Id);
            RebuildList();
            return true;
        }
        if (e.VirtualKey == 0x2E && (string.IsNullOrEmpty(_searchInput.Text) || e.Shift) &&
            _selectedIndex < _rows.Count && _rows[_selectedIndex].Entry is { } de)
        {
            _clipboard.DeleteEntry(de.Id);
            RebuildList();
            return true;
        }

        if (_searchInput.HandleKeyDown(e))
        {
            Repaint();
            return true;
        }
        return true;
    }

    public bool HandleChar(char ch)
    {
        if (!_isOpen) return false;
        if (_searchInput.HandleChar(ch))
        {
            Repaint();
            return true;
        }
        return false;
    }

    private void MoveSelection(int delta)
    {
        if (_rows.Count == 0) return;
        _selectedIndex = (_selectedIndex + delta + _rows.Count) % _rows.Count;
        EnsureSelectionVisible();
        EnsureSelectedPreviewImageLoaded();
        Repaint();
    }

    private static string FormatRelTime(DateTimeOffset utc)
    {
        var diff = DateTimeOffset.UtcNow - utc;
        if (diff.TotalSeconds < 60) return "just now";
        if (diff.TotalMinutes < 60) return $"{(int)diff.TotalMinutes}m ago";
        if (diff.TotalHours < 24) return $"{(int)diff.TotalHours}h ago";
        return utc.ToLocalTime().ToString("MMM d");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _searchInput.TextChanged -= OnSearchTextChanged;
        _clipboard.HistoryChanged -= OnHistoryChanged;
        Close();
        _surface.Dispose();
        _glass.Dispose();
    }
}
