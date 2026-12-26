using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.Core.Physics;
using Cove.Core.Spotlight;
using Cove.DesignSystem.Controls;
using Cove.DesignSystem.Motion;

namespace Cove.Modules.Spotlight;

/// <summary>
/// Minimalist, zero-latency (&lt;15ms open, &lt;2ms local search) Cove Indirect Glass Spotlight launcher.
/// Opens as a pure 600px floating search bar, expands smoothly on keystroke with sleek single-line
/// rows, two-phase non-blocking Everything IPC file merging, smart on-demand preview (auto for rich
/// visual/text items or toggled via Ctrl+P), and a Raycast-style Action Panel (Ctrl+K / Tab).
/// </summary>
public sealed class SpotlightWindow : AcrylicGlassWindow, IDisposable
{
    private const double CompactWidth = 600;
    private const double ExpandedWidth = 860;
    private const double PreviewPaneWidth = 260;
    private const double SearchBarHeight = 56;
    private const double RowHeight = 40;
    private const int MaxVisibleRows = 8;
    private const double ResultsVerticalPadding = 12; // 6 top + 6 bottom
    private const double FooterHeight = 30;
    private const double WindowBorderAllowance = 2;

    private static readonly DropShadowEffect ActionPanelShadow = CreateFrozenActionShadow();

    private static DropShadowEffect CreateFrozenActionShadow()
    {
        var fx = new DropShadowEffect
        {
            Color = Colors.Black,
            Direction = 270,
            ShadowDepth = 4,
            BlurRadius = 18,
            Opacity = 0.38
        };
        fx.Freeze();
        return fx;
    }

    private readonly SpotlightSearchCoordinator _coordinator;
    private readonly IBitmapIconCache _iconCache;
    private readonly ISettingsStore _settingsStore;
    private readonly IClipboardHistoryService _clipboard;
    private readonly IOsdBus _osd;

    private readonly SpringHost _springHost = new();
    private readonly DampedSpring _openSpring = new(0, SpringConfig.SpotlightOpen);
    private readonly DampedSpring _previewRevealSpring = new(0, SpringConfig.FlyoutOpen);
    private readonly DampedSpring _selectionYSpring = new(0, SpringConfig.SelectionGlide);
    private readonly DampedSpring _actionPanelSpring = new(0, SpringConfig.FlyoutOpen);
    private readonly TranslateTransform _selectionPillTransform = new(0, 0);
    private readonly TranslateTransform _previewRevealTransform = new(0, 0);
    private readonly TranslateTransform _actionPanelTransform = new(0, 8);

    private readonly UIElement _searchIcon;
    private readonly Border _searchIconHost;
    private readonly TextBox _queryBox;
    private readonly TextBlock _placeholderText;
    private readonly TextBlock _scopePillText;
    private readonly Border _scopePill;
    private readonly Border _resultsDivider;
    private readonly Grid _bodyGrid;
    private readonly ColumnDefinition _previewColumn;
    private readonly ScrollViewer _resultsScroller;
    private readonly Border _selectionPill;
    private readonly StackPanel _resultsPanel;
    private readonly List<PooledResultRow> _rowPool = new(14);
    private readonly TextBlock _emptyStateText;
    private readonly Border _previewDivider;
    private readonly ScrollViewer _previewScroller;
    private readonly StackPanel _previewContent;
    private readonly Border _footerDivider;
    private readonly Grid _footerBar;
    private readonly TextBlock _footerStatus;
    private readonly StackPanel _footerHints;
    private readonly Border _actionPanelOverlay;
    private readonly StackPanel _actionListPanel;

    private IReadOnlyList<SpotlightResult> _results = Array.Empty<SpotlightResult>();
    private IReadOnlyList<SpotlightAction> _activeActions = Array.Empty<SpotlightAction>();
    private string _appliedQuery = string.Empty;
    private const long DeactivateGraceMs = 180;
    private readonly DispatcherTimer _hideFailsafeTimer = new() { Interval = TimeSpan.FromMilliseconds(260) };
    private int _selectedIndex;
    private int _selectedActionIndex;
    private bool _isActionPanelOpen;
    private volatile bool _isOpen;
    private volatile bool _isShown;
    private bool _isOpening;
    private long _openedAtTickMs;
    private bool _prewarmed;
    private HwndSource? _hwndSource;
    private bool _isResettingQuery;
    private bool _isPreviewOpen;
    private bool? _manualPreviewOverride;
    private long _searchGeneration;
    private long _previewGeneration;
    private CancellationTokenSource? _asyncSearchCts;
    private CancellationTokenSource? _previewCts;
    private Point _lastMousePos = new(-1, -1);
    private bool _mouseMovedSinceRender;
    private (string? PrimaryVerb, bool HasActions, bool HasPreview, bool IsPreviewOpen) _lastFooterHintSig;
    private bool _searchIconIsEmpty = true;

    public SpotlightWindow(
        SpotlightSearchCoordinator coordinator,
        IBitmapIconCache iconCache,
        ISettingsStore settingsStore,
        IClipboardHistoryService clipboard,
        IOsdBus osd)
    {
        _coordinator = coordinator;
        _iconCache = iconCache;
        _settingsStore = settingsStore;
        _clipboard = clipboard;
        _osd = osd;

        ApplyNoActivateStyle = false;
        DarkAcrylicAlpha = 224;
        LightAcrylicAlpha = 236;
        GlassCornerRadius = new CornerRadius(8);
        Opacity = 0;

        var rootGrid = new Grid();
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(SearchBarHeight) });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // top divider
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // results + preview
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // footer divider
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // footer

        // 1. Minimalist Search Bar
        var searchRow = new Grid { Margin = new Thickness(16, 0, 16, 0) };
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _searchIcon = CoveIcons.Create(CoveIcons.Search, 16, "TextMutedBrush", strokeThickness: 1.75);
        _searchIconHost = new Border
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = _searchIcon
        };

        var inputHost = new Grid { VerticalAlignment = VerticalAlignment.Center };

        _placeholderText = new TextBlock
        {
            Text = "Search…",
            FontSize = 17,
            FontWeight = FontWeights.Normal,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Opacity = 0.55
        };
        _placeholderText.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
        _placeholderText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        _queryBox = new TextBox
        {
            FontSize = 17,
            FontWeight = FontWeights.Normal,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(0)
        };
        _queryBox.SetResourceReference(TextBox.FontFamilyProperty, "FontDisplay");
        _queryBox.SetResourceReference(TextBox.ForegroundProperty, "TextPrimaryBrush");
        _queryBox.SetResourceReference(TextBox.CaretBrushProperty, "AccentBrush");
        _queryBox.TextChanged += OnQueryTextChanged;

        inputHost.Children.Add(_placeholderText);
        inputHost.Children.Add(_queryBox);
        Grid.SetColumn(inputHost, 1);

        // Minimal scope chip — hidden during normal search, appears only for explicit prefixes (f , >, cb, kill, etc.)
        _scopePillText = new TextBlock
        {
            Text = string.Empty,
            FontSize = 10.5,
            FontWeight = FontWeights.Medium
        };
        _scopePillText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

        _scopePill = new Border
        {
            Padding = new Thickness(8, 2.5, 8, 2.5),
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            Visibility = Visibility.Collapsed,
            Child = _scopePillText
        };
        _scopePill.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");
        Grid.SetColumn(_scopePill, 2);

        searchRow.Children.Add(_searchIconHost);
        searchRow.Children.Add(inputHost);
        searchRow.Children.Add(_scopePill);
        rootGrid.Children.Add(searchRow);

        // 2. Results Divider
        _resultsDivider = new Border { Height = 1, Margin = new Thickness(12, 0, 12, 0), Visibility = Visibility.Collapsed };
        _resultsDivider.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
        Grid.SetRow(_resultsDivider, 1);
        rootGrid.Children.Add(_resultsDivider);

        // 3. Body Grid: Scrollable Results (left) + On-Demand Contextual Preview (right)
        _bodyGrid = new Grid { Visibility = Visibility.Collapsed };
        _bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _previewColumn = new ColumnDefinition { Width = new GridLength(0) };
        _bodyGrid.ColumnDefinitions.Add(_previewColumn);

        // 120Hz gliding concentric selection capsule (6px inner radius inside 8px DWM window, crisp 1px rim)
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

        _resultsPanel = new StackPanel { Margin = new Thickness(8, 6, 8, 6) };

        _emptyStateText = new TextBlock
        {
            Text = "No matching results",
            FontSize = 12.5,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 16, 0, 16),
            Visibility = Visibility.Collapsed
        };
        _emptyStateText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _emptyStateText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        var resultsLayer = new Grid();
        resultsLayer.Children.Add(_selectionPill);
        resultsLayer.Children.Add(_resultsPanel);
        resultsLayer.Children.Add(_emptyStateText);

        _resultsScroller = new ScrollViewer
        {
            Content = resultsLayer,
            MaxHeight = (MaxVisibleRows * RowHeight) + ResultsVerticalPadding,
            CanContentScroll = false
        };
        _resultsScroller.SetResourceReference(FrameworkElement.StyleProperty, "LiquidThinScrollViewer");
        _bodyGrid.Children.Add(_resultsScroller);

        _previewDivider = new Border { Width = 1, Margin = new Thickness(0, 10, 0, 10), Visibility = Visibility.Collapsed };
        _previewDivider.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
        Grid.SetColumn(_previewDivider, 1);
        _bodyGrid.Children.Add(_previewDivider);

        _previewContent = new StackPanel { Margin = new Thickness(16, 12, 16, 12) };
        _previewScroller = new ScrollViewer
        {
            Content = _previewContent,
            Visibility = Visibility.Collapsed,
            MaxHeight = (MaxVisibleRows * RowHeight) + ResultsVerticalPadding,
            RenderTransform = _previewRevealTransform
        };
        _previewScroller.SetResourceReference(FrameworkElement.StyleProperty, "LiquidThinScrollViewer");
        Grid.SetColumn(_previewScroller, 2);
        _bodyGrid.Children.Add(_previewScroller);

        // Action Panel overlay floating cleanly with elevation shadow at bottom-right inside body
        _actionListPanel = new StackPanel { MinWidth = 240 };
        _actionPanelOverlay = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 12, 8),
            Padding = new Thickness(4),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Visibility = Visibility.Collapsed,
            SnapsToDevicePixels = true,
            RenderTransform = _actionPanelTransform,
            Effect = ActionPanelShadow,
            Child = _actionListPanel
        };
        _actionPanelOverlay.SetResourceReference(Border.BackgroundProperty, "ContextMenuFill");
        _actionPanelOverlay.SetResourceReference(Border.BorderBrushProperty, "SpecularRimBrush");
        Grid.SetColumnSpan(_actionPanelOverlay, 3);
        _bodyGrid.Children.Add(_actionPanelOverlay);

        Grid.SetRow(_bodyGrid, 2);
        rootGrid.Children.Add(_bodyGrid);

        // 4. Ultra-minimal Footer (only visible when results are shown)
        _footerDivider = new Border { Height = 1, Margin = new Thickness(12, 0, 12, 0), Visibility = Visibility.Collapsed };
        _footerDivider.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
        Grid.SetRow(_footerDivider, 3);
        rootGrid.Children.Add(_footerDivider);

        _footerBar = new Grid
        {
            Height = FooterHeight,
            Margin = new Thickness(16, 0, 16, 0),
            Visibility = Visibility.Collapsed
        };
        _footerBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _footerBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _footerStatus = new TextBlock
        {
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 12, 0),
            Opacity = 0.80
        };
        _footerStatus.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _footerStatus.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        _footerHints = CoveUiChrome.MakeKeycapLegend(("↵", "Open"), ("Ctrl+K", "Actions"));
        Grid.SetColumn(_footerHints, 1);

        _footerBar.Children.Add(_footerStatus);
        _footerBar.Children.Add(_footerHints);
        Grid.SetRow(_footerBar, 4);
        rootGrid.Children.Add(_footerBar);

        SetGlassContent(rootGrid, new Thickness(0));

        SourceInitialized += (_, _) =>
        {
            nint hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != 0)
            {
                _hwndSource = HwndSource.FromHwnd(hwnd);
                _hwndSource?.AddHook(WndProc);
            }
        };

        PreviewKeyDown += OnSpotlightKeyDown;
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
        _settingsChangedHandler = (_, s) =>
        {
            if (!_disposed) Dispatcher.BeginInvoke(() => _springHost.RespectReduceMotion = s.Theme.RespectReduceMotion);
        };
        _settingsStore.SettingsChanged += _settingsChangedHandler;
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
        Width = CompactWidth;
        Height = SearchBarHeight + WindowBorderAllowance;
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
            else OpenSpotlight();
        });
    }

    public bool IsSpotlightOpen => _isOpen || _isShown;

    public void HandleEscapeAsync()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Send, HandleEscape);
    }

    public void HandleEscape()
    {
        if (!_isOpen && !IsVisible && !_isShown)
            return;

        if (_isOpen && _isActionPanelOpen)
            CloseActionPanel();
        else
            HideSmoothly();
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

    private void OpenSpotlight()
    {
        _hideFailsafeTimer.Stop();
        _isOpening = true;
        _openedAtTickMs = Environment.TickCount64;
        _isOpen = true;
        _isActionPanelOpen = false;
        _manualPreviewOverride = null;
        _isPreviewOpen = false;
        _mouseMovedSinceRender = false;
        _lastMousePos = new Point(-1, -1);

        CancelAsyncSearch();
        CancelPreviewLoad();
        Interlocked.Increment(ref _searchGeneration);
        Interlocked.Increment(ref _previewGeneration);

        RefreshAcrylicBackdrop();

        // Reset query without triggering a redundant search pass
        _isResettingQuery = true;
        _queryBox.Text = string.Empty;
        _isResettingQuery = false;

        _appliedQuery = string.Empty;
        _placeholderText.Visibility = Visibility.Visible;
        if (!_searchIconIsEmpty)
        {
            _searchIconIsEmpty = true;
            CoveIcons.SetBrushKey(_searchIcon, "TextMutedBrush");
        }
        _scopePill.Visibility = Visibility.Collapsed;
        _actionPanelOverlay.Visibility = Visibility.Collapsed;

        // Immediately clear any previous results so stale items can NEVER linger or execute
        ClearResultsToMinimalBar();

        Width = CompactWidth;
        Height = SearchBarHeight + WindowBorderAllowance;
        PositionOnCursorMonitor(CompactWidth, 420, verticalBias: 0.22);

        try
        {
            Opacity = 0;
            _isShown = true;
            Show();
            ForceForegroundActivate();
            _queryBox.Focus();
            Keyboard.Focus(_queryBox);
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

        // Re-assert keyboard focus at Input priority so clicks from WS_EX_NOACTIVATE Dock always stick
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (_isOpen && IsVisible)
            {
                ForceForegroundActivate();
                _queryBox.Focus();
                Keyboard.Focus(_queryBox);
            }
        });

        _openSpring.SnapTo(0);
        ApplySpringPresence(0, slideDistanceDip: -10, minScale: 0.972);
        _springHost.Animate(_openSpring, 1.0, p => ApplySpringPresence(p, slideDistanceDip: -10, minScale: 0.972), SpringConfig.SpotlightOpen);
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
        _isActionPanelOpen = false;
        _actionPanelOverlay.Visibility = Visibility.Collapsed;
        CancelAsyncSearch();
        CancelPreviewLoad();
        Interlocked.Increment(ref _searchGeneration);
        Interlocked.Increment(ref _previewGeneration);

        if (_openSpring.Value <= 0.02 || Opacity <= 0.02)
        {
            FinishHide();
            return;
        }

        _hideFailsafeTimer.Stop();
        _hideFailsafeTimer.Start();
        _springHost.Animate(_openSpring, 0.0, p => ApplySpringPresence(p, slideDistanceDip: -6, minScale: 0.98), SpringConfig.SpotlightClose, onCompleted: () =>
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
        ClearResultsToMinimalBar();
    }

    private void ClearResultsToMinimalBar()
    {
        CancelPreviewLoad();
        _results = Array.Empty<SpotlightResult>();
        _selectedIndex = 0;
        for (int i = 0; i < _rowPool.Count; i++)
        {
            var row = _rowPool[i];
            row.Container.Visibility = Visibility.Collapsed;
            row.BitmapIcon.Source = null;
            row.IconRequestGen = 0;
        }
        _previewContent.Children.Clear();
        _resultsScroller.ScrollToTop();
        _selectionPill.Visibility = Visibility.Collapsed;
        _emptyStateText.Visibility = Visibility.Collapsed;
        _resultsDivider.Visibility = Visibility.Collapsed;
        _bodyGrid.Visibility = Visibility.Collapsed;
        _footerDivider.Visibility = Visibility.Collapsed;
        _footerBar.Visibility = Visibility.Collapsed;
        _previewColumn.Width = new GridLength(0);
        _previewDivider.Visibility = Visibility.Collapsed;
        _previewScroller.Visibility = Visibility.Collapsed;
        _isPreviewOpen = false;
        _footerStatus.Text = string.Empty;
        UpdateWindowDimensions(snapWidth: true);
    }

    private void OnQueryTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isResettingQuery) return;

        string text = _queryBox.Text ?? string.Empty;
        bool isEmpty = string.IsNullOrEmpty(text);

        _placeholderText.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;
        if (isEmpty != _searchIconIsEmpty)
        {
            _searchIconIsEmpty = isEmpty;
            CoveIcons.SetBrushKey(_searchIcon, isEmpty ? "TextMutedBrush" : "AccentBrush");
        }

        if (_isActionPanelOpen)
            CloseActionPanel();

        UpdateScopePill(text);
        RunTwoPhaseSearch(text);
    }

    private void UpdateScopePill(string text)
    {
        string t = text.TrimStart();
        string? scope = t.StartsWith('>') ? "Shell"
            : (t.StartsWith("kill ", StringComparison.OrdinalIgnoreCase) || t.Equals("kill", StringComparison.OrdinalIgnoreCase)) ? "Kill"
            : (t.StartsWith("cb ", StringComparison.OrdinalIgnoreCase) || t.Equals("cb", StringComparison.OrdinalIgnoreCase)) ? "Clipboard"
            : t.StartsWith(';') ? "Snippets"
            : t.StartsWith("b ", StringComparison.OrdinalIgnoreCase) ? "Bookmarks"
            : t.StartsWith("s ", StringComparison.OrdinalIgnoreCase) ? "Settings"
            : t.StartsWith("f ", StringComparison.OrdinalIgnoreCase) ? "Files"
            : t.StartsWith('!') ? "Web"
            : null;

        if (scope is null)
        {
            _scopePill.Visibility = Visibility.Collapsed;
        }
        else
        {
            _scopePillText.Text = scope;
            _scopePill.Visibility = Visibility.Visible;
        }
    }

    private void RunTwoPhaseSearch(string query)
    {
        CancelAsyncSearch();
        long gen = Interlocked.Increment(ref _searchGeneration);

        if (string.IsNullOrWhiteSpace(query))
        {
            _appliedQuery = string.Empty;
            _manualPreviewOverride = null;
            ClearResultsToMinimalBar();
            return;
        }

        // Phase 1: Instant synchronous local results (<2ms) — zero lag, zero stale rows!
        IReadOnlyList<SpotlightResult> instantResults;
        try
        {
            instantResults = _coordinator.SearchInstant(query);
        }
        catch
        {
            instantResults = Array.Empty<SpotlightResult>();
        }

        _appliedQuery = query;

        bool isProcessQuery = _coordinator.IsProcessKillQuery(query);
        if (isProcessQuery)
        {
            bool needsRefresh = _coordinator.NeedsAsyncProcessSearch(query);
            ApplyResults(
                instantResults,
                preserveSelectionId: null,
                pendingStatusText: (needsRefresh && instantResults.Count == 0) ? "Loading processes…" : null);

            // Always resolve icons/fresh snapshot off the UI thread for kill queries
            var pCts = new CancellationTokenSource();
            _asyncSearchCts = pCts;
            var pct = pCts.Token;

            _ = Task.Run(async () =>
            {
                try
                {
                    var procs = await _coordinator.SearchProcessesAsync(query, pct).ConfigureAwait(false);
                    if (pct.IsCancellationRequested || Volatile.Read(ref _searchGeneration) != gen)
                        return;

                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (!_isOpen || Volatile.Read(ref _searchGeneration) != gen)
                            return;

                        string? keepId = _selectedIndex > 0 && _selectedIndex < _results.Count
                            ? _results[_selectedIndex].Id
                            : null;
                        ApplyResults(procs, preserveSelectionId: keepId, pendingStatusText: null);
                    });
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
                catch { }
                finally
                {
                    pCts.Dispose();
                }
            });
            return;
        }

        bool waitingForExplicitFiles = query.TrimStart().StartsWith("f ", StringComparison.OrdinalIgnoreCase) &&
                                       _coordinator.NeedsAsyncFileSearch(query);

        ApplyResults(
            instantResults,
            preserveSelectionId: null,
            pendingStatusText: waitingForExplicitFiles ? "Searching files…" : null);

        // Phase 2: Non-blocking async Everything IPC file search
        if (!_coordinator.NeedsAsyncFileSearch(query))
            return;

        var cts = new CancellationTokenSource();
        _asyncSearchCts = cts;
        var ct = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                // Short coalesce window so rapid bursts send one Everything IPC query
                await Task.Delay(40, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || Volatile.Read(ref _searchGeneration) != gen)
                    return;

                var fileHits = await _coordinator.SearchEverythingAsync(query, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || Volatile.Read(ref _searchGeneration) != gen)
                    return;

                var merged = _coordinator.MergeWithEverything(query, instantResults, fileHits);
                if (ct.IsCancellationRequested || Volatile.Read(ref _searchGeneration) != gen)
                    return;

                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (!_isOpen || Volatile.Read(ref _searchGeneration) != gen)
                        return;

                    // Preserve the user's current selection if they already arrowed down
                    string? keepId = _selectedIndex > 0 && _selectedIndex < _results.Count
                        ? _results[_selectedIndex].Id
                        : null;

                    ApplyResults(merged, preserveSelectionId: keepId, pendingStatusText: null);
                });
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch { }
            finally
            {
                cts.Dispose();
            }
        });
    }

    private void CancelAsyncSearch()
    {
        var old = _asyncSearchCts;
        _asyncSearchCts = null;
        if (old is not null)
        {
            try { old.Cancel(); } catch { }
        }
    }

    private void CancelPreviewLoad()
    {
        var old = _previewCts;
        _previewCts = null;
        if (old is not null)
        {
            try { old.Cancel(); } catch { }
        }
    }

    private void ApplyResults(
        IReadOnlyList<SpotlightResult> results,
        string? preserveSelectionId,
        string? pendingStatusText)
    {
        _results = results;
        _mouseMovedSinceRender = false;

        int nextIdx = 0;
        if (!string.IsNullOrEmpty(preserveSelectionId))
        {
            for (int i = 0; i < _results.Count; i++)
            {
                if (string.Equals(_results[i].Id, preserveSelectionId, StringComparison.OrdinalIgnoreCase))
                {
                    nextIdx = i;
                    break;
                }
            }
        }
        _selectedIndex = _results.Count > 0 ? Math.Clamp(nextIdx, 0, _results.Count - 1) : 0;

        RenderResultRows(pendingStatusText);
        UpdateSelectionAndPreview(snapSelection: preserveSelectionId is null);
    }

    private void RenderResultRows(string? pendingStatusText)
    {
        bool hasResults = _results.Count > 0;
        bool showBody = hasResults || !string.IsNullOrEmpty(pendingStatusText) || !string.IsNullOrWhiteSpace(_appliedQuery);

        _resultsDivider.Visibility = showBody ? Visibility.Visible : Visibility.Collapsed;
        _bodyGrid.Visibility = showBody ? Visibility.Visible : Visibility.Collapsed;
        _footerDivider.Visibility = hasResults ? Visibility.Visible : Visibility.Collapsed;
        _footerBar.Visibility = hasResults ? Visibility.Visible : Visibility.Collapsed;

        if (!hasResults)
        {
            for (int i = 0; i < _rowPool.Count; i++)
            {
                _rowPool[i].Container.Visibility = Visibility.Collapsed;
                _rowPool[i].BitmapIcon.Source = null;
            }
            _emptyStateText.Text = !string.IsNullOrEmpty(pendingStatusText) ? pendingStatusText : "No matching results";
            _emptyStateText.Visibility = showBody ? Visibility.Visible : Visibility.Collapsed;
            _selectionPill.Visibility = Visibility.Collapsed;
            _resultsScroller.ScrollToTop();
            return;
        }

        _emptyStateText.Visibility = Visibility.Collapsed;

        // Grow pooled row visuals lazily up to current result count (bounded by MaxResults <= 14)
        while (_rowPool.Count < _results.Count)
        {
            var pooled = CreatePooledResultRow();
            _rowPool.Add(pooled);
            _resultsPanel.Children.Add(pooled.Container);
        }

        long gen = Volatile.Read(ref _searchGeneration);
        for (int i = 0; i < _results.Count; i++)
        {
            BindPooledRow(_rowPool[i], _results[i], i, gen);
        }

        for (int i = _results.Count; i < _rowPool.Count; i++)
        {
            var unused = _rowPool[i];
            if (unused.Container.Visibility != Visibility.Collapsed)
            {
                unused.Container.Visibility = Visibility.Collapsed;
                unused.BitmapIcon.Source = null;
                unused.IconRequestGen = 0;
            }
        }

        _resultsScroller.ScrollToTop();
    }

    private PooledResultRow CreatePooledResultRow()
    {
        var rowGrid = new Grid { Height = RowHeight - 4 };
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var iconLayer = new Grid
        {
            Width = 22,
            Height = 22,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var swatchBorder = new Border
        {
            Width = 18,
            Height = 18,
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        swatchBorder.SetResourceReference(Border.BorderBrushProperty, "SpecularRimBrush");

        var vectorHost = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };

        var bitmapIcon = new Image
        {
            Width = 20,
            Height = 20,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        RenderOptions.SetBitmapScalingMode(bitmapIcon, BitmapScalingMode.HighQuality);

        iconLayer.Children.Add(swatchBorder);
        iconLayer.Children.Add(vectorHost);
        iconLayer.Children.Add(bitmapIcon);
        rowGrid.Children.Add(iconLayer);

        var titleBlock = new TextBlock
        {
            FontSize = 13.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(4, 0, 12, 0)
        };
        titleBlock.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        Grid.SetColumn(titleBlock, 1);
        rowGrid.Children.Add(titleBlock);

        var hintBlock = new TextBlock
        {
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 190,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Opacity = 0.72,
            Visibility = Visibility.Collapsed
        };
        hintBlock.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        hintBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Grid.SetColumn(hintBlock, 2);
        rowGrid.Children.Add(hintBlock);

        var container = new Border
        {
            Height = RowHeight,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 2, 12, 2),
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent,
            Child = rowGrid
        };

        var pooled = new PooledResultRow(container, swatchBorder, vectorHost, bitmapIcon, titleBlock, hintBlock);

        container.MouseEnter += (_, _) =>
        {
            // Ignore synthetic MouseEnter caused by window expanding under a stationary cursor
            int idx = pooled.BoundIndex;
            if (_mouseMovedSinceRender && !_isActionPanelOpen && idx >= 0 && idx < _results.Count && _selectedIndex != idx)
            {
                _selectedIndex = idx;
                UpdateSelectionAndPreview(snapSelection: false);
            }
        };

        container.MouseLeftButtonUp += (_, e) =>
        {
            int idx = pooled.BoundIndex;
            if (idx < 0 || idx >= _results.Count) return;
            e.Handled = true;
            _selectedIndex = idx;
            ExecuteSelected(shiftModifier: (Keyboard.Modifiers & ModifierKeys.Shift) != 0);
        };

        return pooled;
    }

    private void BindPooledRow(PooledResultRow row, SpotlightResult item, int index, long searchGen)
    {
        row.BoundIndex = index;
        row.IconRequestGen = searchGen;
        if (row.Container.Visibility != Visibility.Visible)
            row.Container.Visibility = Visibility.Visible;

        BindRowIcon(row, item, searchGen);

        // Update single-line primary title with accent-highlighted matched runs
        var titleBlock = row.TitleBlock;
        titleBlock.Inlines.Clear();

        if (item.Kind is SpotlightItemKind.Calculator or SpotlightItemKind.UnitConversion or SpotlightItemKind.Currency)
        {
            var valRun = new Run(item.Title) { FontWeight = FontWeights.SemiBold };
            valRun.SetResourceReference(TextElement.ForegroundProperty, "TextPrimaryBrush");
            titleBlock.Inlines.Add(valRun);

            if (!string.IsNullOrWhiteSpace(item.Subtitle))
            {
                var sepRun = new Run($"  {item.Subtitle}") { FontSize = 11.5 };
                sepRun.SetResourceReference(TextElement.ForegroundProperty, "TextMutedBrush");
                titleBlock.Inlines.Add(sepRun);
            }
        }
        else
        {
            PopulateHighlightedTitle(titleBlock, item.Title, item.MatchedTitleIndices);
        }

        // Understated right-aligned muted hint (plain text, zero pill clutter)
        if (!string.IsNullOrWhiteSpace(item.BadgeText))
        {
            row.HintBlock.Text = item.BadgeText;
            if (row.HintBlock.Visibility != Visibility.Visible)
                row.HintBlock.Visibility = Visibility.Visible;
        }
        else if (row.HintBlock.Visibility != Visibility.Collapsed)
        {
            row.HintBlock.Text = string.Empty;
            row.HintBlock.Visibility = Visibility.Collapsed;
        }
    }

    private void BindRowIcon(PooledResultRow row, SpotlightResult item, long searchGen)
    {
        if (!string.IsNullOrWhiteSpace(item.AccentHex) && TryParseColor(item.AccentHex, out var swatchColor))
        {
            var swatchBrush = new SolidColorBrush(swatchColor);
            swatchBrush.Freeze();
            row.SwatchBorder.Background = swatchBrush;
            row.SwatchBorder.Visibility = Visibility.Visible;
            row.VectorHost.Visibility = Visibility.Collapsed;
            row.BitmapIcon.Visibility = Visibility.Collapsed;
            row.BitmapIcon.Source = null;
            return;
        }

        row.SwatchBorder.Visibility = Visibility.Collapsed;

        string iconBrushKey = item.Kind is SpotlightItemKind.Calculator or SpotlightItemKind.UnitConversion or SpotlightItemKind.Currency
            ? "AccentBrush"
            : "TextSecondaryBrush";

        if (!string.IsNullOrWhiteSpace(item.IconSourcePath))
        {
            string iconPath = item.IconSourcePath;
            if (_iconCache.TryGet(iconPath, 0, decodePx: 44, out var cached))
            {
                if (cached is not null)
                {
                    row.BitmapIcon.Source = cached;
                    row.BitmapIcon.Visibility = Visibility.Visible;
                    row.VectorHost.Visibility = Visibility.Collapsed;
                    return;
                }
            }
            else
            {
                // Show vector fallback immediately while icon decodes asynchronously off-thread
                SetPooledVectorIcon(row, item.IconGlyph, iconBrushKey);
                row.VectorHost.Visibility = Visibility.Visible;
                row.BitmapIcon.Visibility = Visibility.Collapsed;
                row.BitmapIcon.Source = null;

                _ = _iconCache.GetOrLoadAsync(iconPath, 0, decodePx: 44).ContinueWith(t =>
                {
                    var bmp = t.Status == TaskStatus.RanToCompletion ? t.Result : null;
                    if (bmp is null) return;

                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (!_isOpen || row.IconRequestGen != searchGen || Volatile.Read(ref _searchGeneration) != searchGen)
                            return;
                        row.BitmapIcon.Source = bmp;
                        row.BitmapIcon.Visibility = Visibility.Visible;
                        row.VectorHost.Visibility = Visibility.Collapsed;
                    });
                }, TaskScheduler.Default);
                return;
            }
        }

        SetPooledVectorIcon(row, item.IconGlyph, iconBrushKey);
        row.VectorHost.Visibility = Visibility.Visible;
        row.BitmapIcon.Visibility = Visibility.Collapsed;
        row.BitmapIcon.Source = null;
    }

    private static void SetPooledVectorIcon(PooledResultRow row, string? legacyGlyph, string brushKey)
    {
        string iconKey = CoveIcons.FromLegacyGlyph(legacyGlyph);
        if (string.Equals(row.LastVectorIconKey, iconKey, StringComparison.Ordinal))
        {
            if (!string.Equals(row.LastVectorBrushKey, brushKey, StringComparison.Ordinal) && row.VectorHost.Child is { } existing)
            {
                CoveIcons.SetBrushKey(existing, brushKey);
                row.LastVectorBrushKey = brushKey;
            }
            return;
        }

        row.VectorHost.Child = CoveIcons.Create(iconKey, 15, brushKey);
        row.LastVectorIconKey = iconKey;
        row.LastVectorBrushKey = brushKey;
    }

    private static void PopulateHighlightedTitle(TextBlock tb, string title, int[] matchedIndices)
    {
        if (matchedIndices.Length == 0)
        {
            tb.Text = title;
            tb.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            return;
        }

        // Linear scan over ascending matchedIndices (zero HashSet<int> allocation per row)
        int mi = 0;
        int mLen = matchedIndices.Length;
        int i = 0;
        int tLen = title.Length;

        while (i < tLen)
        {
            while (mi < mLen && matchedIndices[mi] < i) mi++;
            bool isMatch = mi < mLen && matchedIndices[mi] == i;
            int start = i;

            if (isMatch)
            {
                while (i < tLen && mi < mLen && matchedIndices[mi] == i)
                {
                    i++;
                    while (mi < mLen && matchedIndices[mi] < i) mi++;
                }
            }
            else
            {
                int nextMatch = mi < mLen ? Math.Min(tLen, matchedIndices[mi]) : tLen;
                i = nextMatch > start ? nextMatch : tLen;
            }

            var run = new Run(title[start..i]);
            if (isMatch)
            {
                run.FontWeight = FontWeights.SemiBold;
                run.SetResourceReference(TextElement.ForegroundProperty, "AccentBrush");
            }
            else
            {
                run.SetResourceReference(TextElement.ForegroundProperty, "TextPrimaryBrush");
            }
            tb.Inlines.Add(run);
        }
    }

    private void UpdateSelectionAndPreview(bool snapSelection = false)
    {
        if (_results.Count == 0 || _selectedIndex < 0 || _selectedIndex >= _results.Count)
        {
            _selectionPill.Visibility = Visibility.Collapsed;
            SetPreviewVisible(false, null);
            UpdateWindowDimensions(snapWidth: true);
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

        var selected = _results[_selectedIndex];
        bool hasAnyPreview = selected.Preview is not null || selected.LoadPreview is not null;

        // Smart on-demand preview:
        // - If user manually toggled Ctrl+P, honor that override
        // - Otherwise open automatically ONLY for rich visual/text items (colors, images, clipboard clips)
        bool shouldShowPreview = hasAnyPreview &&
            (_manualPreviewOverride ?? (_settingsStore.Current.Spotlight.EnablePreviewPane && selected.AutoOpenPreview));

        UpdateFooterForSelection(selected, hasAnyPreview, shouldShowPreview);
        SetPreviewVisible(shouldShowPreview, selected);
        UpdateWindowDimensions(snapWidth: true);
    }

    private void UpdateFooterForSelection(SpotlightResult selected, bool hasPreview, bool isPreviewOpen)
    {
        _footerStatus.Text = selected.Kind switch
        {
            SpotlightItemKind.File or SpotlightItemKind.Folder => selected.Subtitle,
            SpotlightItemKind.App => selected.Subtitle,
            SpotlightItemKind.Calculator or SpotlightItemKind.UnitConversion or SpotlightItemKind.Currency or SpotlightItemKind.Color => "Enter to copy result",
            _ => $"{_results.Count} result{(_results.Count == 1 ? "" : "s")}"
        };

        string primaryVerb = selected.Kind switch
        {
            SpotlightItemKind.Calculator or SpotlightItemKind.UnitConversion or SpotlightItemKind.Currency or SpotlightItemKind.Color => "Copy",
            SpotlightItemKind.Clipboard or SpotlightItemKind.Snippet => "Paste",
            SpotlightItemKind.Shell => "Run",
            SpotlightItemKind.Process => "Kill",
            _ => "Open"
        };

        bool hasActions = selected.BuildActions is not null;
        var hintSig = (primaryVerb, hasActions, hasPreview, isPreviewOpen);
        if (hintSig == _lastFooterHintSig)
            return;
        _lastFooterHintSig = hintSig;

        int hintCount = 1 + (hasActions ? 1 : 0) + (hasPreview ? 1 : 0);
        var hints = new (string Key, string Label)[hintCount];
        int idx = 0;
        hints[idx++] = ("↵", primaryVerb);
        if (hasActions)
            hints[idx++] = ("Ctrl+K", "Actions");
        if (hasPreview)
            hints[idx++] = ("Ctrl+P", isPreviewOpen ? "Hide" : "Preview");

        var updated = CoveUiChrome.MakeKeycapLegend(hints);
        _footerHints.Children.Clear();
        while (updated.Children.Count > 0)
        {
            var child = updated.Children[0];
            updated.Children.RemoveAt(0);
            _footerHints.Children.Add(child);
        }
    }

    private void SetPreviewVisible(bool visible, SpotlightResult? selected)
    {
        bool wasPreviewOpen = _isPreviewOpen;
        _isPreviewOpen = visible && selected is not null;
        CancelPreviewLoad();
        long pGen = Interlocked.Increment(ref _previewGeneration);

        if (!_isPreviewOpen || selected is null)
        {
            _previewColumn.Width = new GridLength(0);
            _previewDivider.Visibility = Visibility.Collapsed;
            _previewScroller.Visibility = Visibility.Collapsed;
            _previewContent.Children.Clear();
            return;
        }

        _previewColumn.Width = new GridLength(PreviewPaneWidth);
        _previewDivider.Visibility = Visibility.Visible;
        _previewScroller.Visibility = Visibility.Visible;

        if (!wasPreviewOpen)
        {
            // GPU-only content reveal (zero 120Hz Window.Width/Left SetWindowPos storm)
            _previewRevealSpring.SnapTo(0);
            _previewScroller.Opacity = 0;
            _previewRevealTransform.X = 10;
            _springHost.Animate(_previewRevealSpring, 1.0, p =>
            {
                double clamped = Math.Clamp(p, 0, 1);
                _previewScroller.Opacity = clamped;
                _previewRevealTransform.X = 10.0 * (1.0 - clamped);
            }, SpringConfig.FlyoutOpen);
        }

        if (selected.Preview is { } instantPreview)
        {
            RenderPreviewPane(instantPreview);
            return;
        }

        if (selected.LoadPreview is { } loader)
        {
            // Render clean title skeleton immediately while file/image loads off-thread after 70ms debounce
            RenderPreviewPane(new SpotlightPreview(selected.Title, selected.Subtitle));

            var pCts = new CancellationTokenSource();
            _previewCts = pCts;
            var ct = pCts.Token;

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(70, ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested || Volatile.Read(ref _previewGeneration) != pGen)
                        return;

                    SpotlightPreview? loaded = null;
                    try { loaded = loader(); } catch { }
                    if (loaded is null || ct.IsCancellationRequested || Volatile.Read(ref _previewGeneration) != pGen)
                        return;

                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (!_isOpen || !_isPreviewOpen || Volatile.Read(ref _previewGeneration) != pGen)
                            return;
                        RenderPreviewPane(loaded);
                    });
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
                finally
                {
                    pCts.Dispose();
                }
            });
        }
    }

    private void UpdateWindowDimensions(bool snapWidth)
    {
        double targetHeight;
        if (_results.Count > 0)
        {
            int visibleRows = Math.Min(_results.Count, MaxVisibleRows);
            double listHeight = (visibleRows * RowHeight) + ResultsVerticalPadding;
            targetHeight = SearchBarHeight + 1 + listHeight + 1 + FooterHeight + WindowBorderAllowance;

            if (_isPreviewOpen)
                targetHeight = Math.Max(targetHeight, 290);

            if (_isActionPanelOpen)
            {
                double minActionH = SearchBarHeight + 1 + Math.Max(140, (_activeActions.Count * 32) + 28) + 1 + FooterHeight + WindowBorderAllowance;
                targetHeight = Math.Max(targetHeight, minActionH);
            }
        }
        else if (_bodyGrid.Visibility == Visibility.Visible)
        {
            targetHeight = SearchBarHeight + 1 + 52 + WindowBorderAllowance;
        }
        else
        {
            targetHeight = SearchBarHeight + WindowBorderAllowance;
        }

        double maxHeight = SearchBarHeight + 1 + (MaxVisibleRows * RowHeight) + ResultsVerticalPadding + 1 + FooterHeight + WindowBorderAllowance;
        double clampedHeight = Math.Clamp(targetHeight, SearchBarHeight + WindowBorderAllowance, maxHeight);
        if (Math.Abs(Height - clampedHeight) >= 0.5)
            Height = clampedHeight;

        // Single-shot centered width change avoids 120Hz Window.Width/Left SetWindowPos & DWM Acrylic reallocation storms
        double targetWidth = _isPreviewOpen ? ExpandedWidth : CompactWidth;
        if (Math.Abs(Width - targetWidth) >= 0.5)
        {
            double centerX = Left + (Width / 2.0);
            Width = targetWidth;
            Left = centerX - (targetWidth / 2.0);
        }
        _ = snapWidth;
    }

    private void EnsureSelectedRowVisible()
    {
        if (_results.Count == 0) return;

        double rowTop = _selectedIndex * RowHeight;
        double rowBottom = rowTop + RowHeight + ResultsVerticalPadding;
        double viewTop = _resultsScroller.VerticalOffset;
        double viewHeight = _resultsScroller.ViewportHeight > 0
            ? _resultsScroller.ViewportHeight
            : (MaxVisibleRows * RowHeight) + ResultsVerticalPadding;
        double viewBottom = viewTop + viewHeight;

        if (rowTop < viewTop)
            _resultsScroller.ScrollToVerticalOffset(rowTop);
        else if (rowBottom > viewBottom)
            _resultsScroller.ScrollToVerticalOffset(Math.Max(0, rowBottom - viewHeight));
    }

    private void RenderPreviewPane(SpotlightPreview preview)
    {
        _previewContent.Children.Clear();

        if (!string.IsNullOrWhiteSpace(preview.ColorHex) && TryParseColor(preview.ColorHex, out var swatch))
        {
            var swatchBrush = new SolidColorBrush(swatch);
            swatchBrush.Freeze();
            var swatchBox = new Border
            {
                Height = 76,
                CornerRadius = new CornerRadius(8),
                Background = swatchBrush,
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 0, 10)
            };
            swatchBox.SetResourceReference(Border.BorderBrushProperty, "SpecularRimBrush");
            _previewContent.Children.Add(swatchBox);
        }

        if (preview.ImageBytes is { Length: > 0 })
        {
            var bmp = BitmapHelper.FromBytes(preview.ImageBytes, decodePixelWidth: 380);
            if (bmp is not null)
            {
                var img = new Image
                {
                    Source = bmp,
                    MaxHeight = 148,
                    Stretch = Stretch.Uniform
                };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                var imgFrame = new Border
                {
                    CornerRadius = new CornerRadius(6),
                    Margin = new Thickness(0, 0, 0, 12),
                    Child = img
                };
                CoveUiChrome.AttachRoundedClip(imgFrame, 6);
                _previewContent.Children.Add(imgFrame);
            }
        }

        var title = new TextBlock
        {
            Text = preview.Title,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        title.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        _previewContent.Children.Add(title);

        if (!string.IsNullOrWhiteSpace(preview.Subtitle))
        {
            var sub = new TextBlock
            {
                Text = preview.Subtitle,
                FontSize = 11,
                Margin = new Thickness(0, 2, 0, 8),
                TextWrapping = TextWrapping.Wrap
            };
            sub.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            _previewContent.Children.Add(sub);
        }

        if (!string.IsNullOrWhiteSpace(preview.BodyText))
        {
            var body = new TextBlock
            {
                Text = preview.BodyText.Length > 650 ? preview.BodyText[..650] + "…" : preview.BodyText,
                FontSize = 11.5,
                LineHeight = 17,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 10)
            };
            body.SetResourceReference(TextBlock.FontFamilyProperty, "FontMono");
            body.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            _previewContent.Children.Add(body);
        }

        if (preview.Metadata is { Count: > 0 })
        {
            var div = new Border { Height = 1, Margin = new Thickness(0, 2, 0, 8) };
            div.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
            _previewContent.Children.Add(div);

            foreach (var kv in preview.Metadata)
            {
                var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(76) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var k = new TextBlock { Text = kv.Key, FontSize = 10.5 };
                k.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

                var v = new TextBlock
                {
                    Text = kv.Value,
                    FontSize = 10.5,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    ToolTip = kv.Value
                };
                v.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
                Typography.SetNumeralAlignment(v, FontNumeralAlignment.Tabular);
                Grid.SetColumn(v, 1);

                row.Children.Add(k);
                row.Children.Add(v);
                _previewContent.Children.Add(row);
            }
        }
    }

    private void OnSpotlightKeyDown(object sender, KeyEventArgs e)
    {
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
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

        // Ctrl+K or Tab toggles Raycast-style Action Panel
        if ((ctrl && e.Key == Key.K) || e.Key == Key.Tab)
        {
            e.Handled = true;
            if (_isActionPanelOpen) CloseActionPanel();
            else OpenActionPanel();
            return;
        }

        // Ctrl+P toggles on-demand Preview Pane
        if (ctrl && e.Key == Key.P && _results.Count > 0)
        {
            e.Handled = true;
            _manualPreviewOverride = !_isPreviewOpen;
            UpdateSelectionAndPreview(snapSelection: true);
            return;
        }

        // Ctrl+C copies highlighted result's QuickCopyText when no text is selected in the input box
        if (ctrl && e.Key == Key.C && _queryBox.SelectionLength == 0 && _selectedIndex >= 0 && _selectedIndex < _results.Count)
        {
            string? copyVal = _results[_selectedIndex].QuickCopyText;
            if (!string.IsNullOrWhiteSpace(copyVal))
            {
                e.Handled = true;
                _clipboard.CopyText(copyVal);
                _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE8C8", "Copied to clipboard", DurationMs: 900));
                return;
            }
        }

        // Ctrl+1..9 instant jump-and-execute (avoids Alt+1..9 workspace bindings)
        if (ctrl && !shift && e.Key is >= Key.D1 and <= Key.D9)
        {
            int idx = e.Key - Key.D1;
            if (idx < _results.Count)
            {
                e.Handled = true;
                _selectedIndex = idx;
                ExecuteSelected(shiftModifier: false);
                return;
            }
        }

        if (_isActionPanelOpen)
        {
            if (e.Key == Key.Down && _activeActions.Count > 0)
            {
                e.Handled = true;
                _selectedActionIndex = (_selectedActionIndex + 1) % _activeActions.Count;
                HighlightActionRow();
            }
            else if (e.Key == Key.Up && _activeActions.Count > 0)
            {
                e.Handled = true;
                _selectedActionIndex = (_selectedActionIndex - 1 + _activeActions.Count) % _activeActions.Count;
                HighlightActionRow();
            }
            else if (e.Key == Key.Enter && _selectedActionIndex >= 0 && _selectedActionIndex < _activeActions.Count)
            {
                e.Handled = true;
                var action = _activeActions[_selectedActionIndex];
                if (action.Id != "forget")
                    RecordCurrentFrecency();
                HideSmoothly();
                action.Execute();
            }
            return;
        }

        if (e.Key == Key.Down && _results.Count > 0)
        {
            e.Handled = true;
            _selectedIndex = (_selectedIndex + 1) % _results.Count;
            UpdateSelectionAndPreview();
        }
        else if (e.Key == Key.Up && _results.Count > 0)
        {
            e.Handled = true;
            _selectedIndex = (_selectedIndex - 1 + _results.Count) % _results.Count;
            UpdateSelectionAndPreview();
        }
        else if (e.Key == Key.PageDown && _results.Count > 0)
        {
            e.Handled = true;
            _selectedIndex = Math.Min(_results.Count - 1, _selectedIndex + MaxVisibleRows - 1);
            UpdateSelectionAndPreview();
        }
        else if (e.Key == Key.PageUp && _results.Count > 0)
        {
            e.Handled = true;
            _selectedIndex = Math.Max(0, _selectedIndex - (MaxVisibleRows - 1));
            UpdateSelectionAndPreview();
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            string liveQuery = _queryBox.Text ?? string.Empty;
            if (!string.Equals(liveQuery, _appliedQuery, StringComparison.Ordinal))
            {
                // Safety net: never execute a result from a mismatched query
                var fresh = _coordinator.SearchInstant(liveQuery);
                _appliedQuery = liveQuery;
                ApplyResults(fresh, preserveSelectionId: null, pendingStatusText: null);
            }
            if (_results.Count > 0)
                ExecuteSelected(shiftModifier: shift);
        }
    }

    private void ExecuteSelected(bool shiftModifier)
    {
        if (_selectedIndex < 0 || _selectedIndex >= _results.Count) return;
        var item = _results[_selectedIndex];
        RecordCurrentFrecency();

        Action toRun = item.ExecutePrimary;
        if (shiftModifier && item.BuildActions is not null)
        {
            var actions = item.BuildActions();
            var shiftAct = actions.FirstOrDefault(a => string.Equals(a.ShortcutHint, "Shift+Enter", StringComparison.OrdinalIgnoreCase));
            if (shiftAct is not null)
                toRun = shiftAct.Execute;
        }

        HideSmoothly();
        toRun();
    }

    private void RecordCurrentFrecency()
    {
        if (_selectedIndex >= 0 && _selectedIndex < _results.Count && _settingsStore.Current.Spotlight.EnableFrecency)
        {
            var item = _results[_selectedIndex];
            if (item.Kind != SpotlightItemKind.WebSearch)
                _coordinator.Frecency.RecordUse(item.Id, _queryBox.Text);
        }
    }

    private void OpenActionPanel()
    {
        if (_selectedIndex < 0 || _selectedIndex >= _results.Count) return;
        var item = _results[_selectedIndex];
        if (item.BuildActions is null) return;

        var actions = item.BuildActions();
        if (actions.Count == 0) return;

        _activeActions = actions;
        _selectedActionIndex = 0;
        _isActionPanelOpen = true;
        _actionListPanel.Children.Clear();

        for (int i = 0; i < actions.Count; i++)
        {
            int idx = i;
            var act = actions[i];
            var g = new Grid { Margin = new Thickness(4, 2, 4, 2) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var ico = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Child = CoveIcons.Create(CoveIcons.FromLegacyGlyph(act.IconGlyph), 12.5, act.IsDanger ? "StateDangerBrush" : "TextSecondaryBrush")
            };

            var lbl = new TextBlock { Text = act.Label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            lbl.SetResourceReference(TextBlock.ForegroundProperty, act.IsDanger ? "StateDangerBrush" : "TextPrimaryBrush");
            Grid.SetColumn(lbl, 1);

            g.Children.Add(ico);
            g.Children.Add(lbl);

            if (!string.IsNullOrWhiteSpace(act.ShortcutHint))
            {
                var hint = new TextBlock { Text = act.ShortcutHint, FontSize = 10.5, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                hint.SetResourceReference(TextBlock.FontFamilyProperty, "FontMono");
                hint.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
                Grid.SetColumn(hint, 2);
                g.Children.Add(hint);
            }

            var b = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(6, 6, 6, 6),
                Cursor = Cursors.Hand,
                Child = g
            };
            b.MouseEnter += (_, _) => { _selectedActionIndex = idx; HighlightActionRow(); };
            b.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                if (act.Id != "forget")
                    RecordCurrentFrecency();
                HideSmoothly();
                act.Execute();
            };
            _actionListPanel.Children.Add(b);
        }

        HighlightActionRow();
        UpdateWindowDimensions(snapWidth: false);
        _actionPanelOverlay.Visibility = Visibility.Visible;
        _actionPanelSpring.SnapTo(0);
        _springHost.Animate(_actionPanelSpring, 1.0, p =>
        {
            _actionPanelOverlay.Opacity = Math.Clamp(p, 0, 1);
            _actionPanelTransform.Y = 8.0 * (1.0 - p);
        }, SpringConfig.FlyoutOpen);
    }

    private void CloseActionPanel()
    {
        _isActionPanelOpen = false;
        _actionPanelOverlay.Visibility = Visibility.Collapsed;
        UpdateWindowDimensions(snapWidth: false);
    }

    private void HighlightActionRow()
    {
        for (int i = 0; i < _actionListPanel.Children.Count; i++)
        {
            if (_actionListPanel.Children[i] is Border row)
            {
                if (i == _selectedActionIndex) row.SetResourceReference(Border.BackgroundProperty, "AccentSoftFill");
                else row.Background = Brushes.Transparent;
            }
        }
    }

    private static bool TryParseColor(string hex, out Color color)
    {
        try
        {
            color = (Color)ColorConverter.ConvertFromString(hex);
            return true;
        }
        catch
        {
            color = Colors.Transparent;
            return false;
        }
    }

    private readonly EventHandler<ShellSettings> _settingsChangedHandler;
    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _settingsStore.SettingsChanged -= _settingsChangedHandler;
        _hideFailsafeTimer.Stop();
        CancelAsyncSearch();
        CancelPreviewLoad();
        _hwndSource?.RemoveHook(WndProc);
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

    private sealed class PooledResultRow(
        Border container,
        Border swatchBorder,
        Border vectorHost,
        Image bitmapIcon,
        TextBlock titleBlock,
        TextBlock hintBlock)
    {
        public Border Container { get; } = container;
        public Border SwatchBorder { get; } = swatchBorder;
        public Border VectorHost { get; } = vectorHost;
        public Image BitmapIcon { get; } = bitmapIcon;
        public TextBlock TitleBlock { get; } = titleBlock;
        public TextBlock HintBlock { get; } = hintBlock;
        public int BoundIndex = -1;
        public long IconRequestGen;
        public string? LastVectorIconKey;
        public string? LastVectorBrushKey;
    }
}
