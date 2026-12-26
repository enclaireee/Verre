using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.Core.Physics;
using Cove.Core.Workspaces;
using Cove.DesignSystem.Controls;
using Cove.DesignSystem.Motion;

namespace Cove.Modules.AltTab;

/// <summary>
/// Cove Indirect Glass Alt+Tab &amp; Alt+` window switcher powered by hardware-accelerated Acrylic glass,
/// concentric 120Hz gliding selection halo, spring-synced live DwmRegisterThumbnail previews with
/// automatic fallback visuals, real-time horizontal scroll indicator, and cached icons.
/// </summary>
public sealed class AltTabSwitcherWindow : AcrylicGlassWindow, IDisposable
{
    // Exact 4px-grid concentric geometry
    private const double CardWidth = 228;
    private const double CardHeight = 172;
    private const double CardGap = 12;
    private const double CardOuterPadding = 8;
    private const double PreviewWidth = 212;   // CardWidth - 16 (exact 16:9 with 119px height)
    private const double PreviewHeight = 119;
    private const double HaloExpansion = 2;    // Halo CornerRadius 8 = Card CornerRadius 6 + 2px
    private const double CanvasPadX = 6;
    private const double CanvasPadY = 4;
    private const double CanvasHeight = CardHeight + (CanvasPadY * 2);

    // Chrome heights (summed strictly to prevent vertical clipping)
    private const double HeaderHeight = 40;
    private const double DividerHeight = 1;
    private const double StripPadTop = 12;
    private const double StripPadBottom = 10;
    private const double StripPadX = 12;
    private const double ScrollBarRowHeight = 10; // 6px top gap + 4px pill track
    private const double FooterHeight = 34;
    private const double WindowBorderTotal = 2;   // 1px top + 1px bottom SpecularRimBrush
    private const double MinWindowWidth = 560;    // Always fits full keycap legend without clipping

    private readonly IWorkspaceService _workspaces;
    private readonly IWindowEffectsService _effects;
    private readonly IBitmapIconCache _iconCache;
    private readonly ISettingsStore _settingsStore;
    private readonly IGlobalInputService _input;

    private readonly HashSet<nint> _closingHandles = new();

    private readonly SpringHost _springHost = new();
    private readonly DampedSpring _presenceSpring = new(0, SpringConfig.SwitcherOpen);
    private readonly DampedSpring _haloXSpring = new(0, SpringConfig.SelectionGlide);
    private readonly DampedSpring _scrollXSpring = new(0, SpringConfig.SelectionGlide);

    private readonly Border _scopePill;
    private readonly Border _scopeIconHost;
    private readonly TextBlock _scopePillText;
    private readonly TextBlock _countText;
    private readonly Border _filterPill;
    private readonly TextBlock _filterQueryText;
    private readonly Image _selectedIconImage;
    private readonly TextBlock _selectedTitleText;
    private readonly Border _selectedMetaPill;
    private readonly TextBlock _selectedMetaText;
    private readonly TextBlock _emptyPrimaryText;
    private readonly TextBlock _emptySubText;

    private readonly ScrollViewer _scroller;
    private readonly Canvas _cardsCanvas;
    private readonly Border _selectionHalo;
    private readonly TranslateTransform _haloTranslate = new(0, 0);
    private readonly Border _scrollTrack;
    private readonly Border _scrollThumb;
    private readonly TranslateTransform _scrollThumbTranslate = new(0, 0);
    private readonly StackPanel _emptyState;

    private readonly List<CardSlot> _cards = new();
    private readonly List<DwmThumbBinding> _activeThumbs = new();

    private IReadOnlyList<WorkspaceWindowInfo> _windows = Array.Empty<WorkspaceWindowInfo>();
    private int _selectedIndex;
    private int _renderGen;
    private bool _showAllWorkspaces;
    private string? _sameAppFilterExe;
    private string _filterQuery = string.Empty;
    private bool _isOpen;
    private bool _prewarmed;
    private double _currentPresence01;
    private Point _lastMousePos = new(-1, -1);
    private bool _mouseMovedSinceOpen;
    private bool _hasOverflowScroll;
    private double _lastThumbWidth = -1;
    private double _lastThumbOffset = -1;

    public AltTabSwitcherWindow(
        IWorkspaceService workspaces,
        IWindowEffectsService effects,
        IBitmapIconCache iconCache,
        ISettingsStore settingsStore,
        IGlobalInputService input)
    {
        _workspaces = workspaces;
        _effects = effects;
        _iconCache = iconCache;
        _settingsStore = settingsStore;
        _input = input;

        ApplyNoActivateStyle = true;
        DarkAcrylicAlpha = 232;
        LightAcrylicAlpha = 242;
        DarkVeilAlpha = 112;
        LightVeilAlpha = 96;
        GlassCornerRadius = new CornerRadius(8);
        Opacity = 0;

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(HeaderHeight) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(DividerHeight) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(DividerHeight) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(FooterHeight) });

        // -----------------------------------------------------------------
        // 1. Structured Header Bar: Interactive Scope Pill (left) + Active Selection Inspector (right)
        // -----------------------------------------------------------------
        var header = new Grid { Margin = new Thickness(14, 0, 14, 0) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var scopeInner = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        _scopeIconHost = new Border
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
            Child = CoveIcons.Create(CoveIcons.Layers, 12, "TextSecondaryBrush", strokeThickness: 1.7)
        };

        _scopePillText = new TextBlock
        {
            Text = "Workspace 1",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        _scopePillText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _scopePillText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        _countText = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeights.Medium,
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.72
        };
        _countText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _countText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Typography.SetNumeralAlignment(_countText, FontNumeralAlignment.Tabular);

        scopeInner.Children.Add(_scopeIconHost);
        scopeInner.Children.Add(_scopePillText);
        scopeInner.Children.Add(_countText);

        _scopePill = new Border
        {
            Height = 24,
            Padding = new Thickness(8, 0, 9, 0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand,
            ToolTip = "Toggle workspace scope (Space)",
            SnapsToDevicePixels = true,
            Child = scopeInner
        };
        _scopePill.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");
        _scopePill.SetResourceReference(Border.BorderBrushProperty, "DividerBrush");
        _scopePill.MouseEnter += (_, _) => _scopePill.SetResourceReference(Border.BackgroundProperty, "HoverPillFill");
        _scopePill.MouseLeave += (_, _) => _scopePill.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");
        _scopePill.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (!_isOpen) return;
            _sameAppFilterExe = null;
            _showAllWorkspaces = !_showAllWorkspaces;
            RebuildCards(preserveHandle: SelectedWindow?.Handle ?? 0);
        };
        var leftHeaderStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        leftHeaderStack.Children.Add(_scopePill);

        _filterQueryText = new TextBlock
        {
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 140,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _filterQueryText.SetResourceReference(TextBlock.FontFamilyProperty, "FontMono");
        _filterQueryText.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");

        var filterClearIcon = CoveIcons.Create(CoveIcons.Close, 9.5, "AccentBrush", strokeThickness: 1.8);
        var filterClearBtn = new Border
        {
            Width = 16,
            Height = 16,
            Margin = new Thickness(5, 0, 0, 0),
            CornerRadius = new CornerRadius(4),
            Cursor = Cursors.Hand,
            ToolTip = "Clear filter (Backspace)",
            Child = filterClearIcon
        };
        filterClearBtn.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (!_isOpen || _filterQuery.Length == 0) return;
            _filterQuery = string.Empty;
            RebuildCards(preserveHandle: SelectedWindow?.Handle ?? 0);
        };

        var filterInner = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        var filterSearchIcon = CoveIcons.Create(CoveIcons.Search, 11, "AccentBrush", strokeThickness: 1.75);
        if (filterSearchIcon is FrameworkElement fse)
        {
            fse.Margin = new Thickness(0, 0, 5, 0);
            fse.VerticalAlignment = VerticalAlignment.Center;
        }
        filterInner.Children.Add(filterSearchIcon);
        filterInner.Children.Add(_filterQueryText);
        filterInner.Children.Add(filterClearBtn);

        _filterPill = new Border
        {
            Height = 24,
            Margin = new Thickness(6, 0, 0, 0),
            Padding = new Thickness(7, 0, 5, 0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            SnapsToDevicePixels = true,
            Child = filterInner
        };
        _filterPill.SetResourceReference(Border.BackgroundProperty, "AccentSoftFill");
        _filterPill.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
        leftHeaderStack.Children.Add(_filterPill);

        header.Children.Add(leftHeaderStack);

        var selectedInfoGrid = new Grid
        {
            Margin = new Thickness(16, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        selectedInfoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        selectedInfoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        selectedInfoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _selectedIconImage = new Image
        {
            Width = 15,
            Height = 15,
            Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        RenderOptions.SetBitmapScalingMode(_selectedIconImage, BitmapScalingMode.HighQuality);
        selectedInfoGrid.Children.Add(_selectedIconImage);

        _selectedTitleText = new TextBlock
        {
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _selectedTitleText.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
        _selectedTitleText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        Grid.SetColumn(_selectedTitleText, 1);
        selectedInfoGrid.Children.Add(_selectedTitleText);

        _selectedMetaText = new TextBlock
        {
            FontSize = 10.5,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center
        };
        _selectedMetaText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _selectedMetaText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        Typography.SetNumeralAlignment(_selectedMetaText, FontNumeralAlignment.Tabular);

        _selectedMetaPill = new Border
        {
            Margin = new Thickness(8, 0, 0, 0),
            Padding = new Thickness(6, 1.5, 6, 1.5),
            CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Child = _selectedMetaText
        };
        _selectedMetaPill.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");
        Grid.SetColumn(_selectedMetaPill, 2);
        selectedInfoGrid.Children.Add(_selectedMetaPill);

        Grid.SetColumn(selectedInfoGrid, 1);
        header.Children.Add(selectedInfoGrid);
        root.Children.Add(header);

        // Top hairline divider
        var topDivider = new Border { Height = DividerHeight, SnapsToDevicePixels = true };
        topDivider.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
        Grid.SetRow(topDivider, 1);
        root.Children.Add(topDivider);

        // -----------------------------------------------------------------
        // 2. Horizontal Card Strip + Concentric 120Hz Gliding Selection Halo + Scroll Indicator
        // -----------------------------------------------------------------
        _cardsCanvas = new Canvas
        {
            Height = CanvasHeight,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        _selectionHalo = new Border
        {
            Width = CardWidth + (HaloExpansion * 2),
            Height = CardHeight + (HaloExpansion * 2),
            CornerRadius = new CornerRadius(8), // Concentric with Card CornerRadius(6) + 2px
            BorderThickness = new Thickness(1.5),
            IsHitTestVisible = false,
            SnapsToDevicePixels = true,
            Opacity = 0,
            RenderTransform = _haloTranslate
        };
        _selectionHalo.SetResourceReference(Border.BackgroundProperty, "AccentSoftFill");
        _selectionHalo.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
        Canvas.SetLeft(_selectionHalo, 0);
        Canvas.SetTop(_selectionHalo, CanvasPadY - HaloExpansion);
        Panel.SetZIndex(_selectionHalo, 0);
        _cardsCanvas.Children.Add(_selectionHalo);

        _scroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _cardsCanvas,
            CanContentScroll = false,
            PanningMode = PanningMode.HorizontalOnly
        };
        _scroller.ScrollChanged += (_, _) =>
        {
            UpdateScrollIndicator();
            UpdateAllDwmThumbnailRects();
        };

        // Sleek 4px horizontal scroll progress bar (immune to DWM z-order, hidden when all cards fit)
        _scrollThumb = new Border
        {
            Height = 4,
            CornerRadius = new CornerRadius(2),
            HorizontalAlignment = HorizontalAlignment.Left,
            SnapsToDevicePixels = true,
            RenderTransform = _scrollThumbTranslate
        };
        _scrollThumb.SetResourceReference(Border.BackgroundProperty, "ScrollThumbBrush");

        _scrollTrack = new Border
        {
            Height = 4,
            CornerRadius = new CornerRadius(2),
            Margin = new Thickness(6, 6, 6, 0),
            Visibility = Visibility.Collapsed,
            SnapsToDevicePixels = true,
            Child = _scrollThumb
        };
        _scrollTrack.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");

        // Clean empty state
        _emptyState = new StackPanel
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        var emptyIcon = CoveIcons.Create(CoveIcons.Layers, 24, "TextMutedBrush", strokeThickness: 1.5);
        if (emptyIcon is FrameworkElement fe)
        {
            fe.Margin = new Thickness(0, 0, 0, 8);
            fe.Opacity = 0.65;
        }
        _emptyPrimaryText = new TextBlock
        {
            Text = "No open windows in this workspace",
            FontSize = 13,
            FontWeight = FontWeights.Medium,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        _emptyPrimaryText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _emptyPrimaryText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

        _emptySubText = new TextBlock
        {
            Text = "Press Space to view windows across all workspaces",
            FontSize = 11.5,
            Margin = new Thickness(0, 3, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        _emptySubText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _emptySubText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        _emptyState.Children.Add(emptyIcon);
        _emptyState.Children.Add(_emptyPrimaryText);
        _emptyState.Children.Add(_emptySubText);

        var stripHost = new Grid { Margin = new Thickness(StripPadX, StripPadTop, StripPadX, StripPadBottom) };
        stripHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        stripHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        stripHost.Children.Add(_scroller);
        stripHost.Children.Add(_emptyState);
        Grid.SetRow(_scrollTrack, 1);
        stripHost.Children.Add(_scrollTrack);

        Grid.SetRow(stripHost, 2);
        root.Children.Add(stripHost);

        // Bottom hairline divider
        var bottomDivider = new Border { Height = DividerHeight, SnapsToDevicePixels = true };
        bottomDivider.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
        Grid.SetRow(bottomDivider, 3);
        root.Children.Add(bottomDivider);

        // -----------------------------------------------------------------
        // 3. Footer Keycap Legend Bar (consistent with Spotlight & Clipboard)
        // -----------------------------------------------------------------
        var footerLegend = CoveUiChrome.MakeKeycapLegend(
            ("Type", "Filter"),
            ("1–9", "Jump"),
            ("Del", "Close"),
            ("Space", "Scope"),
            ("Shift+1–9", "Move WS"),
            ("Esc", "Cancel"));
        footerLegend.HorizontalAlignment = HorizontalAlignment.Center;
        footerLegend.VerticalAlignment = VerticalAlignment.Center;

        var footerBar = new Grid { Margin = new Thickness(14, 0, 14, 0) };
        footerBar.Children.Add(footerLegend);
        Grid.SetRow(footerBar, 4);
        root.Children.Add(footerBar);

        SetGlassContent(root, new Thickness(0));

        PreviewMouseMove += (_, e) =>
        {
            Point pos = e.GetPosition(this);
            if (_lastMousePos.X >= 0 &&
                (Math.Abs(pos.X - _lastMousePos.X) > 2 || Math.Abs(pos.Y - _lastMousePos.Y) > 2))
            {
                _mouseMovedSinceOpen = true;
            }
            _lastMousePos = pos;
        };

        PreviewMouseWheel += (_, e) =>
        {
            if (!_isOpen || _windows.Count <= 1) return;
            e.Handled = true;
            StepSelection(e.Delta < 0 ? 1 : -1);
        };

        _input.SwitcherInput += OnSwitcherInput;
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
        Width = 640;
        Height = ComputeWindowHeight(hasOverflow: false);
        Opacity = 0;
        Show();
        Hide();
    }

    private void OnSwitcherInput(object? sender, SwitcherKeyEventArgs e)
    {
        Dispatcher.BeginInvoke(() => HandleSwitcherAction(e));
    }

    private void HandleSwitcherAction(SwitcherKeyEventArgs e)
    {
        switch (e.Action)
        {
            case SwitcherAction.Next:
            case SwitcherAction.Previous:
                if (!_isOpen)
                {
                    _showAllWorkspaces = !_settingsStore.Current.AltTab.CurrentWorkspaceOnlyDefault;
                    _sameAppFilterExe = null;
                    OpenSwitcher(stepDelta: e.Action == SwitcherAction.Next ? 1 : -1);
                }
                else
                {
                    StepSelection(e.Action == SwitcherAction.Next ? 1 : -1);
                }
                break;

            case SwitcherAction.SameAppNext:
            case SwitcherAction.SameAppPrevious:
                if (!_isOpen)
                {
                    _showAllWorkspaces = false;
                    var current = _workspaces.GetSwitcherWindows(allWorkspaces: false).FirstOrDefault(w => w.IsFocused);
                    _sameAppFilterExe = current?.ExecutablePath;
                    OpenSwitcher(stepDelta: e.Action == SwitcherAction.SameAppNext ? 1 : -1);
                }
                else
                {
                    StepSelection(e.Action == SwitcherAction.SameAppNext ? 1 : -1);
                }
                break;

            case SwitcherAction.ToggleScope:
                if (!_isOpen) return;
                if (e.WorkspaceNumber == 0 && _filterQuery.Length > 0)
                {
                    if (_filterQuery.Length < 32 && !_filterQuery.EndsWith(' '))
                    {
                        _filterQuery += ' ';
                        RebuildCards(preserveHandle: 0, keepIndex: 0);
                    }
                    return;
                }
                _sameAppFilterExe = null;
                _showAllWorkspaces = !_showAllWorkspaces;
                RebuildCards(preserveHandle: SelectedWindow?.Handle ?? 0);
                break;

            case SwitcherAction.CloseSelected:
                if (!_isOpen || SelectedWindow is not { } toClose) return;
                CloseWindowAndRebuild(toClose.Handle, keepIndex: _selectedIndex);
                break;

            case SwitcherAction.MinimizeSelected:
                if (!_isOpen || SelectedWindow is not { } toMin) return;
                _workspaces.MinimizeWindow(toMin.Handle);
                RebuildCards(preserveHandle: toMin.Handle);
                break;

            case SwitcherAction.MoveToWorkspace:
                if (!_isOpen || SelectedWindow is not { } toMove) return;
                _workspaces.MoveWindowToWorkspace(toMove.Handle, e.WorkspaceNumber, follow: false);
                RebuildCards(preserveHandle: 0, keepIndex: _selectedIndex);
                break;

            case SwitcherAction.JumpToIndex:
                if (!_isOpen) return;
                int targetIdx = e.WorkspaceNumber - 1;
                if (targetIdx >= 0 && targetIdx < _windows.Count)
                {
                    _selectedIndex = targetIdx;
                    _input.IsSwitcherSessionActive = false;
                    CommitAndClose();
                }
                break;

            case SwitcherAction.FilterAppendChar:
                if (!_isOpen || e.TypedChar == '\0' || _filterQuery.Length >= 32) return;
                _filterQuery += e.TypedChar;
                RebuildCards(preserveHandle: 0, keepIndex: 0);
                break;

            case SwitcherAction.FilterBackspace:
                if (!_isOpen || _filterQuery.Length == 0) return;
                _filterQuery = _filterQuery[..^1];
                RebuildCards(preserveHandle: SelectedWindow?.Handle ?? 0, keepIndex: 0);
                break;

            case SwitcherAction.FilterClear:
                if (!_isOpen || _filterQuery.Length == 0) return;
                _filterQuery = string.Empty;
                RebuildCards(preserveHandle: SelectedWindow?.Handle ?? 0, keepIndex: 0);
                break;

            case SwitcherAction.Commit:
                CommitAndClose();
                break;

            case SwitcherAction.Cancel:
                CloseWithoutSwitching();
                break;
        }
    }

    private void CloseWindowAndRebuild(nint handle, int keepIndex)
    {
        _closingHandles.Add(handle);
        _workspaces.CloseWindow(handle);
        RebuildCards(preserveHandle: 0, keepIndex: keepIndex);
    }

    private WorkspaceWindowInfo? SelectedWindow =>
        _selectedIndex >= 0 && _selectedIndex < _windows.Count ? _windows[_selectedIndex] : null;

    private IReadOnlyList<WorkspaceWindowInfo> QueryFilteredWindows(bool allWorkspaces, string? sameAppExe)
    {
        var raw = _workspaces.GetSwitcherWindows(allWorkspaces, sameAppExe);
        IReadOnlyList<WorkspaceWindowInfo> baseList = raw;
        if (_closingHandles.Count > 0)
        {
            var remaining = new List<WorkspaceWindowInfo>(raw.Count);
            foreach (var w in raw)
            {
                if (!_closingHandles.Contains(w.Handle))
                    remaining.Add(w);
            }
            baseList = remaining;
        }

        return AltTabFilterEngine.Filter(baseList, _filterQuery);
    }

    private void OpenSwitcher(int stepDelta)
    {
        _isOpen = true;
        _filterQuery = string.Empty;
        _mouseMovedSinceOpen = false;
        _lastMousePos = new Point(-1, -1);
        _currentPresence01 = 0;
        _closingHandles.Clear();

        RefreshAcrylicBackdrop();

        _windows = QueryFilteredWindows(_showAllWorkspaces, _sameAppFilterExe);
        if (_windows.Count == 0 && !_showAllWorkspaces)
        {
            _showAllWorkspaces = true;
            _sameAppFilterExe = null;
            _windows = QueryFilteredWindows(allWorkspaces: true, sameAppExe: null);
        }

        _selectedIndex = _windows.Count > 1
            ? (stepDelta > 0 ? 1 : _windows.Count - 1)
            : 0;

        RenderCardsAndResize();

        Opacity = 0;
        Show();
        UpdateLayout();

        // Snap selection & scroll AFTER UpdateLayout so ViewportWidth is exact
        UpdateSelectedCardAppearance(animate: false);
        UpdateScrollIndicator();
        RegisterDwmThumbnails();

        _presenceSpring.SnapTo(0);
        ApplySpringPresence(0, slideDistanceDip: 8, minScale: 0.974);
        UpdateAllDwmThumbnailRects();

        _springHost.Animate(_presenceSpring, 1.0, p =>
        {
            _currentPresence01 = Math.Clamp(p, 0.0, 1.0);
            ApplySpringPresence(p, slideDistanceDip: 8, minScale: 0.974);
            UpdateAllDwmThumbnailRects();
        }, SpringConfig.SwitcherOpen);
    }

    private void RebuildCards(nint preserveHandle, int? keepIndex = null)
    {
        UnregisterAllDwmThumbnails();
        _windows = QueryFilteredWindows(_showAllWorkspaces, _sameAppFilterExe);

        if (preserveHandle != 0)
        {
            int found = -1;
            for (int i = 0; i < _windows.Count; i++)
            {
                if (_windows[i].Handle == preserveHandle)
                {
                    found = i;
                    break;
                }
            }
            _selectedIndex = found >= 0 ? found : 0;
        }
        else if (keepIndex is int idx && _windows.Count > 0)
        {
            _selectedIndex = Math.Clamp(idx, 0, _windows.Count - 1);
        }
        else
        {
            _selectedIndex = 0;
        }

        RenderCardsAndResize();
        UpdateLayout();
        UpdateSelectedCardAppearance(animate: false);
        UpdateScrollIndicator();
        RegisterDwmThumbnails();
    }

    private void RenderCardsAndResize()
    {
        int renderGen = ++_renderGen;
        _lastThumbWidth = -1;
        _lastThumbOffset = -1;
        UnregisterAllDwmThumbnails();
        _cards.Clear();

        while (_cardsCanvas.Children.Count > 1)
            _cardsCanvas.Children.RemoveAt(1);

        int activeWs = _workspaces.ActiveWorkspace;
        string scopeBrushKey;
        if (!string.IsNullOrWhiteSpace(_sameAppFilterExe))
        {
            string appLabel = _windows.FirstOrDefault()?.AppName ?? "App";
            _scopePillText.Text = appLabel;
            scopeBrushKey = "AccentBrush";
        }
        else if (_showAllWorkspaces)
        {
            _scopePillText.Text = "All Workspaces";
            scopeBrushKey = "AccentBrush";
        }
        else
        {
            _scopePillText.Text = $"Workspace {activeWs}";
            scopeBrushKey = "TextSecondaryBrush";
        }

        if (_scopeIconHost.Child is UIElement existingScopeIcon)
            CoveIcons.SetBrushKey(existingScopeIcon, scopeBrushKey);
        else
            _scopeIconHost.Child = CoveIcons.Create(CoveIcons.Layers, 12, scopeBrushKey, strokeThickness: 1.7);

        _countText.Text = _windows.Count > 0 ? $"{_windows.Count}" : string.Empty;

        if (_filterQuery.Length > 0)
        {
            _filterQueryText.Text = _filterQuery;
            _filterPill.Visibility = Visibility.Visible;
        }
        else
        {
            _filterPill.Visibility = Visibility.Collapsed;
        }

        if (_windows.Count == 0)
        {
            _emptyPrimaryText.Text = _filterQuery.Length > 0
                ? $"No windows matching \"{_filterQuery}\""
                : "No open windows in this workspace";
            _emptySubText.Text = _filterQuery.Length > 0
                ? "Press Backspace to clear filter or Ctrl+Space to search all workspaces"
                : "Press Space to view windows across all workspaces";
            _scroller.Visibility = Visibility.Collapsed;
            _scrollTrack.Visibility = Visibility.Collapsed;
            _emptyState.Visibility = Visibility.Visible;
            _selectionHalo.Opacity = 0;
            _selectedIconImage.Visibility = Visibility.Collapsed;
            _selectedTitleText.Text = string.Empty;
            _selectedMetaPill.Visibility = Visibility.Collapsed;
            _hasOverflowScroll = false;
            ResizeAndCenter(canvasWidth: 0);
            return;
        }

        _scroller.Visibility = Visibility.Visible;
        _emptyState.Visibility = Visibility.Collapsed;
        _selectionHalo.Opacity = 1;

        double x = CanvasPadX;
        for (int i = 0; i < _windows.Count; i++)
        {
            var slot = BuildCard(_windows[i], i, renderGen);
            Canvas.SetLeft(slot.Root, x);
            Canvas.SetTop(slot.Root, CanvasPadY);
            Panel.SetZIndex(slot.Root, 1);
            _cardsCanvas.Children.Add(slot.Root);
            _cards.Add(slot);
            x += CardWidth + CardGap;
        }

        double totalCanvasWidth = Math.Max(CardWidth + (CanvasPadX * 2), x - CardGap + CanvasPadX);
        _cardsCanvas.Width = totalCanvasWidth;
        ResizeAndCenter(totalCanvasWidth);
    }

    private static double ComputeWindowHeight(bool hasOverflow) =>
        WindowBorderTotal
        + HeaderHeight
        + DividerHeight
        + StripPadTop
        + CanvasHeight
        + (hasOverflow ? ScrollBarRowHeight : 0)
        + StripPadBottom
        + DividerHeight
        + FooterHeight;

    private void ResizeAndCenter(double canvasWidth)
    {
        var mon = _effects.GetMonitorForCursor();
        double workWidthDip = mon.WorkAreaPx.Width / Math.Max(0.5, mon.DpiScale);
        double maxWinW = Math.Max(MinWindowWidth, Math.Floor(workWidthDip * 0.88));
        double chromeWidth = WindowBorderTotal + (StripPadX * 2);
        double neededW = canvasWidth > 0 ? canvasWidth + chromeWidth : MinWindowWidth;
        double desiredW = Math.Clamp(Math.Ceiling(neededW), MinWindowWidth, maxWinW);

        _hasOverflowScroll = canvasWidth > (desiredW - chromeWidth + 1);
        _scrollTrack.Visibility = _hasOverflowScroll ? Visibility.Visible : Visibility.Collapsed;

        double desiredH = ComputeWindowHeight(_hasOverflowScroll);

        Width = desiredW;
        Height = desiredH;
        PositionOnCursorMonitor(desiredW, desiredH, verticalBias: 0.44);
    }

    private CardSlot BuildCard(WorkspaceWindowInfo win, int index, int renderGen)
    {
        bool isSelected = index == _selectedIndex;

        var root = new Border
        {
            Width = CardWidth,
            Height = CardHeight,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(CardOuterPadding),
            Cursor = Cursors.Hand,
            SnapsToDevicePixels = true,
            Opacity = isSelected ? 1.0 : 0.84
        };
        ApplyCardChrome(root, isSelected);

        var stack = new Grid();
        stack.RowDefinitions.Add(new RowDefinition { Height = new GridLength(PreviewHeight) });
        stack.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // 16:9 Framed Preview Stage (1px inner hairline + 4px concentric clip)
        var previewBorder = new Border
        {
            Width = PreviewWidth,
            Height = PreviewHeight,
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            SnapsToDevicePixels = true
        };
        previewBorder.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");
        previewBorder.SetResourceReference(Border.BorderBrushProperty, "DividerBrush");
        CoveUiChrome.AttachRoundedClip(previewBorder, 4);

        var previewOverlay = new Grid();

        // Construct fallback lazily ONLY when live DWM thumbnail cannot be used (or fails in RegisterDwmThumbnails)
        bool canUseLiveDwm = _settingsStore.Current.AltTab.ShowLiveThumbnails && !win.IsCloaked && !win.IsMinimized;
        UIElement? fallbackVisual = null;
        if (!canUseLiveDwm)
        {
            fallbackVisual = BuildPreviewFallback(win, renderGen);
            previewOverlay.Children.Add(fallbackVisual);
        }

        previewBorder.Child = previewOverlay;
        stack.Children.Add(previewBorder);

        // 2-Line Metadata Footer (fixed right slot so hover close button NEVER shifts text!)
        var footerGrid = new Grid { Margin = new Thickness(2, 7, 2, 0) };
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });

        var iconImg = new Image
        {
            Width = 20,
            Height = 20,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        RenderOptions.SetBitmapScalingMode(iconImg, BitmapScalingMode.HighQuality);
        footerGrid.Children.Add(iconImg);
        LoadIconAsync(win.ExecutablePath, win.Handle, renderGen, bmp => iconImg.Source = bmp);

        string primaryLabel = !string.IsNullOrWhiteSpace(win.AppName)
            ? win.AppName
            : (string.IsNullOrWhiteSpace(win.WindowTitle) ? "Window" : win.WindowTitle);
        string subtitleLabel = FormatCardSubtitle(win, primaryLabel);

        var textStack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 4, 0)
        };

        var titleBlock = new TextBlock
        {
            Text = primaryLabel,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        titleBlock.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        titleBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        var subBlock = new TextBlock
        {
            Text = subtitleLabel,
            FontSize = 10.5,
            FontWeight = FontWeights.Normal,
            Margin = new Thickness(0, 1, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        subBlock.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        subBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        textStack.Children.Add(titleBlock);
        textStack.Children.Add(subBlock);
        Grid.SetColumn(textStack, 1);
        footerGrid.Children.Add(textStack);

        // Right fixed 24px slot: 1–9 jump keycap (or workspace tag) when idle, crisp close button on hover
        var rightSlot = new Grid
        {
            Width = 24,
            Height = 24,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        Border? tagBadge = null;
        string? tag = index < 9
            ? (index + 1).ToString()
            : (win.IsSticky ? "Pin" : win.IsMinimized ? "Min" : _showAllWorkspaces ? $"W{win.WorkspaceIndex}" : null);
        if (tag is not null)
        {
            var tagLbl = new TextBlock
            {
                Text = tag,
                FontSize = 9.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            tagLbl.SetResourceReference(TextBlock.FontFamilyProperty, index < 9 ? "FontMono" : "FontPrimary");
            tagLbl.SetResourceReference(TextBlock.ForegroundProperty, isSelected && index < 9 ? "AccentBrush" : "TextMutedBrush");
            Typography.SetNumeralAlignment(tagLbl, FontNumeralAlignment.Tabular);

            tagBadge = new Border
            {
                MinWidth = 18,
                Height = 18,
                Padding = new Thickness(4, 1, 4, 1),
                CornerRadius = new CornerRadius(4),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Child = tagLbl
            };
            tagBadge.SetResourceReference(Border.BackgroundProperty, isSelected && index < 9 ? "AccentSoftFill" : "SubtleControlFill");
            rightSlot.Children.Add(tagBadge);
        }

        var closeIcon = CoveIcons.Create(CoveIcons.Close, 10, "TextSecondaryBrush", strokeThickness: 1.75);
        var closeBtn = new Border
        {
            Width = 22,
            Height = 22,
            CornerRadius = new CornerRadius(5),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand,
            Visibility = Visibility.Collapsed,
            ToolTip = "Close window (Del)",
            SnapsToDevicePixels = true,
            Child = closeIcon
        };
        closeBtn.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");
        closeBtn.MouseEnter += (_, _) =>
        {
            closeBtn.SetResourceReference(Border.BackgroundProperty, "StateDangerSoftFill");
            CoveIcons.SetBrushKey(closeIcon, "StateDangerBrush");
        };
        closeBtn.MouseLeave += (_, _) =>
        {
            closeBtn.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");
            CoveIcons.SetBrushKey(closeIcon, "TextSecondaryBrush");
        };
        closeBtn.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            CloseWindowAndRebuild(win.Handle, keepIndex: Math.Min(index, Math.Max(0, _windows.Count - 2)));
        };
        rightSlot.Children.Add(closeBtn);

        Grid.SetColumn(rightSlot, 2);
        footerGrid.Children.Add(rightSlot);

        Grid.SetRow(footerGrid, 1);
        stack.Children.Add(footerGrid);

        root.Child = stack;

        root.MouseEnter += (_, _) =>
        {
            if (!_isOpen) return;
            closeBtn.Visibility = Visibility.Visible;
            if (tagBadge is not null) tagBadge.Visibility = Visibility.Collapsed;

            if (_mouseMovedSinceOpen && _selectedIndex != index)
            {
                _selectedIndex = index;
                UpdateSelectedCardAppearance(animate: true);
            }
        };

        root.MouseLeave += (_, _) =>
        {
            closeBtn.Visibility = Visibility.Collapsed;
            if (tagBadge is not null) tagBadge.Visibility = Visibility.Visible;
        };

        root.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            _selectedIndex = index;
            _input.IsSwitcherSessionActive = false;
            CommitAndClose();
        };

        return new CardSlot(root, previewBorder, previewOverlay, fallbackVisual, win, canUseLiveDwm);
    }

    private UIElement BuildPreviewFallback(WorkspaceWindowInfo win, int renderGen)
    {
        byte[]? cachedPng = _workspaces.GetCachedThumbnailPng(win.Handle);
        var cachedBmp = BitmapHelper.FromBytes(cachedPng, decodePixelWidth: 360);
        if (cachedBmp is not null)
        {
            var img = new Image
            {
                Source = cachedBmp,
                Stretch = Stretch.Uniform,
                Margin = new Thickness(3)
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            return img;
        }

        var fallbackStack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var bigIcon = new Image
        {
            Width = 40,
            Height = 40,
            HorizontalAlignment = HorizontalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        RenderOptions.SetBitmapScalingMode(bigIcon, BitmapScalingMode.HighQuality);
        fallbackStack.Children.Add(bigIcon);
        LoadIconAsync(win.ExecutablePath, win.Handle, renderGen, bmp =>
        {
            bigIcon.Source = bmp;
            bigIcon.Visibility = Visibility.Visible;
        });

        if (win.IsMinimized || win.IsCloaked)
        {
            var stateText = new TextBlock
            {
                Text = win.IsMinimized ? "Minimized" : $"Workspace {win.WorkspaceIndex}",
                FontSize = 10,
                FontWeight = FontWeights.Medium,
                Margin = new Thickness(0, 6, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center,
                Opacity = 0.72
            };
            stateText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
            stateText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            fallbackStack.Children.Add(stateText);
        }

        return fallbackStack;
    }

    private static void ApplyCardChrome(Border cardRoot, bool selected)
    {
        if (selected)
        {
            // Transparent so the concentric gliding _selectionHalo shines cleanly without double-stacked fills
            cardRoot.Background = Brushes.Transparent;
            cardRoot.BorderBrush = Brushes.Transparent;
            cardRoot.Opacity = 1.0;
        }
        else
        {
            cardRoot.SetResourceReference(Border.BackgroundProperty, "GlassCardFill");
            cardRoot.SetResourceReference(Border.BorderBrushProperty, "DividerBrush");
            cardRoot.Opacity = 0.84;
        }
    }

    private static string FormatCardSubtitle(WorkspaceWindowInfo win, string primaryLabel)
    {
        string title = win.WindowTitle?.Trim() ?? string.Empty;

        // Strip redundant trailing " - AppName" or " — AppName" so document/tab names stand out cleanly
        if (!string.IsNullOrWhiteSpace(primaryLabel) && title.Length > primaryLabel.Length + 3)
        {
            string[] suffixes = [$" - {primaryLabel}", $" — {primaryLabel}", $" – {primaryLabel}"];
            foreach (string suffix in suffixes)
            {
                if (title.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    title = title[..^suffix.Length].Trim();
                    break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(title) || string.Equals(title, primaryLabel, StringComparison.OrdinalIgnoreCase))
        {
            if (win.IsMinimized) return "Minimized";
            if (win.IsSticky) return "Pinned";
            return $"Workspace {win.WorkspaceIndex}";
        }

        return title;
    }

    private void LoadIconAsync(string? exePath, nint hwnd, int renderGen, Action<BitmapSource> apply)
    {
        if (_iconCache.TryGet(exePath, hwnd, decodePx: 64, out var cached))
        {
            if (cached is not null)
                apply(cached);
            return;
        }

        _ = _iconCache.GetOrLoadAsync(exePath, hwnd, decodePx: 64).ContinueWith(t =>
        {
            if (_disposed || t.Status != TaskStatus.RanToCompletion || t.Result is not { } bmp)
                return;
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (_disposed || !_isOpen || renderGen != _renderGen)
                    return;
                apply(bmp);
            });
        }, TaskScheduler.Default);
    }

    private void StepSelection(int delta)
    {
        if (_windows.Count == 0) return;
        _selectedIndex = (_selectedIndex + delta + _windows.Count) % _windows.Count;
        UpdateSelectedCardAppearance(animate: true);
    }

    private void UpdateSelectedCardAppearance(bool animate)
    {
        if (_selectedIndex < 0 || _selectedIndex >= _cards.Count)
            return;

        // Update header inspector with the selected window's icon, full title, and subtle state pill
        var selWin = _windows[_selectedIndex];
        int selIdx = _selectedIndex;
        int gen = _renderGen;
        if (_iconCache.TryGet(selWin.ExecutablePath, selWin.Handle, decodePx: 64, out var selIcon) && selIcon is not null)
        {
            _selectedIconImage.Source = selIcon;
            _selectedIconImage.Visibility = Visibility.Visible;
        }
        else
        {
            _selectedIconImage.Source = null;
            _selectedIconImage.Visibility = Visibility.Collapsed;
            LoadIconAsync(selWin.ExecutablePath, selWin.Handle, gen, bmp =>
            {
                if (_selectedIndex == selIdx)
                {
                    _selectedIconImage.Source = bmp;
                    _selectedIconImage.Visibility = Visibility.Visible;
                }
            });
        }

        _selectedTitleText.Text = string.IsNullOrWhiteSpace(selWin.WindowTitle)
            ? selWin.AppName
            : selWin.WindowTitle;

        string? meta = selWin.IsMinimized ? "Minimized"
            : selWin.IsSticky ? "Pinned"
            : _showAllWorkspaces ? $"Workspace {selWin.WorkspaceIndex}"
            : null;
        if (meta is not null)
        {
            _selectedMetaText.Text = meta;
            _selectedMetaPill.Visibility = Visibility.Visible;
        }
        else
        {
            _selectedMetaPill.Visibility = Visibility.Collapsed;
        }

        for (int i = 0; i < _cards.Count; i++)
            ApplyCardChrome(_cards[i].Root, selected: i == _selectedIndex);

        double cardX = CanvasPadX + (_selectedIndex * (CardWidth + CardGap));
        double haloTargetX = cardX - HaloExpansion;

        double viewportW = _scroller.ViewportWidth > 0
            ? _scroller.ViewportWidth
            : Math.Max(CardWidth, Width - (StripPadX * 2) - WindowBorderTotal);
        double maxScroll = Math.Max(0, _cardsCanvas.Width - viewportW);
        double desiredScroll = Math.Clamp(cardX + (CardWidth / 2.0) - (viewportW / 2.0), 0, maxScroll);

        if (!animate)
        {
            _scrollXSpring.SnapTo(desiredScroll);
            _scroller.ScrollToHorizontalOffset(desiredScroll);
            _haloXSpring.SnapTo(haloTargetX);
            _haloTranslate.X = haloTargetX;
            UpdateScrollIndicator();
            UpdateAllDwmThumbnailRects();
            return;
        }

        // ScrollChanged fires when ScrollToHorizontalOffset updates offset, avoiding double per-frame updates
        _springHost.Animate(_scrollXSpring, desiredScroll, sx =>
        {
            _scroller.ScrollToHorizontalOffset(sx);
        }, SpringConfig.SelectionGlide);

        _springHost.Animate(_haloXSpring, haloTargetX, x => _haloTranslate.X = x, SpringConfig.SelectionGlide);
    }

    private void UpdateScrollIndicator()
    {
        if (!_hasOverflowScroll || _scrollTrack.Visibility != Visibility.Visible)
            return;

        double trackW = _scrollTrack.ActualWidth;
        double extentW = _scroller.ExtentWidth > 0 ? _scroller.ExtentWidth : _cardsCanvas.Width;
        double viewportW = _scroller.ViewportWidth > 0 ? _scroller.ViewportWidth : trackW;
        if (trackW <= 0 || extentW <= viewportW + 1)
            return;

        double ratio = Math.Clamp(viewportW / extentW, 0.12, 1.0);
        double thumbW = Math.Max(28, Math.Round(trackW * ratio));
        double maxScroll = Math.Max(1, extentW - viewportW);
        double progress = Math.Clamp(_scroller.HorizontalOffset / maxScroll, 0.0, 1.0);
        double leftOffset = Math.Round((trackW - thumbW) * progress);

        if (Math.Abs(_lastThumbWidth - thumbW) > 0.5)
        {
            _lastThumbWidth = thumbW;
            _scrollThumb.Width = thumbW;
        }
        if (Math.Abs(_lastThumbOffset - leftOffset) > 0.5)
        {
            _lastThumbOffset = leftOffset;
            _scrollThumbTranslate.X = leftOffset;
        }
    }

    private void EnsureFallbackVisible(CardSlot slot)
    {
        if (slot.FallbackVisual is null)
        {
            var fallback = BuildPreviewFallback(slot.Window, _renderGen);
            slot.FallbackVisual = fallback;
            slot.PreviewOverlay.Children.Add(fallback);
        }
        slot.FallbackVisual.Visibility = Visibility.Visible;
    }

    private void RegisterDwmThumbnails()
    {
        UnregisterAllDwmThumbnails();
        if (!_settingsStore.Current.AltTab.ShowLiveThumbnails)
        {
            foreach (var slot in _cards)
                EnsureFallbackVisible(slot);
            return;
        }

        nint destHwnd = new WindowInteropHelper(this).Handle;
        if (destHwnd == 0) return;

        foreach (var slot in _cards)
        {
            if (!slot.UseLiveDwm)
            {
                EnsureFallbackVisible(slot);
                continue;
            }

            nint thumbId = _effects.RegisterDwmThumbnail(destHwnd, slot.Window.Handle);
            if (thumbId != 0 && _effects.TryQueryDwmThumbnailSourceSize(thumbId, out int srcW, out int srcH) && srcW > 0 && srcH > 0)
            {
                if (slot.FallbackVisual is not null)
                    slot.FallbackVisual.Visibility = Visibility.Collapsed;
                _activeThumbs.Add(new DwmThumbBinding(thumbId, slot.PreviewHost, srcW, srcH));
            }
            else
            {
                if (thumbId != 0)
                    _effects.UnregisterDwmThumbnail(thumbId);
                EnsureFallbackVisible(slot);
            }
        }

        UpdateAllDwmThumbnailRects();
    }

    private void UpdateAllDwmThumbnailRects()
    {
        if (_activeThumbs.Count == 0 || !IsVisible) return;

        var source = PresentationSource.FromVisual(this);
        double dpiX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        double dpiY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;

        byte syncedOpacity = (byte)Math.Round(Math.Clamp(_currentPresence01, 0.0, 1.0) * 255.0);

        // Transform BOTH corners of _scroller so clip bounds track live spring scale & slide transforms accurately
        double scrollerW = _scroller.ActualWidth > 0 ? _scroller.ActualWidth : Width;
        double scrollerH = _scroller.ActualHeight > 0 ? _scroller.ActualHeight : CanvasHeight;
        var scrollerTopLeft = _scroller.TransformToAncestor(this).Transform(new Point(0, 0));
        var scrollerBotRight = _scroller.TransformToAncestor(this).Transform(new Point(scrollerW, scrollerH));
        double clipLeftDip = scrollerTopLeft.X;
        double clipRightDip = scrollerBotRight.X;
        double clipTopDip = scrollerTopLeft.Y;
        double clipBottomDip = scrollerBotRight.Y;

        var hiddenRect = new ScreenRect(0, 0, 1, 1);

        for (int i = 0; i < _activeThumbs.Count; i++)
        {
            var binding = _activeThumbs[i];
            var host = binding.Host;
            if (!host.IsLoaded || host.ActualWidth <= 0 || host.ActualHeight <= 0 || syncedOpacity == 0)
            {
                SendDwmUpdateIfChanged(binding, hiddenRect, 0, null);
                continue;
            }

            Point topLeftDip = host.TransformToAncestor(this).Transform(new Point(0, 0));
            Point botRightDip = host.TransformToAncestor(this).Transform(new Point(host.ActualWidth, host.ActualHeight));

            double scaleX = (botRightDip.X - topLeftDip.X) / host.ActualWidth;
            double scaleY = (botRightDip.Y - topLeftDip.Y) / host.ActualHeight;
            double insetX = 3.0 * scaleX;
            double insetY = 3.0 * scaleY;

            double slotLeft = topLeftDip.X + insetX;
            double slotTop = topLeftDip.Y + insetY;
            double slotW = Math.Max(1, (botRightDip.X - topLeftDip.X) - (insetX * 2));
            double slotH = Math.Max(1, (botRightDip.Y - topLeftDip.Y) - (insetY * 2));

            double drawW = slotW;
            double drawH = slotH;
            int srcW = binding.SourceWidth;
            int srcH = binding.SourceHeight;
            if (srcW <= 0 || srcH <= 0)
                _effects.TryQueryDwmThumbnailSourceSize(binding.ThumbHandle, out srcW, out srcH);

            if (srcW > 0 && srcH > 0)
            {
                double aspectScale = Math.Min(slotW / srcW, slotH / srcH);
                drawW = Math.Max(12, srcW * aspectScale);
                drawH = Math.Max(12, srcH * aspectScale);
            }

            double drawLeft = slotLeft + ((slotW - drawW) / 2.0);
            double drawTop = slotTop + ((slotH - drawH) / 2.0);
            double drawRight = drawLeft + drawW;
            double drawBottom = drawTop + drawH;

            // Clip cleanly against BOTH horizontal and vertical scroll viewport bounds
            double visLeft = Math.Max(drawLeft, clipLeftDip);
            double visRight = Math.Min(drawRight, clipRightDip);
            double visTop = Math.Max(drawTop, clipTopDip);
            double visBottom = Math.Min(drawBottom, clipBottomDip);

            if (visRight - visLeft < 4 || visBottom - visTop < 4)
            {
                SendDwmUpdateIfChanged(binding, hiddenRect, 0, null);
                continue;
            }

            ScreenRect? srcCrop = null;
            if (srcW > 0 && srcH > 0 &&
                (visLeft > drawLeft + 0.5 || visRight < drawRight - 0.5 || visTop > drawTop + 0.5 || visBottom < drawBottom - 0.5))
            {
                double fracLeft = Math.Clamp((visLeft - drawLeft) / drawW, 0.0, 1.0);
                double fracRight = Math.Clamp((visRight - drawLeft) / drawW, 0.0, 1.0);
                double fracTop = Math.Clamp((visTop - drawTop) / drawH, 0.0, 1.0);
                double fracBottom = Math.Clamp((visBottom - drawTop) / drawH, 0.0, 1.0);

                int sL = (int)Math.Round(fracLeft * srcW);
                int sR = Math.Max(sL + 1, (int)Math.Round(fracRight * srcW));
                int sT = (int)Math.Round(fracTop * srcH);
                int sB = Math.Max(sT + 1, (int)Math.Round(fracBottom * srcH));
                srcCrop = new ScreenRect(sL, sT, sR, sB);
            }

            var destPx = new ScreenRect(
                (int)Math.Round(visLeft * dpiX),
                (int)Math.Round(visTop * dpiY),
                (int)Math.Round(visRight * dpiX),
                (int)Math.Round(visBottom * dpiY));

            SendDwmUpdateIfChanged(binding, destPx, syncedOpacity, srcCrop);
        }
    }

    private void SendDwmUpdateIfChanged(DwmThumbBinding binding, ScreenRect destPx, byte opacity, ScreenRect? srcCrop)
    {
        if (binding.HasSent &&
            binding.LastDestRect == destPx &&
            binding.LastOpacity == opacity &&
            binding.LastSourceCrop == srcCrop)
        {
            return;
        }

        binding.HasSent = true;
        binding.LastDestRect = destPx;
        binding.LastOpacity = opacity;
        binding.LastSourceCrop = srcCrop;
        _effects.UpdateDwmThumbnail(binding.ThumbHandle, destPx, opacity: opacity, sourceRectPx: srcCrop);
    }

    private void UnregisterAllDwmThumbnails()
    {
        foreach (var binding in _activeThumbs)
            _effects.UnregisterDwmThumbnail(binding.ThumbHandle);
        _activeThumbs.Clear();
    }

    private void CommitAndClose()
    {
        if (!_isOpen) return;
        var target = SelectedWindow;
        HideSmoothly();

        if (target is not null)
            _workspaces.ActivateWindow(target.Handle);
    }

    private void CloseWithoutSwitching()
    {
        if (!_isOpen) return;
        HideSmoothly();
    }

    private void HideSmoothly()
    {
        _isOpen = false;
        _input.IsSwitcherSessionActive = false;

        _springHost.Animate(_presenceSpring, 0.0, p =>
        {
            _currentPresence01 = Math.Clamp(p, 0.0, 1.0);
            ApplySpringPresence(p, slideDistanceDip: 5, minScale: 0.98);
            UpdateAllDwmThumbnailRects();
        }, SpringConfig.SwitcherClose, onCompleted: () =>
        {
            if (!_isOpen)
            {
                _renderGen++;
                UnregisterAllDwmThumbnails();
                Hide();
                // Release visual trees, fallback bitmaps, and header icon while hidden
                _cards.Clear();
                while (_cardsCanvas.Children.Count > 1)
                    _cardsCanvas.Children.RemoveAt(1);
                _selectedIconImage.Source = null;
                _windows = Array.Empty<WorkspaceWindowInfo>();
            }
        });
    }

    private readonly EventHandler<ShellSettings> _settingsChangedHandler;
    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _input.SwitcherInput -= OnSwitcherInput;
        _settingsStore.SettingsChanged -= _settingsChangedHandler;
        UnregisterAllDwmThumbnails();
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

    private sealed class CardSlot(
        Border root,
        Border previewHost,
        Grid previewOverlay,
        UIElement? fallbackVisual,
        WorkspaceWindowInfo window,
        bool useLiveDwm)
    {
        public Border Root { get; } = root;
        public Border PreviewHost { get; } = previewHost;
        public Grid PreviewOverlay { get; } = previewOverlay;
        public UIElement? FallbackVisual { get; set; } = fallbackVisual;
        public WorkspaceWindowInfo Window { get; } = window;
        public bool UseLiveDwm { get; } = useLiveDwm;
    }

    private sealed class DwmThumbBinding(nint thumbHandle, Border host, int sourceWidth, int sourceHeight)
    {
        public nint ThumbHandle { get; } = thumbHandle;
        public Border Host { get; } = host;
        public int SourceWidth { get; } = sourceWidth;
        public int SourceHeight { get; } = sourceHeight;
        public bool HasSent { get; set; }
        public ScreenRect LastDestRect { get; set; }
        public byte LastOpacity { get; set; }
        public ScreenRect? LastSourceCrop { get; set; }
    }
}
