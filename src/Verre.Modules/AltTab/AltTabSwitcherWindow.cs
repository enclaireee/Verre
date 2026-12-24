using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Verre.Core.Config;
using Verre.Core.Contracts;
using Verre.Core.Physics;
using Verre.DesignSystem.Controls;
using Verre.DesignSystem.Motion;

namespace Verre.Modules.AltTab;

/// <summary>
/// Fluid Tahoe Glass Alt+Tab & Alt+` window switcher powered by hardware-accelerated
/// AcrylicGlassWindow, live 120Hz DwmRegisterThumbnail previews, and SpringHost selection gliding.
/// Current workspace by default; press Space to toggle All Workspaces, W to close, M to minimize,
/// or 1..9 to toss the highlighted window to another workspace.
/// </summary>
public sealed class AltTabSwitcherWindow : AcrylicGlassWindow, IDisposable
{
    private const double CardWidth = 224;
    private const double CardHeight = 178;
    private const double CardGap = 10;
    private const double PreviewWidth = 204;
    private const double PreviewHeight = 122;

    private readonly IWorkspaceService _workspaces;
    private readonly IWindowEffectsService _effects;
    private readonly IIconProvider _icons;
    private readonly ISettingsStore _settingsStore;
    private readonly IGlobalInputService _input;

    private readonly SpringHost _springHost = new();
    private readonly DampedSpring _haloXSpring = new(0, SpringConfig.SelectionGlide);
    private readonly DampedSpring _haloOpacitySpring = new(0, SpringConfig.SwitcherOpen);

    private readonly TextBlock _scopeTitle;
    private readonly TextBlock _scopeBadge;
    private readonly ScrollViewer _scroller;
    private readonly Canvas _cardsCanvas;
    private readonly Border _selectionHalo;
    private readonly TextBlock _emptyState;

    private readonly List<CardSlot> _cards = new();
    private readonly List<(nint ThumbHandle, Border Host, nint SourceHwnd)> _activeThumbs = new();

    private IReadOnlyList<WorkspaceWindowInfo> _windows = Array.Empty<WorkspaceWindowInfo>();
    private int _selectedIndex;
    private bool _showAllWorkspaces;
    private string? _sameAppFilterExe;
    private bool _isOpen;
    private bool _prewarmed;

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
        DarkAcrylicAlpha = 210;
        LightAcrylicAlpha = 224;
        GlassCornerRadius = new CornerRadius(8);
        Opacity = 0;

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Header: Active Workspace / Scope indicator + window count
        var header = new Grid { Margin = new Thickness(6, 2, 6, 10) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _scopeTitle = new TextBlock
        {
            Text = "Workspace 1",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        _scopeTitle.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
        _scopeTitle.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        _scopeBadge = new TextBlock
        {
            Text = "Space: All Workspaces",
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        };
        _scopeBadge.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _scopeBadge.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Typography.SetNumeralAlignment(_scopeBadge, FontNumeralAlignment.Tabular);
        Grid.SetColumn(_scopeBadge, 1);

        header.Children.Add(_scopeTitle);
        header.Children.Add(_scopeBadge);
        root.Children.Add(header);

        // Middle: horizontal card strip with spring-gliding Tahoe selection halo
        _cardsCanvas = new Canvas { Height = CardHeight + 8 };

        _selectionHalo = new Border
        {
            Width = CardWidth,
            Height = CardHeight,
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1.5),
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
            Text = "No open windows in this workspace · Press Space for all workspaces",
            FontSize = 12.5,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(24, 48, 24, 48),
            Visibility = Visibility.Collapsed
        };
        _emptyState.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

        var middleHost = new Grid();
        middleHost.Children.Add(_scroller);
        middleHost.Children.Add(_emptyState);
        Grid.SetRow(middleHost, 1);
        root.Children.Add(middleHost);

        // Footer: crisp Tahoe glass keycap legend
        var footer = VerreUiChrome.MakeKeycapLegend(
            ("Tab", "Next"),
            ("Space", "Scope"),
            ("W", "Close"),
            ("M", "Minimize"),
            ("1–9", "Move WS"),
            ("Esc", "Cancel"));
        footer.HorizontalAlignment = HorizontalAlignment.Center;
        footer.Margin = new Thickness(6, 10, 6, 2);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        SetGlassContent(root, new Thickness(14, 12, 14, 10));

        _input.SwitcherInput += OnSwitcherInput;
        _settingsStore.SettingsChanged += (_, s) =>
            Dispatcher.BeginInvoke(() => _springHost.RespectReduceMotion = s.Theme.RespectReduceMotion);
    }

    public void Prewarm()
    {
        if (_prewarmed) return;
        _prewarmed = true;
        _springHost.RespectReduceMotion = _settingsStore.Current.Theme.RespectReduceMotion;

        // Pre-create HWND offscreen so first Alt+Tab opens in <12ms
        Left = -10000;
        Top = -10000;
        Width = 640;
        Height = 260;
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
        RefreshAcrylicBackdrop();

        _windows = _workspaces.GetSwitcherWindows(_showAllWorkspaces, _sameAppFilterExe);
        if (_windows.Count == 0 && !_showAllWorkspaces)
        {
            // Smart fallback: if current workspace is empty, automatically show all workspaces!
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

        _haloOpacitySpring.SnapTo(0);
        ApplySpringPresence(0, slideDistanceDip: 10, minScale: 0.968);
        _springHost.Animate(_haloOpacitySpring, 1.0, p =>
        {
            ApplySpringPresence(p, slideDistanceDip: 10, minScale: 0.968);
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

        // Keep selection halo as child 0 in Canvas
        while (_cardsCanvas.Children.Count > 1)
            _cardsCanvas.Children.RemoveAt(1);

        int activeWs = _workspaces.ActiveWorkspace;
        if (!string.IsNullOrWhiteSpace(_sameAppFilterExe))
        {
            string appLabel = _windows.FirstOrDefault()?.AppName ?? "App";
            _scopeTitle.Text = $"{appLabel} Windows";
            _scopeBadge.Text = $"{_windows.Count} window(s) · Space: All";
        }
        else if (_showAllWorkspaces)
        {
            _scopeTitle.Text = "All Workspaces";
            _scopeBadge.Text = $"{_windows.Count} window(s) · Space: Workspace {activeWs}";
        }
        else
        {
            _scopeTitle.Text = $"Workspace {activeWs}";
            _scopeBadge.Text = $"{_windows.Count} window(s) · Space: All Workspaces";
        }

        if (_windows.Count == 0)
        {
            _emptyState.Visibility = Visibility.Visible;
            _selectionHalo.Opacity = 0;
            ResizeAndCenter(cardCount: 2);
            return;
        }

        _emptyState.Visibility = Visibility.Collapsed;
        _selectionHalo.Opacity = 1;

        double x = 4;
        for (int i = 0; i < _windows.Count; i++)
        {
            int idx = i;
            var win = _windows[i];
            var slot = BuildCard(win, idx);
            Canvas.SetLeft(slot.Root, x);
            Canvas.SetTop(slot.Root, 4);
            _cardsCanvas.Children.Add(slot.Root);
            _cards.Add(slot);
            x += CardWidth + CardGap;
        }

        _cardsCanvas.Width = Math.Max(CardWidth + 8, x - CardGap + 4);
        ResizeAndCenter(_windows.Count);
        MoveSelectionHalo(animate: animateSelection);
    }

    private void ResizeAndCenter(int cardCount)
    {
        var mon = _effects.GetMonitorForCursor();
        double maxWinW = Math.Max(520, (mon.WorkAreaPx.Width / Math.Max(0.5, mon.DpiScale)) * 0.86);
        double desiredW = Math.Clamp((Math.Max(1, cardCount) * (CardWidth + CardGap)) + 34, 420, maxWinW);
        double desiredH = CardHeight + 92;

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
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(9, 8, 9, 8),
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent
        };

        var stack = new Grid();
        stack.RowDefinitions.Add(new RowDefinition { Height = new GridLength(PreviewHeight) });
        stack.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Thumbnail preview frame
        var previewBorder = new Border
        {
            Width = PreviewWidth,
            Height = PreviewHeight,
            CornerRadius = new CornerRadius(8),
            ClipToBounds = true,
            BorderThickness = new Thickness(1)
        };
        previewBorder.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");
        previewBorder.SetResourceReference(Border.BorderBrushProperty, "DividerBrush");

        var previewOverlay = new Grid();

        // Fallback image (cached pre-cloak PNG or crisp centered app icon)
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
                var bigIconBmp = BitmapHelper.FromBytes(_icons.GetAppIconPng(win.ExecutablePath, win.Handle), decodePixelWidth: 96);
                if (bigIconBmp is not null)
                {
                    var bigIcon = new Image
                    {
                        Source = bigIconBmp,
                        Width = 44,
                        Height = 44,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    RenderOptions.SetBitmapScalingMode(bigIcon, BitmapScalingMode.HighQuality);
                    previewOverlay.Children.Add(bigIcon);
                }
            }
        }

        // Workspace badge on top-right when viewing all workspaces or sticky windows
        if (_showAllWorkspaces || win.IsSticky || win.IsMinimized)
        {
            string badgeText = win.IsSticky ? "PIN" : win.IsMinimized ? "MIN" : $"W{win.WorkspaceIndex}";
            var badge = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 5, 5, 0),
                Padding = new Thickness(5, 1.5, 5, 1.5),
                CornerRadius = new CornerRadius(5),
                Background = new SolidColorBrush(Color.FromArgb(185, 14, 16, 22))
            };
            var badgeLbl = new TextBlock
            {
                Text = badgeText,
                FontSize = 9.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(236, 240, 248))
            };
            Typography.SetNumeralAlignment(badgeLbl, FontNumeralAlignment.Tabular);
            badge.Child = badgeLbl;
            previewOverlay.Children.Add(badge);
        }

        previewBorder.Child = previewOverlay;
        stack.Children.Add(previewBorder);

        // Footer row: app icon + app name + window title
        var footerGrid = new Grid { Margin = new Thickness(2, 7, 2, 0) };
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var iconBmp = BitmapHelper.FromBytes(_icons.GetAppIconPng(win.ExecutablePath, win.Handle), decodePixelWidth: 40);
        if (iconBmp is not null)
        {
            var iconImg = new Image
            {
                Source = iconBmp,
                Width = 17,
                Height = 17,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            RenderOptions.SetBitmapScalingMode(iconImg, BitmapScalingMode.HighQuality);
            footerGrid.Children.Add(iconImg);
        }

        var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var titleBlock = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(win.WindowTitle) ? win.AppName : win.WindowTitle,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        titleBlock.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        titleBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        var appSub = new TextBlock
        {
            Text = win.AppName,
            FontSize = 10,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 1, 0, 0)
        };
        appSub.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        appSub.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        textStack.Children.Add(titleBlock);
        textStack.Children.Add(appSub);
        Grid.SetColumn(textStack, 1);
        footerGrid.Children.Add(textStack);

        Grid.SetRow(footerGrid, 1);
        stack.Children.Add(footerGrid);

        root.Child = stack;

        root.MouseEnter += (_, _) =>
        {
            if (_isOpen && _selectedIndex != index)
            {
                _selectedIndex = index;
                MoveSelectionHalo(animate: true);
            }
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

    private void StepSelection(int delta)
    {
        if (_windows.Count == 0) return;
        _selectedIndex = (_selectedIndex + delta + _windows.Count) % _windows.Count;
        MoveSelectionHalo(animate: true);
    }

    private void MoveSelectionHalo(bool animate)
    {
        if (_selectedIndex < 0 || _selectedIndex >= _cards.Count)
            return;

        double targetX = 4 + (_selectedIndex * (CardWidth + CardGap));

        // Keep selected card comfortably centered in ScrollViewer when >5 windows are open
        double viewportW = _scroller.ViewportWidth > 0 ? _scroller.ViewportWidth : Width - 28;
        double desiredScroll = Math.Max(0, targetX + (CardWidth / 2.0) - (viewportW / 2.0));
        _scroller.ScrollToHorizontalOffset(desiredScroll);

        if (!animate)
        {
            _haloXSpring.SnapTo(targetX);
            Canvas.SetLeft(_selectionHalo, targetX);
            return;
        }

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
                _activeThumbs.Add((thumbId, slot.PreviewHost, slot.Window.Handle));
        }

        UpdateAllDwmThumbnailRects();
    }

    private void UpdateAllDwmThumbnailRects()
    {
        if (_activeThumbs.Count == 0 || !IsVisible) return;

        var source = PresentationSource.FromVisual(this);
        double dpiX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        double dpiY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;

        // Compute visible scroll viewport bounds inside the window so scrolled-out thumbnails stay clipped
        var scrollerOrigin = _scroller.TransformToAncestor(this).Transform(new Point(0, 0));
        double clipLeftDip = scrollerOrigin.X;
        double clipRightDip = scrollerOrigin.X + (_scroller.ActualWidth > 0 ? _scroller.ActualWidth : Width);

        foreach (var (thumbId, host, _) in _activeThumbs)
        {
            if (!host.IsLoaded || host.ActualWidth <= 0 || host.ActualHeight <= 0)
                continue;

            Point topLeftDip = host.TransformToAncestor(this).Transform(new Point(0, 0));
            double rightDip = topLeftDip.X + host.ActualWidth;

            // Hide thumbnails scrolled outside the visible strip
            if (rightDip < clipLeftDip + 2 || topLeftDip.X > clipRightDip - 2)
            {
                _effects.UpdateDwmThumbnail(thumbId, new ScreenRect(0, 0, 1, 1), opacity: 0);
                continue;
            }

            // Preserve natural window aspect ratio inside the card preview frame
            double slotW = host.ActualWidth - 4;
            double slotH = host.ActualHeight - 4;
            double drawW = slotW;
            double drawH = slotH;

            if (_effects.TryQueryDwmThumbnailSourceSize(thumbId, out int srcW, out int srcH) && srcW > 0 && srcH > 0)
            {
                double scale = Math.Min(slotW / srcW, slotH / srcH);
                drawW = Math.Max(16, srcW * scale);
                drawH = Math.Max(16, srcH * scale);
            }

            double offsetX = topLeftDip.X + 2 + ((slotW - drawW) / 2.0);
            double offsetY = topLeftDip.Y + 2 + ((slotH - drawH) / 2.0);

            var rectPx = new ScreenRect(
                (int)Math.Round(offsetX * dpiX),
                (int)Math.Round(offsetY * dpiY),
                (int)Math.Round((offsetX + drawW) * dpiX),
                (int)Math.Round((offsetY + drawH) * dpiY));

            _effects.UpdateDwmThumbnail(thumbId, rectPx, opacity: 255);
        }
    }

    private void UnregisterAllDwmThumbnails()
    {
        foreach (var (thumbId, _, _) in _activeThumbs)
            _effects.UnregisterDwmThumbnail(thumbId);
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
        UnregisterAllDwmThumbnails();

        _springHost.Animate(_haloOpacitySpring, 0.0, p =>
        {
            ApplySpringPresence(p, slideDistanceDip: 6, minScale: 0.975);
        }, SpringConfig.SwitcherClose, onCompleted: () =>
        {
            if (!_isOpen) Hide();
        });
    }

    public void Dispose()
    {
        _input.SwitcherInput -= OnSwitcherInput;
        UnregisterAllDwmThumbnails();
        _springHost.Dispose();
        Dispatcher.Invoke(() =>
        {
            if (IsLoaded) Close();
        });
    }

    private sealed record CardSlot(Border Root, Border PreviewHost, WorkspaceWindowInfo Window, bool UseLiveDwm);
}
