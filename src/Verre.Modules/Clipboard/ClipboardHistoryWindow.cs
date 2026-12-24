using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Verre.Core.Config;
using Verre.Core.Contracts;
using Verre.Core.Physics;
using Verre.Core.Spotlight;
using Verre.DesignSystem.Controls;
using Verre.DesignSystem.Motion;

namespace Verre.Modules.Clipboard;

/// <summary>
/// Pre-warmed Tahoe Liquid Rim Clipboard History &amp; Quick Snippets manager (Alt+V).
/// Supports text, code, URLs, file drops, and PNG images with fuzzy search, pinning,
/// privacy pause toggle, and instant Ctrl+V paste-back into the active window.
/// </summary>
public sealed class ClipboardHistoryWindow : AcrylicGlassWindow, IDisposable
{
    private const double PopupWidth = 760;
    private const double PopupHeight = 468;

    private enum FilterTab { All, Text, Images, Pinned, Snippets }

    private readonly IClipboardHistoryService _clipboard;
    private readonly ISnippetStore _snippets;
    private readonly ISettingsStore _settingsStore;
    private readonly IOsdBus _osd;

    private readonly SpringHost _springHost = new();
    private readonly DampedSpring _openSpring = new(0, SpringConfig.SpotlightOpen);

    private readonly TextBox _searchBox;
    private readonly TextBlock _placeholder;
    private readonly StackPanel _tabsPanel;
    private readonly Button _pauseBtn;
    private readonly StackPanel _listPanel;
    private readonly ScrollViewer _listScroller;
    private readonly StackPanel _previewPanel;
    private readonly TextBlock _footerInfo;

    private FilterTab _activeTab = FilterTab.All;
    private List<DisplayRow> _rows = new();
    private int _selectedIndex;
    private bool _isOpen;
    private bool _prewarmed;

    public ClipboardHistoryWindow(
        IClipboardHistoryService clipboard,
        ISnippetStore snippets,
        ISettingsStore settingsStore,
        IOsdBus osd)
    {
        _clipboard = clipboard;
        _snippets = snippets;
        _settingsStore = settingsStore;
        _osd = osd;

        DarkAcrylicAlpha = 222;
        LightAcrylicAlpha = 236;
        GlassCornerRadius = new CornerRadius(8);
        Width = PopupWidth;
        Height = PopupHeight;
        Opacity = 0;

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(48) }); // search bar
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(36) }); // filter pills
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1) });  // divider
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // split pane
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1) });  // footer divider
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(32) }); // footer

        // 1. Search header
        var searchRow = new Grid { Margin = new Thickness(14, 0, 12, 0) };
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var clipGlyph = new TextBlock { Text = "\uE77F", FontSize = 15, VerticalAlignment = VerticalAlignment.Center };
        clipGlyph.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcons");
        clipGlyph.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");

        var inputHost = new Grid { VerticalAlignment = VerticalAlignment.Center };
        _placeholder = new TextBlock
        {
            Text = "Search clipboard history & snippets…",
            FontSize = 14.5,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Opacity = 0.6
        };
        _placeholder.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
        _placeholder.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        _searchBox = new TextBox
        {
            FontSize = 15,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        _searchBox.SetResourceReference(TextBox.FontFamilyProperty, "FontDisplay");
        _searchBox.SetResourceReference(TextBox.ForegroundProperty, "TextPrimaryBrush");
        _searchBox.SetResourceReference(TextBox.CaretBrushProperty, "AccentBrush");
        _searchBox.TextChanged += (_, _) =>
        {
            _placeholder.Visibility = string.IsNullOrEmpty(_searchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
            RebuildList();
        };

        inputHost.Children.Add(_placeholder);
        inputHost.Children.Add(_searchBox);
        Grid.SetColumn(inputHost, 1);

        var headerActions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _pauseBtn = MakeMiniIconButton("\uE769", "Pause / Resume Clipboard Capture", TogglePause);
        var clearBtn = MakeMiniIconButton("\uE74D", "Clear Unpinned History", () =>
        {
            _clipboard.ClearUnpinned();
            RebuildList();
        });
        headerActions.Children.Add(_pauseBtn);
        headerActions.Children.Add(clearBtn);
        Grid.SetColumn(headerActions, 2);

        searchRow.Children.Add(clipGlyph);
        searchRow.Children.Add(inputHost);
        searchRow.Children.Add(headerActions);
        root.Children.Add(searchRow);

        // 2. Filter Tabs
        _tabsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 12, 4)
        };
        Grid.SetRow(_tabsPanel, 1);
        root.Children.Add(_tabsPanel);

        // 3. Top Divider
        var topDiv = new Border { Height = 1, Margin = new Thickness(10, 0, 10, 0) };
        topDiv.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
        Grid.SetRow(topDiv, 2);
        root.Children.Add(topDiv);

        // 4. Split Pane (Left list + Right Preview)
        var split = new Grid();
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(332) });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _listPanel = new StackPanel { Margin = new Thickness(8, 6, 8, 6) };
        _listScroller = new ScrollViewer { Content = _listPanel };
        _listScroller.SetResourceReference(FrameworkElement.StyleProperty, "LiquidThinScrollViewer");
        split.Children.Add(_listScroller);

        var vDiv = new Border { Width = 1, Margin = new Thickness(0, 8, 0, 8) };
        vDiv.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
        Grid.SetColumn(vDiv, 1);
        split.Children.Add(vDiv);

        _previewPanel = new StackPanel { Margin = new Thickness(14, 12, 14, 12) };
        var previewScroller = new ScrollViewer { Content = _previewPanel };
        previewScroller.SetResourceReference(FrameworkElement.StyleProperty, "LiquidThinScrollViewer");
        Grid.SetColumn(previewScroller, 2);
        split.Children.Add(previewScroller);

        Grid.SetRow(split, 3);
        root.Children.Add(split);

        // 5. Footer
        var footDiv = new Border { Height = 1, Margin = new Thickness(10, 0, 10, 0) };
        footDiv.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
        Grid.SetRow(footDiv, 4);
        root.Children.Add(footDiv);

        var footerGrid = new Grid { Margin = new Thickness(14, 0, 14, 0) };
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _footerInfo = new TextBlock { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        _footerInfo.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        var hints = VerreUiChrome.MakeKeycapLegend(
            ("↵", "Paste"),
            ("⇧↵", "Plain"),
            ("Ctrl+P", "Pin"),
            ("Del", "Remove"),
            ("Esc", "Close"));
        Grid.SetColumn(hints, 1);

        footerGrid.Children.Add(_footerInfo);
        footerGrid.Children.Add(hints);
        Grid.SetRow(footerGrid, 5);
        root.Children.Add(footerGrid);

        SetGlassContent(root, new Thickness(0));

        PreviewKeyDown += OnPopupKeyDown;
        Deactivated += (_, _) => { if (_isOpen) HideSmoothly(); };
        _clipboard.HistoryChanged += (_, _) =>
        {
            if (_isOpen) Dispatcher.BeginInvoke(RebuildList);
        };
        _settingsStore.SettingsChanged += (_, s) =>
            Dispatcher.BeginInvoke(() => _springHost.RespectReduceMotion = s.Theme.RespectReduceMotion);
    }

    public void Prewarm()
    {
        if (_prewarmed) return;
        _prewarmed = true;
        _springHost.RespectReduceMotion = _settingsStore.Current.Theme.RespectReduceMotion;

        Left = -10000;
        Top = -10000;
        Opacity = 0;
        Show();
        Hide();
    }

    public void Toggle()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_isOpen) HideSmoothly();
            else OpenPopup();
        });
    }

    public void HideIfOpen()
    {
        Dispatcher.BeginInvoke(() => { if (_isOpen) HideSmoothly(); });
    }

    private void OpenPopup()
    {
        _isOpen = true;
        RefreshAcrylicBackdrop();
        _searchBox.Text = string.Empty;
        _placeholder.Visibility = Visibility.Visible;

        RenderTabs();
        RebuildList();

        Width = PopupWidth;
        Height = PopupHeight;
        PositionOnCursorMonitor(PopupWidth, PopupHeight, verticalBias: 0.34);

        Opacity = 0;
        Show();
        ForceForegroundActivate();
        _searchBox.Focus();
        Keyboard.Focus(_searchBox);

        _openSpring.SnapTo(0);
        ApplySpringPresence(0, slideDistanceDip: -10, minScale: 0.968);
        _springHost.Animate(_openSpring, 1.0, p => ApplySpringPresence(p, slideDistanceDip: -10, minScale: 0.968), SpringConfig.SpotlightOpen);
    }

    private void HideSmoothly()
    {
        if (!_isOpen) return;
        _isOpen = false;
        _springHost.Animate(_openSpring, 0.0, p => ApplySpringPresence(p, slideDistanceDip: -6, minScale: 0.975), SpringConfig.SpotlightClose, onCompleted: () =>
        {
            if (!_isOpen) Hide();
        });
    }

    private void TogglePause()
    {
        _clipboard.IsPaused = !_clipboard.IsPaused;
        if (_pauseBtn.Content is TextBlock tb)
        {
            tb.Text = _clipboard.IsPaused ? "\uE768" : "\uE769";
            tb.SetResourceReference(TextBlock.ForegroundProperty, _clipboard.IsPaused ? "StateDangerBrush" : "TextSecondaryBrush");
        }
        _osd.Publish(new OsdNotification(
            OsdKind.Toast,
            _clipboard.IsPaused ? "\uE769" : "\uE77F",
            _clipboard.IsPaused ? "Clipboard monitoring paused" : "Clipboard monitoring resumed",
            DurationMs: 1100));
        UpdateFooter();
    }

    private void RenderTabs()
    {
        _tabsPanel.Children.Clear();
        foreach (FilterTab tab in Enum.GetValues<FilterTab>())
        {
            var captured = tab;
            bool active = tab == _activeTab;
            var lbl = new TextBlock
            {
                Text = tab.ToString(),
                FontSize = 11.5,
                FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal
            };
            lbl.SetResourceReference(TextBlock.ForegroundProperty, active ? "TextPrimaryBrush" : "TextSecondaryBrush");

            var pill = new Border
            {
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 6, 0),
                CornerRadius = new CornerRadius(8),
                Cursor = Cursors.Hand,
                Child = lbl
            };
            pill.SetResourceReference(Border.BackgroundProperty, active ? "AccentSoftFill" : "SubtleControlFill");
            pill.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                _activeTab = captured;
                RenderTabs();
                RebuildList();
            };
            _tabsPanel.Children.Add(pill);
        }
    }

    private void RebuildList()
    {
        string q = (_searchBox.Text ?? string.Empty).Trim();
        _rows.Clear();
        _listPanel.Children.Clear();

        if (_activeTab == FilterTab.Snippets)
        {
            foreach (var snip in _snippets.GetAll())
            {
                if (!string.IsNullOrEmpty(q) &&
                    !FuzzyMatcher.Match(q, snip.Title).IsMatch &&
                    !FuzzyMatcher.Match(q, snip.Keyword).IsMatch &&
                    !FuzzyMatcher.Match(q, snip.Content).IsMatch)
                    continue;
                _rows.Add(new DisplayRow(null, snip));
            }
        }
        else
        {
            foreach (var entry in _clipboard.GetEntries())
            {
                if (_activeTab == FilterTab.Text && entry.Kind is not (ClipboardContentKind.Text or ClipboardContentKind.Code or ClipboardContentKind.Url))
                    continue;
                if (_activeTab == FilterTab.Images && entry.Kind != ClipboardContentKind.Image)
                    continue;
                if (_activeTab == FilterTab.Pinned && !entry.IsPinned)
                    continue;

                if (!string.IsNullOrEmpty(q))
                {
                    string hay = entry.FullText ?? entry.PreviewText;
                    if (!FuzzyMatcher.Match(q, hay).IsMatch) continue;
                }

                _rows.Add(new DisplayRow(entry, null));
            }
        }

        _selectedIndex = Math.Clamp(_selectedIndex, 0, Math.Max(0, _rows.Count - 1));

        for (int i = 0; i < _rows.Count; i++)
        {
            int idx = i;
            _listPanel.Children.Add(BuildListCard(_rows[i], idx));
        }

        if (_rows.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = _activeTab == FilterTab.Snippets
                    ? "No snippets found"
                    : "No matching clipboard entries yet · Copy text or images anywhere",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(12, 24, 12, 12)
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            _listPanel.Children.Add(empty);
        }

        HighlightSelectedAndPreview();
        UpdateFooter();
    }

    private Border BuildListCard(DisplayRow row, int index)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        string glyph = row.Snippet is not null ? "\uE943"
            : row.Entry!.Kind switch
            {
                ClipboardContentKind.Image => "\uEB9F",
                ClipboardContentKind.Url => "\uE774",
                ClipboardContentKind.Code => "\uE943",
                ClipboardContentKind.Files => "\uE8B7",
                _ => "\uE8C8"
            };

        var ico = new TextBlock { Text = glyph, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) };
        ico.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcons");
        ico.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

        var textStack = new StackPanel { Margin = new Thickness(4, 0, 6, 0) };
        var title = new TextBlock
        {
            Text = row.Snippet is not null ? row.Snippet.Title : row.Entry!.PreviewText,
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxHeight = 34,
            TextWrapping = TextWrapping.Wrap
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        string subStr = row.Snippet is not null
            ? row.Snippet.Keyword
            : $"{row.Entry!.SourceApp ?? row.Entry.Kind.ToString()} · {FormatAgo(row.Entry.CapturedAtUtc)}";

        var sub = new TextBlock { Text = subStr, FontSize = 10, Margin = new Thickness(0, 2, 0, 0) };
        sub.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        textStack.Children.Add(title);
        textStack.Children.Add(sub);
        Grid.SetColumn(textStack, 1);

        g.Children.Add(ico);
        g.Children.Add(textStack);

        if (row.Entry?.IsPinned == true)
        {
            var pin = new TextBlock { Text = "\uE718", FontSize = 10.5, VerticalAlignment = VerticalAlignment.Center };
            pin.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcons");
            pin.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
            Grid.SetColumn(pin, 2);
            g.Children.Add(pin);
        }

        var border = new Border
        {
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(8, 7, 8, 7),
            Margin = new Thickness(0, 1.5, 0, 1.5),
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent,
            Child = g
        };

        border.MouseEnter += (_, _) =>
        {
            if (_selectedIndex != index)
            {
                _selectedIndex = index;
                HighlightSelectedAndPreview();
            }
        };

        border.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            _selectedIndex = index;
            PasteSelected(plainText: (Keyboard.Modifiers & ModifierKeys.Shift) != 0);
        };

        return border;
    }

    private void HighlightSelectedAndPreview()
    {
        for (int i = 0; i < _listPanel.Children.Count; i++)
        {
            if (_listPanel.Children[i] is Border card)
            {
                if (i == _selectedIndex) card.SetResourceReference(Border.BackgroundProperty, "AccentSoftFill");
                else card.Background = Brushes.Transparent;
            }
        }

        _previewPanel.Children.Clear();
        if (_selectedIndex < 0 || _selectedIndex >= _rows.Count)
            return;

        var row = _rows[_selectedIndex];
        if (row.Snippet is { } snip)
        {
            string expanded = _snippets.ExpandTokens(snip.Content);
            AddPreviewHeader(snip.Title, $"Keyword: {snip.Keyword} · Tokens auto-expand on paste");
            AddPreviewText(expanded, monospace: true);
            return;
        }

        var entry = row.Entry!;
        AddPreviewHeader(
            entry.SourceApp ?? entry.Kind.ToString(),
            $"{entry.Kind} · {entry.CapturedAtUtc.ToLocalTime():ddd, MMM d · HH:mm:ss}" + (entry.IsPinned ? " · Pinned" : ""));

        if (entry.Kind == ClipboardContentKind.Image && !string.IsNullOrEmpty(entry.ImagePath) && File.Exists(entry.ImagePath))
        {
            try
            {
                var bmp = BitmapHelper.FromBytes(File.ReadAllBytes(entry.ImagePath), decodePixelWidth: 520);
                if (bmp is not null)
                {
                    var img = new Image { Source = bmp, MaxHeight = 250, Stretch = Stretch.Uniform };
                    RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                    var frame = new Border { CornerRadius = new CornerRadius(10), ClipToBounds = true, Child = img };
                    _previewPanel.Children.Add(frame);
                }
            }
            catch { }
        }
        else if (!string.IsNullOrEmpty(entry.FullText))
        {
            AddPreviewText(entry.FullText, monospace: entry.Kind == ClipboardContentKind.Code);
            var stats = new TextBlock
            {
                Text = $"{entry.FullText.Length} chars · {entry.FullText.Split('\n').Length} line(s)",
                FontSize = 10.5,
                Margin = new Thickness(0, 10, 0, 0)
            };
            stats.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            Typography.SetNumeralAlignment(stats, FontNumeralAlignment.Tabular);
            _previewPanel.Children.Add(stats);
        }
    }

    private void AddPreviewHeader(string title, string subtitle)
    {
        var t = new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeights.SemiBold };
        t.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        var s = new TextBlock { Text = subtitle, FontSize = 11, Margin = new Thickness(0, 2, 0, 10) };
        s.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        var div = new Border { Height = 1, Margin = new Thickness(0, 0, 0, 10) };
        div.SetResourceReference(Border.BackgroundProperty, "DividerBrush");

        _previewPanel.Children.Add(t);
        _previewPanel.Children.Add(s);
        _previewPanel.Children.Add(div);
    }

    private void AddPreviewText(string text, bool monospace)
    {
        var tb = new TextBlock
        {
            Text = text.Length > 4000 ? text[..4000] + "\n…" : text,
            FontSize = monospace ? 11.5 : 12.5,
            TextWrapping = TextWrapping.Wrap
        };
        if (monospace)
            tb.FontFamily = new FontFamily("Cascadia Code, Consolas, Segoe UI");
        else
            tb.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");

        tb.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        _previewPanel.Children.Add(tb);
    }

    private void OnPopupKeyDown(object sender, KeyEventArgs e)
    {
        Key key = e.Key == Key.System
            ? e.SystemKey
            : e.Key == Key.ImeProcessed
                ? e.ImeProcessedKey
                : e.Key;

        if (key == Key.Escape)
        {
            e.Handled = true;
            if (!string.IsNullOrEmpty(_searchBox.Text)) _searchBox.Text = string.Empty;
            else HideSmoothly();
            return;
        }

        if (e.Key == Key.Down && _rows.Count > 0)
        {
            e.Handled = true;
            _selectedIndex = (_selectedIndex + 1) % _rows.Count;
            HighlightSelectedAndPreview();
        }
        else if (e.Key == Key.Up && _rows.Count > 0)
        {
            e.Handled = true;
            _selectedIndex = (_selectedIndex - 1 + _rows.Count) % _rows.Count;
            HighlightSelectedAndPreview();
        }
        else if (e.Key == Key.Enter && _rows.Count > 0)
        {
            e.Handled = true;
            PasteSelected(plainText: (Keyboard.Modifiers & ModifierKeys.Shift) != 0);
        }
        else if (e.Key == Key.P && (Keyboard.Modifiers & ModifierKeys.Control) != 0 &&
                 _selectedIndex >= 0 && _selectedIndex < _rows.Count && _rows[_selectedIndex].Entry is { } toPin)
        {
            e.Handled = true;
            _clipboard.TogglePin(toPin.Id);
            RebuildList();
        }
        else if (e.Key == Key.Delete &&
                 _selectedIndex >= 0 && _selectedIndex < _rows.Count && _rows[_selectedIndex].Entry is { } toDel)
        {
            e.Handled = true;
            _clipboard.DeleteEntry(toDel.Id);
            RebuildList();
        }
    }

    private void PasteSelected(bool plainText)
    {
        if (_selectedIndex < 0 || _selectedIndex >= _rows.Count) return;
        var row = _rows[_selectedIndex];
        HideSmoothly();

        if (row.Snippet is { } snip)
        {
            string expanded = _snippets.ExpandTokens(snip.Content);
            _clipboard.PasteTextDirectly(expanded);
        }
        else if (row.Entry is { } entry)
        {
            _clipboard.PasteEntry(entry, plainText);
        }
    }

    private void UpdateFooter()
    {
        string status = _clipboard.IsPaused ? "Paused · " : string.Empty;
        _footerInfo.Text = $"{status}{_rows.Count} item{(_rows.Count == 1 ? "" : "s")}";
    }

    private static Button MakeMiniIconButton(string glyph, string tooltip, Action click)
    {
        var tb = new TextBlock { Text = glyph, FontSize = 12.5 };
        tb.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcons");
        tb.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

        var btn = new Button
        {
            Content = tb,
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            Margin = new Thickness(4, 0, 0, 0),
            ToolTip = tooltip
        };
        btn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
        btn.Click += (_, _) => click();
        return btn;
    }

    private static string FormatAgo(DateTimeOffset utc)
    {
        var diff = DateTimeOffset.UtcNow - utc;
        if (diff.TotalSeconds < 60) return "just now";
        if (diff.TotalMinutes < 60) return $"{(int)diff.TotalMinutes}m ago";
        if (diff.TotalHours < 24) return $"{(int)diff.TotalHours}h ago";
        return $"{(int)diff.TotalDays}d ago";
    }

    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _springHost.Dispose();
        if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
        {
            try
            {
                Dispatcher.Invoke(() =>
                {
                    if (IsLoaded) Close();
                });
            }
            catch { }
        }
    }

    private sealed record DisplayRow(ClipboardEntry? Entry, SnippetItem? Snippet);
}
