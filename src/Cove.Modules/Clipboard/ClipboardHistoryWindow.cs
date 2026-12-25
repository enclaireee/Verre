using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.Core.Physics;
using Cove.Core.Spotlight;
using Cove.DesignSystem.Controls;
using Cove.DesignSystem.Motion;

namespace Cove.Modules.Clipboard;

/// <summary>
/// Pre-warmed Cove Indirect Glass Clipboard History &amp; Quick Snippets manager (Alt+V).
/// Features 120Hz gliding selection pill, intentional hover tracking, auto-scrolling keyboard nav,
/// unified segmented filter bar, async LRU image preview cache, debounced search, and hide-time memory cleanup.
/// </summary>
public sealed class ClipboardHistoryWindow : AcrylicGlassWindow, IDisposable
{
    private const double PopupWidth = 768;
    private const double PopupHeight = 472;
    private const double RowHeight = 52;
    private const int MaxRenderedRows = 120;
    private const int MaxCachedPreviews = 12;

    private enum FilterTab { All, Text, Images, Pinned, Snippets }

    private readonly IClipboardHistoryService _clipboard;
    private readonly ISnippetStore _snippets;
    private readonly ISettingsStore _settingsStore;
    private readonly IOsdBus _osd;

    private readonly SpringHost _springHost = new();
    private readonly DampedSpring _openSpring = new(0, SpringConfig.SpotlightOpen);
    private readonly DampedSpring _selectionYSpring = new(0, SpringConfig.SelectionGlide);
    private readonly TranslateTransform _selectionPillTransform = new(0, 0);

    private readonly TextBox _searchBox;
    private readonly TextBlock _placeholder;
    private readonly StackPanel _tabsPanel;
    private readonly Dictionary<FilterTab, (Border Pill, TextBlock Label)> _tabVisuals = new();
    private readonly Button _pauseBtn;
    private readonly Border _pauseIconHost;
    private readonly Border _selectionPill;
    private readonly StackPanel _listPanel;
    private readonly ScrollViewer _listScroller;
    private readonly StackPanel _previewPanel;
    private readonly TextBlock _footerInfo;
    private readonly DispatcherTimer _searchDebounceTimer;

    // Bounded LRU cache for decoded preview bitmaps (cleared on hide so closed popup retains 0 MB)
    private readonly Dictionary<string, LinkedListNode<(string Key, BitmapSource Bitmap)>> _previewCacheMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<(string Key, BitmapSource Bitmap)> _previewCacheLru = new();

    private const long DeactivateGraceMs = 180;
    private readonly DispatcherTimer _hideFailsafeTimer = new() { Interval = TimeSpan.FromMilliseconds(260) };
    private FilterTab _activeTab = FilterTab.All;
    private readonly List<DisplayRow> _rows = new();
    private int _totalMatchCount;
    private int _selectedIndex;
    private volatile bool _isOpen;
    private volatile bool _isShown;
    private bool _isOpening;
    private long _openedAtTickMs;
    private bool _prewarmed;
    private HwndSource? _hwndSource;
    private bool _isResettingSearch;
    private int _rebuildScheduled;
    private long _previewGeneration;
    private CancellationTokenSource? _previewCts;
    private Point _lastMousePos = new(-1, -1);
    private bool _mouseMovedSinceRender;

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

        DarkAcrylicAlpha = 224;
        LightAcrylicAlpha = 236;
        GlassCornerRadius = new CornerRadius(8);
        Width = PopupWidth;
        Height = PopupHeight;
        Opacity = 0;

        _searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        _searchDebounceTimer.Tick += (_, _) =>
        {
            _searchDebounceTimer.Stop();
            if (_isOpen && !_disposed)
                RebuildList();
        };

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(48) }); // search bar
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(36) }); // segmented filter bar
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1) });  // divider
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // split pane
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1) });  // footer divider
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(32) }); // footer

        // 1. Search header
        var searchRow = new Grid { Margin = new Thickness(16, 0, 12, 0) };
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var clipIcon = new Border
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = CoveIcons.Create(CoveIcons.Clipboard, 15.5, "AccentBrush")
        };

        var inputHost = new Grid { VerticalAlignment = VerticalAlignment.Center };
        _placeholder = new TextBlock
        {
            Text = "Search clipboard history & snippets…",
            FontSize = 15,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Opacity = 0.56
        };
        _placeholder.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
        _placeholder.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        _searchBox = new TextBox
        {
            FontSize = 15,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(0)
        };
        _searchBox.SetResourceReference(TextBox.FontFamilyProperty, "FontDisplay");
        _searchBox.SetResourceReference(TextBox.ForegroundProperty, "TextPrimaryBrush");
        _searchBox.SetResourceReference(TextBox.CaretBrushProperty, "AccentBrush");
        _searchBox.TextChanged += (_, _) =>
        {
            _placeholder.Visibility = string.IsNullOrEmpty(_searchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
            if (_isResettingSearch || !_isOpen) return;
            _searchDebounceTimer.Stop();
            _searchDebounceTimer.Start();
        };

        inputHost.Children.Add(_placeholder);
        inputHost.Children.Add(_searchBox);
        Grid.SetColumn(inputHost, 1);

        var headerActions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _pauseIconHost = new Border { Child = CoveIcons.Create(CoveIcons.PauseOutline, 13, "TextSecondaryBrush") };
        _pauseBtn = new Button
        {
            Content = _pauseIconHost,
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            Margin = new Thickness(4, 0, 0, 0),
            ToolTip = "Pause / Resume Clipboard Capture"
        };
        _pauseBtn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
        _pauseBtn.Click += (_, _) => TogglePause();

        var clearBtn = MakeMiniIconButton(CoveIcons.Trash, "Clear Unpinned History", () => _clipboard.ClearUnpinned());
        headerActions.Children.Add(_pauseBtn);
        headerActions.Children.Add(clearBtn);
        Grid.SetColumn(headerActions, 2);

        searchRow.Children.Add(clipIcon);
        searchRow.Children.Add(inputHost);
        searchRow.Children.Add(headerActions);
        root.Children.Add(searchRow);

        // 2. Unified Segmented Filter Track (built once, updated in-place!)
        _tabsPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        BuildTabsOnce();
        var tabsTrack = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(2),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 12, 6),
            Child = _tabsPanel
        };
        tabsTrack.SetResourceReference(Border.BackgroundProperty, "GlassCardFill");
        tabsTrack.SetResourceReference(Border.BorderBrushProperty, "DividerBrush");
        Grid.SetRow(tabsTrack, 1);
        root.Children.Add(tabsTrack);

        // 3. Top Divider
        var topDiv = CoveUiChrome.MakeHairlineDivider(verticalMargin: 0, horizontalMargin: 12);
        Grid.SetRow(topDiv, 2);
        root.Children.Add(topDiv);

        // 4. Split Pane (Left list with 120Hz gliding pill + Right Preview)
        var split = new Grid();
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(336) });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _selectionPill = new Border
        {
            Height = RowHeight - 4,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(8, 8, 8, 0),
            IsHitTestVisible = false,
            SnapsToDevicePixels = true,
            RenderTransform = _selectionPillTransform,
            Visibility = Visibility.Collapsed
        };
        _selectionPill.SetResourceReference(Border.BackgroundProperty, "AccentSoftFill");
        _selectionPill.SetResourceReference(Border.BorderBrushProperty, "AccentBorderBrush");

        _listPanel = new StackPanel { Margin = new Thickness(8, 6, 8, 6) };

        var listLayer = new Grid();
        listLayer.Children.Add(_selectionPill);
        listLayer.Children.Add(_listPanel);

        _listScroller = new ScrollViewer { Content = listLayer, CanContentScroll = false };
        _listScroller.SetResourceReference(FrameworkElement.StyleProperty, "LiquidThinScrollViewer");
        split.Children.Add(_listScroller);

        var vDiv = new Border { Width = 1, Margin = new Thickness(0, 8, 0, 8) };
        vDiv.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
        Grid.SetColumn(vDiv, 1);
        split.Children.Add(vDiv);

        _previewPanel = new StackPanel { Margin = new Thickness(16, 12, 16, 12) };
        var previewScroller = new ScrollViewer { Content = _previewPanel };
        previewScroller.SetResourceReference(FrameworkElement.StyleProperty, "LiquidThinScrollViewer");
        Grid.SetColumn(previewScroller, 2);
        split.Children.Add(previewScroller);

        Grid.SetRow(split, 3);
        root.Children.Add(split);

        // 5. Footer
        var footDiv = CoveUiChrome.MakeHairlineDivider(verticalMargin: 0, horizontalMargin: 12);
        Grid.SetRow(footDiv, 4);
        root.Children.Add(footDiv);

        var footerGrid = new Grid { Margin = new Thickness(16, 0, 16, 0) };
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _footerInfo = new TextBlock { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        _footerInfo.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        var hints = CoveUiChrome.MakeKeycapLegend(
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

        SourceInitialized += (_, _) =>
        {
            nint hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != 0)
            {
                _hwndSource = HwndSource.FromHwnd(hwnd);
                _hwndSource?.AddHook(WndProc);
            }
        };

        PreviewKeyDown += OnPopupKeyDown;
        PreviewMouseMove += (_, e) =>
        {
            Point pos = e.GetPosition(this);
            if (_lastMousePos.X >= 0 &&
                (Math.Abs(pos.X - _lastMousePos.X) > 2 || Math.Abs(pos.Y - _lastMousePos.Y) > 2))
            {
                _mouseMovedSinceRender = true;
            }
            _lastMousePos = pos;
        };
        _hideFailsafeTimer.Tick += (_, _) =>
        {
            _hideFailsafeTimer.Stop();
            if (!_isOpen && (IsVisible || _isShown))
                FinishHide();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
                _isShown = false;
        };
        Deactivated += (_, _) =>
        {
            if (_isOpening || (Environment.TickCount64 - _openedAtTickMs) < DeactivateGraceMs)
                return;
            if (_isOpen || IsVisible)
                HideSmoothly();
        };
        _historyChangedHandler = (_, _) =>
        {
            if (_isOpen && !_disposed)
                ScheduleRebuild();
        };
        _settingsChangedHandler = (_, s) =>
        {
            if (!_disposed) Dispatcher.BeginInvoke(() => _springHost.RespectReduceMotion = s.Theme.RespectReduceMotion);
        };
        _clipboard.HistoryChanged += _historyChangedHandler;
        _settingsStore.SettingsChanged += _settingsChangedHandler;
    }

    private void ScheduleRebuild()
    {
        if (Interlocked.Exchange(ref _rebuildScheduled, 1) != 0)
            return;
        Dispatcher.BeginInvoke(() =>
        {
            Interlocked.Exchange(ref _rebuildScheduled, 0);
            if (_isOpen && !_disposed)
                RebuildList();
        });
    }

    public void Prewarm()
    {
        if (_prewarmed || _isOpen || IsVisible || IsLoaded)
        {
            _prewarmed = true;
            return;
        }
        _prewarmed = true;
        _springHost.RespectReduceMotion = _settingsStore.Current.Theme.RespectReduceMotion;

        Left = -10000;
        Top = -10000;
        Opacity = 0;
        Show();
        Hide();
        _isShown = false;
    }

    public void Toggle()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_isOpen) HideSmoothly();
            else OpenPopup();
        });
    }

    public bool IsPopupOpen => _isOpen || _isShown;

    public void HandleEscapeAsync()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Send, HandleEscape);
    }

    public void HandleEscape()
    {
        if (!_isOpen && !IsVisible && !_isShown)
            return;

        if (_isOpen && !string.IsNullOrEmpty(_searchBox.Text))
        {
            _searchDebounceTimer.Stop();
            _isResettingSearch = true;
            _searchBox.Text = string.Empty;
            _isResettingSearch = false;
            _placeholder.Visibility = Visibility.Visible;
            RebuildList();
        }
        else
        {
            HideSmoothly();
        }
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        const int WM_KEYDOWN = 0x0100;
        const int WM_SYSKEYDOWN = 0x0104;
        const int VK_ESCAPE = 0x1B;

        if ((msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN) && wParam.ToInt32() == VK_ESCAPE && (_isOpen || IsVisible || _isShown))
        {
            handled = true;
            HandleEscape();
        }

        return 0;
    }

    public void HideIfOpen()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Send, () => { if (_isOpen || IsVisible || _isShown) HideSmoothly(); });
    }

    private void OpenPopup()
    {
        _hideFailsafeTimer.Stop();
        _isOpening = true;
        _openedAtTickMs = Environment.TickCount64;
        _isOpen = true;
        _searchDebounceTimer.Stop();
        _mouseMovedSinceRender = false;
        _lastMousePos = new Point(-1, -1);
        RefreshAcrylicBackdrop();

        _isResettingSearch = true;
        _searchBox.Text = string.Empty;
        _isResettingSearch = false;
        _placeholder.Visibility = Visibility.Visible;

        UpdateTabStyles();
        RebuildList();

        Width = PopupWidth;
        Height = PopupHeight;
        PositionOnCursorMonitor(PopupWidth, PopupHeight, verticalBias: 0.34);

        try
        {
            Opacity = 0;
            _isShown = true;
            Show();
            ForceForegroundActivate();
            _searchBox.Focus();
            Keyboard.Focus(_searchBox);
        }
        finally
        {
            _isOpening = false;
            _openedAtTickMs = Environment.TickCount64;
        }

        if (!_isOpen)
        {
            FinishHide();
            return;
        }

        // Re-assert keyboard focus at Input priority so tray/Dock/Alt+V launches stick reliably
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (_isOpen && IsVisible)
            {
                ForceForegroundActivate();
                _searchBox.Focus();
                Keyboard.Focus(_searchBox);
            }
        });

        _openSpring.SnapTo(0);
        ApplySpringPresence(0, slideDistanceDip: -8, minScale: 0.972);
        _springHost.Animate(_openSpring, 1.0, p => ApplySpringPresence(p, slideDistanceDip: -8, minScale: 0.972), SpringConfig.SpotlightOpen);
    }

    private void HideSmoothly()
    {
        if (!_isOpen)
        {
            if (IsVisible || _isShown)
                FinishHide();
            return;
        }
        _isOpen = false;
        _searchDebounceTimer.Stop();
        CancelPreviewLoad();

        if (_openSpring.Value <= 0.02 || Opacity <= 0.02)
        {
            FinishHide();
            return;
        }

        _hideFailsafeTimer.Stop();
        _hideFailsafeTimer.Start();
        _springHost.Animate(_openSpring, 0.0, p => ApplySpringPresence(p, slideDistanceDip: -6, minScale: 0.978), SpringConfig.SpotlightClose, onCompleted: () =>
        {
            if (!_isOpen)
                FinishHide();
        });
    }

    private void FinishHide()
    {
        _hideFailsafeTimer.Stop();
        _springHost.Cancel(_openSpring);
        _openSpring.SnapTo(0);
        Opacity = 0;
        _isShown = false;
        if (IsVisible)
            Hide();
        // Release visual trees, rows, and decoded preview bitmaps while hidden
        _previewPanel.Children.Clear();
        _listPanel.Children.Clear();
        _rows.Clear();
        ClearPreviewCache();
    }

    private void TogglePause()
    {
        _clipboard.IsPaused = !_clipboard.IsPaused;
        _pauseIconHost.Child = CoveIcons.Create(
            _clipboard.IsPaused ? CoveIcons.PlayOutline : CoveIcons.PauseOutline,
            13,
            _clipboard.IsPaused ? "StateDangerBrush" : "TextSecondaryBrush");
        _osd.Publish(new OsdNotification(
            OsdKind.Toast,
            _clipboard.IsPaused ? "\uE769" : "\uE77F",
            _clipboard.IsPaused ? "Clipboard monitoring paused" : "Clipboard monitoring resumed",
            DurationMs: 1100));
        UpdateFooter();
    }

    private void BuildTabsOnce()
    {
        foreach (FilterTab tab in Enum.GetValues<FilterTab>())
        {
            var captured = tab;
            var lbl = new TextBlock
            {
                Text = tab.ToString(),
                FontSize = 11.5
            };
            lbl.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");

            var pill = new Border
            {
                Padding = new Thickness(10, 4, 10, 4),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                BorderBrush = Brushes.Transparent,
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                Child = lbl
            };
            pill.MouseEnter += (_, _) =>
            {
                if (_activeTab != captured)
                    pill.SetResourceReference(Border.BackgroundProperty, "HoverPillFill");
            };
            pill.MouseLeave += (_, _) =>
            {
                if (_activeTab != captured)
                    pill.Background = Brushes.Transparent;
            };
            pill.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                if (_activeTab == captured) return;
                _activeTab = captured;
                UpdateTabStyles();
                RebuildList();
            };

            _tabVisuals[tab] = (pill, lbl);
            _tabsPanel.Children.Add(pill);
        }

        UpdateTabStyles();
    }

    private void UpdateTabStyles()
    {
        foreach (var kv in _tabVisuals)
        {
            bool active = kv.Key == _activeTab;
            var (pill, lbl) = kv.Value;
            lbl.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            lbl.SetResourceReference(TextBlock.ForegroundProperty, active ? "TextPrimaryBrush" : "TextSecondaryBrush");
            if (active)
            {
                pill.SetResourceReference(Border.BackgroundProperty, "SurfaceElevatedBrush");
                pill.SetResourceReference(Border.BorderBrushProperty, "SurfaceElevatedBorderBrush");
            }
            else
            {
                pill.Background = Brushes.Transparent;
                pill.BorderBrush = Brushes.Transparent;
            }
        }
    }

    private void RebuildList()
    {
        string q = (_searchBox.Text ?? string.Empty).Trim();
        _rows.Clear();
        _totalMatchCount = 0;
        _listPanel.Children.Clear();
        _mouseMovedSinceRender = false;

        if (_activeTab == FilterTab.Snippets)
        {
            foreach (var snip in _snippets.GetAll())
            {
                if (!string.IsNullOrEmpty(q) &&
                    !FuzzyMatcher.Match(q, snip.Title).IsMatch &&
                    !FuzzyMatcher.Match(q, snip.Keyword).IsMatch &&
                    !FuzzyMatcher.Match(q, snip.Content).IsMatch)
                    continue;
                _totalMatchCount++;
                if (_rows.Count < MaxRenderedRows)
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

                _totalMatchCount++;
                if (_rows.Count < MaxRenderedRows)
                    _rows.Add(new DisplayRow(entry, null));
            }
        }

        _selectedIndex = Math.Clamp(_selectedIndex, 0, Math.Max(0, _rows.Count - 1));

        for (int i = 0; i < _rows.Count; i++)
            _listPanel.Children.Add(BuildListCard(_rows[i], i));

        if (_rows.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = _activeTab == FilterTab.Snippets
                    ? "No snippets found"
                    : "No matching clipboard entries yet · Copy text or images anywhere",
                FontSize = 12,
                LineHeight = 18,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(12, 24, 12, 12)
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            _listPanel.Children.Add(empty);
        }

        HighlightSelectedAndPreview(snapSelection: true);
        UpdateFooter();
    }

    private Border BuildListCard(DisplayRow row, int index)
    {
        var g = new Grid { VerticalAlignment = VerticalAlignment.Center };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        string iconPath = row.Snippet is not null ? CoveIcons.Code
            : row.Entry!.Kind switch
            {
                ClipboardContentKind.Image => CoveIcons.ImageFrame,
                ClipboardContentKind.Url => CoveIcons.Globe,
                ClipboardContentKind.Code => CoveIcons.Code,
                ClipboardContentKind.Files => CoveIcons.Folder,
                _ => CoveIcons.FileDoc
            };

        var ico = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = CoveIcons.Create(iconPath, 13.5, "TextSecondaryBrush")
        };

        var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 8, 0) };
        var title = new TextBlock
        {
            Text = (row.Snippet is not null ? row.Snippet.Title : row.Entry!.PreviewText).Replace('\r', ' ').Replace('\n', ' '),
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        title.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        string subStr = row.Snippet is not null
            ? row.Snippet.Keyword
            : $"{row.Entry!.SourceApp ?? row.Entry.Kind.ToString()} · {FormatAgo(row.Entry.CapturedAtUtc)}";

        var sub = new TextBlock { Text = subStr, FontSize = 10.5, Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        sub.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        textStack.Children.Add(title);
        textStack.Children.Add(sub);
        Grid.SetColumn(textStack, 1);

        g.Children.Add(ico);
        g.Children.Add(textStack);

        if (row.Entry?.IsPinned == true)
        {
            var pin = new Border
            {
                VerticalAlignment = VerticalAlignment.Center,
                Child = CoveIcons.Create(CoveIcons.Pin, 11, "AccentBrush")
            };
            Grid.SetColumn(pin, 2);
            g.Children.Add(pin);
        }

        var border = new Border
        {
            Height = RowHeight,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 4, 10, 4),
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent,
            Child = g
        };

        border.MouseEnter += (_, _) =>
        {
            if (_mouseMovedSinceRender && _selectedIndex != index)
            {
                _selectedIndex = index;
                HighlightSelectedAndPreview(snapSelection: false);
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

    private void HighlightSelectedAndPreview(bool snapSelection)
    {
        CancelPreviewLoad();

        if (_rows.Count == 0 || _selectedIndex < 0 || _selectedIndex >= _rows.Count)
        {
            _selectionPill.Visibility = Visibility.Collapsed;
            _previewPanel.Children.Clear();
            return;
        }

        _selectionPill.Visibility = Visibility.Visible;
        double targetY = _selectedIndex * RowHeight;
        if (snapSelection)
        {
            _selectionYSpring.SnapTo(targetY);
            _selectionPillTransform.Y = targetY;
        }
        else
        {
            _springHost.Animate(_selectionYSpring, targetY, y => _selectionPillTransform.Y = y, SpringConfig.SelectionGlide);
        }

        EnsureSelectedRowVisible();

        _previewPanel.Children.Clear();
        var row = _rows[_selectedIndex];
        if (row.Snippet is { } snip)
        {
            string expanded = _snippets.ExpandTokens(snip.Content);
            AddPreviewHeader(snip.Title, $"Keyword: {snip.Keyword} · Tokens auto-expand", null);
            AddPreviewText(expanded, monospace: true);
            return;
        }

        var entry = row.Entry!;
        AddPreviewHeader(
            entry.SourceApp ?? entry.Kind.ToString(),
            $"{entry.Kind} · {entry.CapturedAtUtc.ToLocalTime():ddd, MMM d · HH:mm:ss}" + (entry.IsPinned ? " · Pinned" : ""),
            entry);

        if (entry.Kind == ClipboardContentKind.Image && !string.IsNullOrEmpty(entry.ImagePath))
        {
            string imagePath = entry.ImagePath;
            string dimsLabel = entry.PreviewText;
            if (TryGetCachedPreview(imagePath, out var cachedBmp))
            {
                AddImagePreviewControls(cachedBmp, dimsLabel);
            }
            else
            {
                var loading = new TextBlock { Text = "Loading preview…", FontSize = 11.5, Margin = new Thickness(0, 8, 0, 0) };
                loading.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
                _previewPanel.Children.Add(loading);

                long gen = Interlocked.Increment(ref _previewGeneration);
                var cts = new CancellationTokenSource();
                _previewCts = cts;
                var ct = cts.Token;

                _ = Task.Run(() =>
                {
                    if (ct.IsCancellationRequested || !File.Exists(imagePath))
                        return (BitmapSource?)null;
                    try
                    {
                        byte[] bytes = File.ReadAllBytes(imagePath);
                        if (ct.IsCancellationRequested) return null;
                        return BitmapHelper.FromBytes(bytes, decodePixelWidth: 520);
                    }
                    catch { return null; }
                }, ct).ContinueWith(t =>
                {
                    if (ct.IsCancellationRequested || t.Status != TaskStatus.RanToCompletion) return;
                    var bmp = t.Result;
                    if (bmp is null) return;

                    Dispatcher.BeginInvoke(() =>
                    {
                        if (_disposed || !_isOpen || Volatile.Read(ref _previewGeneration) != gen)
                            return;
                        PutCachedPreview(imagePath, bmp);
                        _previewPanel.Children.Remove(loading);
                        AddImagePreviewControls(bmp, dimsLabel);
                    });
                }, TaskScheduler.Default);
            }
        }
        else if (!string.IsNullOrEmpty(entry.FullText))
        {
            AddPreviewText(entry.FullText, monospace: entry.Kind == ClipboardContentKind.Code);
            int lineCount = entry.FullText.AsSpan().Count('\n') + 1;
            var stats = new TextBlock
            {
                Text = $"{entry.FullText.Length} chars · {lineCount} line(s)",
                FontSize = 11,
                Margin = new Thickness(0, 10, 0, 0)
            };
            stats.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            Typography.SetNumeralAlignment(stats, FontNumeralAlignment.Tabular);
            _previewPanel.Children.Add(stats);
        }
    }

    private void AddImagePreviewControls(BitmapSource bmp, string? originalLabel)
    {
        var img = new Image { Source = bmp, MaxHeight = 248, Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        var frame = new Border { CornerRadius = new CornerRadius(6), Child = img };
        CoveUiChrome.AttachRoundedClip(frame, 6);
        _previewPanel.Children.Add(frame);

        string label = !string.IsNullOrWhiteSpace(originalLabel) && originalLabel.Contains('×')
            ? originalLabel
            : $"{bmp.PixelWidth} × {bmp.PixelHeight} px";
        var dims = new TextBlock
        {
            Text = label,
            FontSize = 11,
            Margin = new Thickness(0, 8, 0, 0)
        };
        dims.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Typography.SetNumeralAlignment(dims, FontNumeralAlignment.Tabular);
        _previewPanel.Children.Add(dims);
    }

    private bool TryGetCachedPreview(string key, out BitmapSource bmp)
    {
        if (_previewCacheMap.TryGetValue(key, out var node))
        {
            _previewCacheLru.Remove(node);
            _previewCacheLru.AddFirst(node);
            bmp = node.Value.Bitmap;
            return true;
        }
        bmp = null!;
        return false;
    }

    private void PutCachedPreview(string key, BitmapSource bmp)
    {
        if (_previewCacheMap.TryGetValue(key, out var existing))
        {
            _previewCacheLru.Remove(existing);
            existing.Value = (key, bmp);
            _previewCacheLru.AddFirst(existing);
            return;
        }

        while (_previewCacheMap.Count >= MaxCachedPreviews && _previewCacheLru.Last is { } oldest)
        {
            _previewCacheMap.Remove(oldest.Value.Key);
            _previewCacheLru.RemoveLast();
        }

        var node = new LinkedListNode<(string Key, BitmapSource Bitmap)>((key, bmp));
        _previewCacheLru.AddFirst(node);
        _previewCacheMap[key] = node;
    }

    private void ClearPreviewCache()
    {
        _previewCacheMap.Clear();
        _previewCacheLru.Clear();
    }

    private void CancelPreviewLoad()
    {
        Interlocked.Increment(ref _previewGeneration);
        var prev = Interlocked.Exchange(ref _previewCts, null);
        if (prev is not null)
        {
            try { prev.Cancel(); prev.Dispose(); } catch { }
        }
    }

    private void EnsureSelectedRowVisible()
    {
        if (_rows.Count == 0) return;

        double rowTop = _selectedIndex * RowHeight;
        double rowBottom = rowTop + RowHeight + 12;
        double viewTop = _listScroller.VerticalOffset;
        double viewHeight = _listScroller.ViewportHeight > 0 ? _listScroller.ViewportHeight : 330;
        double viewBottom = viewTop + viewHeight;

        if (rowTop < viewTop)
            _listScroller.ScrollToVerticalOffset(rowTop);
        else if (rowBottom > viewBottom)
            _listScroller.ScrollToVerticalOffset(Math.Max(0, rowBottom - viewHeight));
    }

    private void AddPreviewHeader(string title, string subtitle, ClipboardEntry? entry)
    {
        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel();
        var t = new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        t.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        var s = new TextBlock { Text = subtitle, FontSize = 11, Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        s.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        left.Children.Add(t);
        left.Children.Add(s);
        headerGrid.Children.Add(left);

        if (entry is not null)
        {
            var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(8, 0, 0, 0) };
            actions.Children.Add(MakeMiniIconButton(CoveIcons.Copy, "Paste (Enter)", () => PasteSelected(plainText: false)));
            actions.Children.Add(MakeMiniIconButton(entry.IsPinned ? CoveIcons.Unpin : CoveIcons.Pin, entry.IsPinned ? "Unpin (Ctrl+P)" : "Pin (Ctrl+P)", () => _clipboard.TogglePin(entry.Id)));
            actions.Children.Add(MakeMiniIconButton(CoveIcons.Trash, "Remove (Del)", () => _clipboard.DeleteEntry(entry.Id), danger: true));
            Grid.SetColumn(actions, 1);
            headerGrid.Children.Add(actions);
        }

        _previewPanel.Children.Add(headerGrid);
        _previewPanel.Children.Add(CoveUiChrome.MakeHairlineDivider(verticalMargin: 10));
    }

    private void AddPreviewText(string text, bool monospace)
    {
        var tb = new TextBlock
        {
            Text = text.Length > 4000 ? text[..4000] + "\n…" : text,
            FontSize = monospace ? 11.5 : 12.5,
            LineHeight = monospace ? 18 : 19,
            TextWrapping = TextWrapping.Wrap
        };
        tb.SetResourceReference(TextBlock.FontFamilyProperty, monospace ? "FontMono" : "FontPrimary");
        tb.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        if (monospace)
        {
            var codeBox = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 8, 10, 8),
                BorderThickness = new Thickness(1),
                Child = tb
            };
            codeBox.SetResourceReference(Border.BackgroundProperty, "GlassCardFill");
            codeBox.SetResourceReference(Border.BorderBrushProperty, "DividerBrush");
            _previewPanel.Children.Add(codeBox);
        }
        else
        {
            _previewPanel.Children.Add(tb);
        }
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
            HandleEscape();
            return;
        }

        if (e.Key == Key.Down && _rows.Count > 0)
        {
            e.Handled = true;
            _selectedIndex = (_selectedIndex + 1) % _rows.Count;
            HighlightSelectedAndPreview(snapSelection: false);
        }
        else if (e.Key == Key.Up && _rows.Count > 0)
        {
            e.Handled = true;
            _selectedIndex = (_selectedIndex - 1 + _rows.Count) % _rows.Count;
            HighlightSelectedAndPreview(snapSelection: false);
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
        }
        else if (e.Key == Key.Delete &&
                 _selectedIndex >= 0 && _selectedIndex < _rows.Count && _rows[_selectedIndex].Entry is { } toDel)
        {
            e.Handled = true;
            _clipboard.DeleteEntry(toDel.Id);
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
        _footerInfo.Text = _totalMatchCount > _rows.Count
            ? $"{status}Showing {_rows.Count} of {_totalMatchCount} items"
            : $"{status}{_rows.Count} item{(_rows.Count == 1 ? "" : "s")}";
    }

    private static Button MakeMiniIconButton(string iconPath, string tooltip, Action click, bool danger = false)
    {
        var btn = new Button
        {
            Content = CoveIcons.Create(iconPath, 13, danger ? "StateDangerBrush" : "TextSecondaryBrush"),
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

    private readonly EventHandler _historyChangedHandler;
    private readonly EventHandler<ShellSettings> _settingsChangedHandler;
    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _hideFailsafeTimer.Stop();
        _searchDebounceTimer.Stop();
        CancelPreviewLoad();
        ClearPreviewCache();
        _hwndSource?.RemoveHook(WndProc);
        _clipboard.HistoryChanged -= _historyChangedHandler;
        _settingsStore.SettingsChanged -= _settingsChangedHandler;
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
