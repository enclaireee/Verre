using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Verre.Core.Config;
using Verre.Core.Contracts;
using Verre.Core.Physics;
using Verre.DesignSystem.Controls;
using Verre.DesignSystem.Motion;

namespace Verre.Modules.AltTab;

/// <summary>
/// Minimalist, fluid Tahoe Glass Alt+Tab &amp; Alt+` window switcher powered by hardware-accelerated
/// Acrylic glass, spring-synced live DwmRegisterThumbnail previews (zero pop-in or edge bleed),
/// 120Hz horizontal spring scrolling, and cached icons.
/// </summary>
public sealed class AltTabSwitcherWindow : AcrylicGlassWindow, IDisposable
{
    private const double CardWidth = 212;
    private const double CardHeight = 152;
    private const double CardGap = 10;
    private const double PreviewWidth = 196;
    private const double PreviewHeight = 110;

    private readonly IWorkspaceService _workspaces;
    private readonly IWindowEffectsService _effects;
    private readonly IIconProvider _icons;
    private readonly ISettingsStore _settingsStore;
    private readonly IGlobalInputService _input;

    private readonly ConcurrentDictionary<string, BitmapSource?> _iconCache = new(StringComparer.OrdinalIgnoreCase);

    private readonly SpringHost _springHost = new();
    private readonly DampedSpring _presenceSpring = new(0, SpringConfig.SwitcherOpen);
    private readonly DampedSpring _haloXSpring = new(0, SpringConfig.SelectionGlide);
    private readonly DampedSpring _scrollXSpring = new(0, SpringConfig.SelectionGlide);

    private readonly TextBlock _scopePillText;
    private readonly TextBlock _countText;
    private readonly TextBlock _selectedTitleText;
    private readonly ScrollViewer _scroller;
    private readonly Canvas _cardsCanvas;
    private readonly Border _selectionHalo;
    private readonly TextBlock _emptyState;

    private readonly List<CardSlot> _cards = new();
    private readonly List<DwmThumbBinding> _activeThumbs = new();

    private IReadOnlyList<WorkspaceWindowInfo> _windows = Array.Empty<WorkspaceWindowInfo>();
    private int _selectedIndex;
    private bool _showAllWorkspaces;
    private string? _sameAppFilterExe;
    private bool _isOpen;
    private bool _prewarmed;
    private double _currentPresence01;
    private Point _lastMousePos = new(-1, -1);
    private bool _mouseMovedSinceOpen;

    public AltTabSwitcherWindow(
        IWorkspaceService workspaces,
        IWindowEffectsService effects,
        IIconProvider icons,
        ISettingsStore settingsStore,
        IGlobalInputService input)
    {
        _workspaces = workspaces;
        _effects = effects;
        _icons = icons;
        _settingsStore = settingsStore;
        _input = input;

        ApplyNoActivateStyle = true;
        DarkAcrylicAlpha = 232;
        LightAcrylicAlpha = 240;
        DarkVeilAlpha = 108;
        LightVeilAlpha = 92;
        GlassCornerRadius = new CornerRadius(8);
        Opacity = 0;

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // clean header
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // card strip
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // subtle footer

        // 1. Minimalist Header: Scope pill (left) + Selected window full title (right)
        var header = new Grid { Margin = new Thickness(6, 2, 6, 10) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var scopeGroup = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        _scopePillText = new TextBlock
        {
            Text = "Workspace 1",
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        _scopePillText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _scopePillText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

        var scopePill = new Border
        {
            Padding = new Thickness(8, 2.5, 8, 2.5),
            CornerRadius = new CornerRadius(6),
            Child = _scopePillText
        };
        scopePill.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");

        _countText = new TextBlock
        {
            FontSize = 11,
            Margin = new Thickness(7, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.72
        };
        _countText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _countText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Typography.SetNumeralAlignment(_countText, FontNumeralAlignment.Tabular);

        scopeGroup.Children.Add(scopePill);
        scopeGroup.Children.Add(_countText);
        header.Children.Add(scopeGroup);

        _selectedTitleText = new TextBlock
        {
            FontSize = 12.5,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(16, 0, 0, 0)
        };
        _selectedTitleText.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
        _selectedTitleText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        Grid.SetColumn(_selectedTitleText, 1);
        header.Children.Add(_selectedTitleText);

        root.Children.Add(header);

        // 2. Horizontal Card Strip with 120Hz gliding Tahoe selection halo
        _cardsCanvas = new Canvas { Height = CardHeight + 8 };

        _selectionHalo = new Border
        {
            Width = CardWidth,
            Height = CardHeight,
            CornerRadius = new CornerRadius(11),
            BorderThickness = new Thickness(1.25),
            IsHitTestVisible = false,
            Opacity = 0
        };
        _selectionHalo.SetResourceReference(Border.BackgroundProperty, "AccentSoftFill");
        _selectionHalo.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
        Canvas.SetTop(_selectionHalo, 4);
        _cardsCanvas.Children.Add(_selectionHalo);

        _scroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _cardsCanvas,
            CanContentScroll = false
        };
        _scroller.ScrollChanged += (_, _) => UpdateAllDwmThumbnailRects();

        _emptyState = new TextBlock
        {
            Text = "No open windows · Press Space for all workspaces",
            FontSize = 12.5,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(24, 44, 24, 44),
            Visibility = Visibility.Collapsed
        };
        _emptyState.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _emptyState.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        var middleHost = new Grid();
        middleHost.Children.Add(_scroller);
        middleHost.Children.Add(_emptyState);
        Grid.SetRow(middleHost, 1);
        root.Children.Add(middleHost);

        // 3. Whisper-minimal single-line hint footer (zero keycap clutter)
        var footerText = new TextBlock
        {
            FontSize = 10.5,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(6, 9, 6, 1),
            Opacity = 0.65
        };
        footerText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        footerText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        AppendHintPair(footerText, "Space", "Scope", first: true);
        AppendHintPair(footerText, "W", "Close");
        AppendHintPair(footerText, "M", "Minimize");
        AppendHintPair(footerText, "1–9", "Move");
        AppendHintPair(footerText, "Esc", "Cancel");

        Grid.SetRow(footerText, 2);
        root.Children.Add(footerText);

        SetGlassContent(root, new Thickness(14, 11, 14, 9));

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

        _input.SwitcherInput += OnSwitcherInput;
        _settingsStore.SettingsChanged += (_, s) =>
            Dispatcher.BeginInvoke(() => _springHost.RespectReduceMotion = s.Theme.RespectReduceMotion);
    }

    private static void AppendHintPair(TextBlock tb, string key, string label, bool first = false)
    {
        if (!first)
            tb.Inlines.Add(new Run("   ·   "));
        var kRun = new Run(key) { FontWeight = FontWeights.SemiBold };
        kRun.SetResourceReference(TextElement.ForegroundProperty, "TextSecondaryBrush");
        tb.Inlines.Add(kRun);
        tb.Inlines.Add(new Run($" {label}"));
    }

    public void Prewarm()
    {
        if (_prewarmed) return;
        _prewarmed = true;
        _springHost.RespectReduceMotion = _settingsStore.Current.Theme.RespectReduceMotion;

        Left = -10000;
        Top = -10000;
        Width = 640;
        Height = 230;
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
                _sameAppFilterExe = null;
                _showAllWorkspaces = !_showAllWorkspaces;
                RebuildCards(preserveHandle: SelectedWindow?.Handle ?? 0);
                break;

            case SwitcherAction.CloseSelected:
                if (!_isOpen || SelectedWindow is not { } toClose) return;
                _workspaces.CloseWindow(toClose.Handle);
                RebuildCards(preserveHandle: 0, keepIndex: _selectedIndex);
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

            case SwitcherAction.Commit:
                CommitAndClose();
                break;

            case SwitcherAction.Cancel:
                CloseWithoutSwitching();
                break;
        }
    }

    private WorkspaceWindowInfo? SelectedWindow =>
        _selectedIndex >= 0 && _selectedIndex < _windows.Count ? _windows[_selectedIndex] : null;

    private void OpenSwitcher(int stepDelta)
    {
        _isOpen = true;
        _mouseMovedSinceOpen = false;
        _lastMousePos = new Point(-1, -1);
        _currentPresence01 = 0;

        RefreshAcrylicBackdrop();

        _windows = _workspaces.GetSwitcherWindows(_showAllWorkspaces, _sameAppFilterExe);
        if (_windows.Count == 0 && !_showAllWorkspaces)
        {
            _showAllWorkspaces = true;
            _sameAppFilterExe = null;
            _windows = _workspaces.GetSwitcherWindows(allWorkspaces: true);
        }

        _selectedIndex = _windows.Count > 1
            ? (stepDelta > 0 ? 1 : _windows.Count - 1)
            : 0;

        RenderCardsAndLayout(animateSelection: false);

        Opacity = 0;
        Show();
        UpdateLayout();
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
        _windows = _workspaces.GetSwitcherWindows(_showAllWorkspaces, _sameAppFilterExe);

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

        RenderCardsAndLayout(animateSelection: false);
        UpdateLayout();
        RegisterDwmThumbnails();
    }

    private void RenderCardsAndLayout(bool animateSelection)
    {
        UnregisterAllDwmThumbnails();
        _cards.Clear();

        while (_cardsCanvas.Children.Count > 1)
            _cardsCanvas.Children.RemoveAt(1);

        int activeWs = _workspaces.ActiveWorkspace;
        if (!string.IsNullOrWhiteSpace(_sameAppFilterExe))
        {
            string appLabel = _windows.FirstOrDefault()?.AppName ?? "App";
            _scopePillText.Text = appLabel;
        }
        else if (_showAllWorkspaces)
        {
            _scopePillText.Text = "All Workspaces";
        }
        else
        {
            _scopePillText.Text = $"Workspace {activeWs}";
        }

        _countText.Text = _windows.Count > 0 ? $"{_windows.Count}" : string.Empty;

        if (_windows.Count == 0)
        {
            _emptyState.Visibility = Visibility.Visible;
            _selectionHalo.Opacity = 0;
            _selectedTitleText.Text = string.Empty;
            ResizeAndCenter(cardCount: 2);
            return;
        }

        _emptyState.Visibility = Visibility.Collapsed;
        _selectionHalo.Opacity = 1;

        double x = 4;
        for (int i = 0; i < _windows.Count; i++)
        {
            var slot = BuildCard(_windows[i], i);
            Canvas.SetLeft(slot.Root, x);
            Canvas.SetTop(slot.Root, 4);
            _cardsCanvas.Children.Add(slot.Root);
            _cards.Add(slot);
            x += CardWidth + CardGap;
        }

        _cardsCanvas.Width = Math.Max(CardWidth + 8, x - CardGap + 4);
        ResizeAndCenter(_windows.Count);
        UpdateSelectedCardAppearance(animate: animateSelection);
    }

    private void ResizeAndCenter(int cardCount)
    {
        var mon = _effects.GetMonitorForCursor();
        double maxWinW = Math.Max(520, (mon.WorkAreaPx.Width / Math.Max(0.5, mon.DpiScale)) * 0.86);
        double desiredW = Math.Clamp((Math.Max(1, cardCount) * (CardWidth + CardGap)) + 34, 380, maxWinW);
        double desiredH = CardHeight + 82;

        Width = desiredW;
        Height = desiredH;
        PositionOnCursorMonitor(desiredW, desiredH, verticalBias: 0.44);
    }

    private CardSlot BuildCard(WorkspaceWindowInfo win, int index)
    {
        var root = new Border
        {
            Width = CardWidth,
            Height = CardHeight,
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(8, 8, 8, 7),
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent,
            Opacity = index == _selectedIndex ? 1.0 : 0.84
        };

        var stack = new Grid();
        stack.RowDefinitions.Add(new RowDefinition { Height = new GridLength(PreviewHeight) });
        stack.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Clean frameless preview stage
        var previewBorder = new Border
        {
            Width = PreviewWidth,
            Height = PreviewHeight,
            CornerRadius = new CornerRadius(8),
            ClipToBounds = true
        };
        previewBorder.SetResourceReference(Border.BackgroundProperty, "GlassCardFill");

        var previewOverlay = new Grid();

        bool canUseLiveDwm = _settingsStore.Current.AltTab.ShowLiveThumbnails && !win.IsCloaked && !win.IsMinimized;
        if (!canUseLiveDwm)
        {
            byte[]? cachedPng = _workspaces.GetCachedThumbnailPng(win.Handle);
            var cachedBmp = BitmapHelper.FromBytes(cachedPng, decodePixelWidth: 320);
            if (cachedBmp is not null)
            {
                var img = new Image { Source = cachedBmp, Stretch = Stretch.Uniform };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                previewOverlay.Children.Add(img);
            }
            else
            {
                var bigIconBmp = GetCachedIcon(win.ExecutablePath, win.Handle, decodePx: 88);
                if (bigIconBmp is not null)
                {
                    var bigIcon = new Image
                    {
                        Source = bigIconBmp,
                        Width = 42,
                        Height = 42,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    RenderOptions.SetBitmapScalingMode(bigIcon, BitmapScalingMode.HighQuality);
                    previewOverlay.Children.Add(bigIcon);
                }
            }
        }

        previewBorder.Child = previewOverlay;
        stack.Children.Add(previewBorder);

        // Minimal 1-line footer: icon + clean app/window name + subtle workspace tag / hover close button
        // (Placed below the preview so live DWM thumbnails never paint over the close button!)
        var footerGrid = new Grid { Margin = new Thickness(2, 7, 2, 0) };
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var iconBmp = GetCachedIcon(win.ExecutablePath, win.Handle, decodePx: 36);
        if (iconBmp is not null)
        {
            var iconImg = new Image
            {
                Source = iconBmp,
                Width = 16,
                Height = 16,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            RenderOptions.SetBitmapScalingMode(iconImg, BitmapScalingMode.HighQuality);
            footerGrid.Children.Add(iconImg);
        }

        string cardLabel = !string.IsNullOrWhiteSpace(_sameAppFilterExe)
            ? (string.IsNullOrWhiteSpace(win.WindowTitle) ? win.AppName : win.WindowTitle)
            : (string.IsNullOrWhiteSpace(win.AppName) ? win.WindowTitle : win.AppName);

        var titleBlock = new TextBlock
        {
            Text = cardLabel,
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        titleBlock.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        titleBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        Grid.SetColumn(titleBlock, 1);
        footerGrid.Children.Add(titleBlock);

        var rightSlot = new Grid { Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };

        TextBlock? tagLbl = null;
        if (_showAllWorkspaces || win.IsSticky || win.IsMinimized)
        {
            string tag = win.IsSticky ? "Pin" : win.IsMinimized ? "Min" : $"W{win.WorkspaceIndex}";
            tagLbl = new TextBlock
            {
                Text = tag,
                FontSize = 10,
                FontWeight = FontWeights.Medium,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right,
                Opacity = 0.72
            };
            tagLbl.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
            tagLbl.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            Typography.SetNumeralAlignment(tagLbl, FontNumeralAlignment.Tabular);
            rightSlot.Children.Add(tagLbl);
        }

        var closeGlyph = new TextBlock
        {
            Text = "\uE8BB",
            FontSize = 8.5,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        closeGlyph.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcons");
        closeGlyph.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

        var closeBtn = new Border
        {
            Width = 18,
            Height = 18,
            CornerRadius = new CornerRadius(5),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand,
            Visibility = Visibility.Collapsed,
            ToolTip = "Close window (W)",
            Child = closeGlyph
        };
        closeBtn.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");
        closeBtn.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            _workspaces.CloseWindow(win.Handle);
            RebuildCards(preserveHandle: 0, keepIndex: Math.Min(index, Math.Max(0, _windows.Count - 2)));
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
            if (tagLbl is not null) tagLbl.Visibility = Visibility.Collapsed;

            if (_mouseMovedSinceOpen && _selectedIndex != index)
            {
                _selectedIndex = index;
                UpdateSelectedCardAppearance(animate: true);
            }
        };

        root.MouseLeave += (_, _) =>
        {
            closeBtn.Visibility = Visibility.Collapsed;
            if (tagLbl is not null) tagLbl.Visibility = Visibility.Visible;
        };

        root.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            _selectedIndex = index;
            _input.IsSwitcherSessionActive = false;
            CommitAndClose();
        };

        return new CardSlot(root, previewBorder, win, canUseLiveDwm);
    }

    private BitmapSource? GetCachedIcon(string? exePath, nint hwnd, int decodePx)
    {
        string key = !string.IsNullOrWhiteSpace(exePath) ? $"{exePath}|{decodePx}" : $"hwnd:{hwnd}|{decodePx}";
        if (_iconCache.TryGetValue(key, out var cached))
            return cached;

        BitmapSource? bmp = null;
        try
        {
            byte[]? png = _icons.GetAppIconPng(exePath, hwnd);
            if (png is { Length: > 0 })
                bmp = BitmapHelper.FromBytes(png, decodePixelWidth: decodePx);
        }
        catch { }

        _iconCache[key] = bmp;
        return bmp;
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

        // Update header with the selected window's full title
        var selWin = _windows[_selectedIndex];
        _selectedTitleText.Text = string.IsNullOrWhiteSpace(selWin.WindowTitle)
            ? selWin.AppName
            : selWin.WindowTitle;

        for (int i = 0; i < _cards.Count; i++)
            _cards[i].Root.Opacity = i == _selectedIndex ? 1.0 : 0.82;

        double targetX = 4 + (_selectedIndex * (CardWidth + CardGap));

        // Smooth 120Hz horizontal spring scroll when >5 windows are open
        double viewportW = _scroller.ViewportWidth > 0 ? _scroller.ViewportWidth : Math.Max(CardWidth, Width - 28);
        double maxScroll = Math.Max(0, _cardsCanvas.Width - viewportW);
        double desiredScroll = Math.Clamp(targetX + (CardWidth / 2.0) - (viewportW / 2.0), 0, maxScroll);

        if (!animate)
        {
            _scrollXSpring.SnapTo(desiredScroll);
            _scroller.ScrollToHorizontalOffset(desiredScroll);
            _haloXSpring.SnapTo(targetX);
            Canvas.SetLeft(_selectionHalo, targetX);
            UpdateAllDwmThumbnailRects();
            return;
        }

        _springHost.Animate(_scrollXSpring, desiredScroll, sx =>
        {
            _scroller.ScrollToHorizontalOffset(sx);
            UpdateAllDwmThumbnailRects();
        }, SpringConfig.SelectionGlide);

        _springHost.Animate(_haloXSpring, targetX, x => Canvas.SetLeft(_selectionHalo, x), SpringConfig.SelectionGlide);
    }

    private void RegisterDwmThumbnails()
    {
        UnregisterAllDwmThumbnails();
        if (!_settingsStore.Current.AltTab.ShowLiveThumbnails) return;

        nint destHwnd = new WindowInteropHelper(this).Handle;
        if (destHwnd == 0) return;

        foreach (var slot in _cards)
        {
            if (!slot.UseLiveDwm) continue;
            nint thumbId = _effects.RegisterDwmThumbnail(destHwnd, slot.Window.Handle);
            if (thumbId != 0)
            {
                _effects.TryQueryDwmThumbnailSourceSize(thumbId, out int srcW, out int srcH);
                _activeThumbs.Add(new DwmThumbBinding(thumbId, slot.PreviewHost, srcW, srcH));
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

        var scrollerOrigin = _scroller.TransformToAncestor(this).Transform(new Point(0, 0));
        double clipLeftDip = scrollerOrigin.X;
        double clipRightDip = scrollerOrigin.X + (_scroller.ActualWidth > 0 ? _scroller.ActualWidth : Width);

        foreach (var binding in _activeThumbs)
        {
            var host = binding.Host;
            if (!host.IsLoaded || host.ActualWidth <= 0 || host.ActualHeight <= 0 || syncedOpacity == 0)
            {
                _effects.UpdateDwmThumbnail(binding.ThumbHandle, new ScreenRect(0, 0, 1, 1), opacity: 0);
                continue;
            }

            // TransformToAncestor includes AcrylicGlassWindow's live spring scale & slide transforms!
            Point topLeftDip = host.TransformToAncestor(this).Transform(new Point(0, 0));
            Point botRightDip = host.TransformToAncestor(this).Transform(new Point(host.ActualWidth, host.ActualHeight));

            double slotLeft = topLeftDip.X + 2;
            double slotTop = topLeftDip.Y + 2;
            double slotW = Math.Max(1, (botRightDip.X - topLeftDip.X) - 4);
            double slotH = Math.Max(1, (botRightDip.Y - topLeftDip.Y) - 4);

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

            // Clip cleanly against scroll viewport so thumbnails NEVER bleed outside the glass frame
            double visLeft = Math.Max(drawLeft, clipLeftDip);
            double visRight = Math.Min(drawRight, clipRightDip);
            if (visRight - visLeft < 4)
            {
                _effects.UpdateDwmThumbnail(binding.ThumbHandle, new ScreenRect(0, 0, 1, 1), opacity: 0);
                continue;
            }

            ScreenRect? srcCrop = null;
            if (srcW > 0 && srcH > 0 && (visLeft > drawLeft + 0.5 || visRight < drawRight - 0.5))
            {
                double fracLeft = Math.Clamp((visLeft - drawLeft) / drawW, 0.0, 1.0);
                double fracRight = Math.Clamp((visRight - drawLeft) / drawW, 0.0, 1.0);
                int sL = (int)Math.Round(fracLeft * srcW);
                int sR = Math.Max(sL + 1, (int)Math.Round(fracRight * srcW));
                srcCrop = new ScreenRect(sL, 0, sR, srcH);
            }

            var destPx = new ScreenRect(
                (int)Math.Round(visLeft * dpiX),
                (int)Math.Round(drawTop * dpiY),
                (int)Math.Round(visRight * dpiX),
                (int)Math.Round(drawBottom * dpiY));

            _effects.UpdateDwmThumbnail(binding.ThumbHandle, destPx, opacity: syncedOpacity, sourceRectPx: srcCrop);
        }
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
                UnregisterAllDwmThumbnails();
                Hide();
            }
        });
    }

    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _input.SwitcherInput -= OnSwitcherInput;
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

    private sealed record CardSlot(Border Root, Border PreviewHost, WorkspaceWindowInfo Window, bool UseLiveDwm);
    private sealed record DwmThumbBinding(nint ThumbHandle, Border Host, int SourceWidth, int SourceHeight);
}
