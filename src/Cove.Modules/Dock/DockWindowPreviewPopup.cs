using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Cove.Core.Contracts;
using Cove.Core.Dock;
using Cove.Core.Physics;
using Cove.DesignSystem.Controls;
using Cove.DesignSystem.Motion;

namespace Cove.Modules.Dock;

/// <summary>
/// Live DWM window preview popup anchored above a hovered Dock icon.
/// Features:
/// - Up to 5 live DwmRegisterThumbnail window cards (with clean fallback for minimized/cloaked windows)
/// - Click to focus, hover × to close
/// - Drag any preview card out to reposition that window anywhere (including across monitors); Esc cancels
/// - Inline SMTC media transport controls (Prev / Play-Pause / Next) when the hovered app owns active media
/// </summary>
public sealed class DockWindowPreviewPopup : AcrylicGlassWindow, IDisposable
{
    private const double CardWidth = 196;
    private const double CardHeight = 138;
    private const double PreviewWidth = 184;
    private const double PreviewHeight = 104;
    private const double CardGap = 8;
    private const double OuterPad = 10;
    private const double MediaBarHeight = 40;
    private const int MaxPreviewCards = 5;

    private readonly IWindowEffectsService _effects;
    private readonly IRunningAppsService _runningApps;
    private readonly IMediaService _media;
    private readonly IBitmapIconCache _iconCache;
    private readonly Action _onPointerEntered;
    private readonly Action _onPointerLeft;
    private readonly Action _onDismissed;

    private readonly SpringHost _springHost = new();
    private readonly DampedSpring _presenceSpring = new(0, SpringConfig.FlyoutOpen);

    private readonly StackPanel _rootStack;
    private readonly StackPanel _cardsStrip;
    private readonly Border _mediaDivider;
    private readonly Grid _mediaBar;
    private readonly TextBlock _mediaTitleText;
    private readonly TextBlock _mediaSubText;
    private readonly Border _playPauseIconHost;

    private readonly List<PreviewCardBinding> _cardBindings = new();
    private readonly List<DwmThumbSlot> _thumbs = new();

    private DockAppInfo? _currentApp;
    private bool _enableMediaControls;
    private bool _isShowing;
    private bool _isDismissing;
    private bool _disposed;
    private double _currentPresence01;

    // Drag-preview-to-move-window state
    private PreviewCardBinding? _dragCandidate;
    private bool _isHaulingWindow;
    private Point _dragStartScreenDip;
    private Window? _haulGhostWindow;
    private TextBlock? _haulGhostLabel;

    public bool IsHauling => _isHaulingWindow;
    public string? CurrentAppKey => _currentApp is null ? null : $"{_currentApp.Id}|{_currentApp.ExecutablePath}";

    public DockWindowPreviewPopup(
        IWindowEffectsService effects,
        IRunningAppsService runningApps,
        IMediaService media,
        IBitmapIconCache iconCache,
        Action onPointerEntered,
        Action onPointerLeft,
        Action onDismissed,
        bool respectReduceMotion)
    {
        _effects = effects;
        _runningApps = runningApps;
        _media = media;
        _iconCache = iconCache;
        _onPointerEntered = onPointerEntered;
        _onPointerLeft = onPointerLeft;
        _onDismissed = onDismissed;
        _springHost.RespectReduceMotion = respectReduceMotion;

        ApplyNoActivateStyle = true;
        DarkAcrylicAlpha = 234;
        LightAcrylicAlpha = 242;
        DarkVeilAlpha = 112;
        LightVeilAlpha = 96;
        GlassCornerRadius = new CornerRadius(10);
        Opacity = 0;

        _cardsStrip = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        _mediaDivider = new Border
        {
            Height = 1,
            Margin = new Thickness(0, 8, 0, 8),
            Visibility = Visibility.Collapsed,
            SnapsToDevicePixels = true
        };
        _mediaDivider.SetResourceReference(Border.BackgroundProperty, "DividerBrush");

        // Inline SMTC Media Controls row
        _mediaBar = new Grid
        {
            Height = MediaBarHeight - 10,
            Visibility = Visibility.Collapsed
        };
        _mediaBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _mediaBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var mediaMeta = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 10, 0) };
        _mediaTitleText = new TextBlock
        {
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _mediaTitleText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _mediaTitleText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        _mediaSubText = new TextBlock
        {
            FontSize = 10,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _mediaSubText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _mediaSubText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        mediaMeta.Children.Add(_mediaTitleText);
        mediaMeta.Children.Add(_mediaSubText);
        _mediaBar.Children.Add(mediaMeta);

        var transport = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        transport.Children.Add(MakeTransportBtn(CoveIcons.PrevFilled, "Previous", () => _ = _media.PreviousAsync()));
        _playPauseIconHost = new Border
        {
            Child = CoveIcons.Create(CoveIcons.PlayFilled, 11.5, "TextPrimaryBrush", filled: true)
        };
        var playBtn = WrapTransportBtn(_playPauseIconHost, "Play / Pause", () => _ = _media.TogglePlayPauseAsync());
        transport.Children.Add(playBtn);
        transport.Children.Add(MakeTransportBtn(CoveIcons.NextFilled, "Next", () => _ = _media.NextAsync()));

        Grid.SetColumn(transport, 1);
        _mediaBar.Children.Add(transport);

        _rootStack = new StackPanel { Orientation = Orientation.Vertical };
        _rootStack.Children.Add(_cardsStrip);
        _rootStack.Children.Add(_mediaDivider);
        _rootStack.Children.Add(_mediaBar);

        SetGlassContent(_rootStack, new Thickness(OuterPad));

        MouseEnter += (_, _) => _onPointerEntered();
        MouseLeave += (_, _) =>
        {
            if (!_isHaulingWindow)
                _onPointerLeft();
        };

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CancelHaul();
                AnimateClose();
            }
        };

        _media.MediaChanged += OnMediaChanged;
    }

    public void ShowForApp(DockAppInfo app, double anchorCenterXDip, double dockTopDip, bool enableMediaControls)
    {
        if (_disposed) return;

        _currentApp = app;
        _enableMediaControls = enableMediaControls;
        _isDismissing = false;

        UnregisterAllThumbnails();
        _cardBindings.Clear();
        _cardsStrip.Children.Clear();

        var windows = app.Windows is { Count: > 0 }
            ? app.Windows.Take(MaxPreviewCards).ToList()
            : app.WindowHandles.Take(MaxPreviewCards)
                .Select(h => new DockWindowItem(h, app.Name, app.IsFocused, false))
                .ToList();

        if (windows.Count == 0)
        {
            AnimateClose();
            return;
        }

        for (int i = 0; i < windows.Count; i++)
        {
            var card = BuildPreviewCard(app, windows[i], isLast: i == windows.Count - 1);
            _cardsStrip.Children.Add(card.Root);
            _cardBindings.Add(card);
        }

        bool showMedia = RefreshMediaBar(app, _media.Current);

        double stripW = (windows.Count * CardWidth) + (Math.Max(0, windows.Count - 1) * CardGap);
        double desiredW = Math.Max(220, stripW + (OuterPad * 2) + 2);
        double desiredH = CardHeight + (OuterPad * 2) + 2 + (showMedia ? MediaBarHeight + 7 : 0);

        // Clamp horizontally to primary monitor bounds
        var mon = _effects.GetPrimaryMonitor();
        double scale = Math.Max(0.5, mon.DpiScale);
        double monLeft = mon.BoundsPx.Left / scale;
        double monRight = mon.BoundsPx.Right / scale;
        double left = Math.Clamp(anchorCenterXDip - (desiredW / 2.0), monLeft + 8, Math.Max(monLeft + 8, monRight - desiredW - 8));
        double top = Math.Max(8, dockTopDip - desiredH - 10);

        Width = desiredW;
        Height = desiredH;
        Left = Math.Round(left);
        Top = Math.Round(top);

        bool wasShowing = _isShowing && IsVisible;
        _isShowing = true;

        if (!wasShowing)
        {
            RefreshAcrylicBackdrop();
            Opacity = 0;
            Show();
        }

        UpdateLayout();
        RegisterAllThumbnails();

        if (!wasShowing)
        {
            _currentPresence01 = 0;
            _presenceSpring.SnapTo(0);
            ApplySpringPresence(0, slideDistanceDip: 6, minScale: 0.975);
            UpdateAllThumbnailRects();

            _springHost.Animate(_presenceSpring, 1.0, p =>
            {
                _currentPresence01 = Math.Clamp(p, 0.0, 1.0);
                ApplySpringPresence(p, slideDistanceDip: 6, minScale: 0.975);
                UpdateAllThumbnailRects();
            }, SpringConfig.FlyoutOpen);
        }
        else
        {
            _currentPresence01 = 1.0;
            Opacity = 1.0;
            UpdateAllThumbnailRects();
        }
    }

    public void AnimateClose()
    {
        if (_disposed || !_isShowing || _isDismissing)
            return;

        _isDismissing = true;
        CancelHaul();

        _springHost.Animate(_presenceSpring, 0.0, p =>
        {
            _currentPresence01 = Math.Clamp(p, 0.0, 1.0);
            ApplySpringPresence(p, slideDistanceDip: 4, minScale: 0.985);
            UpdateAllThumbnailRects();
        }, SpringConfig.FlyoutClose, onCompleted: () =>
        {
            if (_isDismissing)
            {
                _isShowing = false;
                _isDismissing = false;
                UnregisterAllThumbnails();
                Hide();
                _onDismissed();
            }
        });
    }

    private void OnMediaChanged(object? sender, MediaSnapshot snap)
    {
        if (_disposed || !_isShowing || _currentApp is null) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_disposed || !_isShowing || _currentApp is null) return;
            RefreshMediaBar(_currentApp, snap);
        });
    }

    private bool RefreshMediaBar(DockAppInfo app, MediaSnapshot snap)
    {
        bool match = _enableMediaControls && DockMediaMatcher.Matches(app, snap);
        _mediaDivider.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
        _mediaBar.Visibility = match ? Visibility.Visible : Visibility.Collapsed;

        if (match)
        {
            _mediaTitleText.Text = string.IsNullOrWhiteSpace(snap.Title) ? app.Name : snap.Title;
            _mediaSubText.Text = string.IsNullOrWhiteSpace(snap.Artist) ? (snap.IsPlaying ? "Playing" : "Paused") : snap.Artist;
            _playPauseIconHost.Child = CoveIcons.Create(
                snap.IsPlaying ? CoveIcons.PauseFilled : CoveIcons.PlayFilled,
                11.5,
                "TextPrimaryBrush",
                filled: true);
        }

        return match;
    }

    private PreviewCardBinding BuildPreviewCard(DockAppInfo app, DockWindowItem win, bool isLast)
    {
        var root = new Border
        {
            Width = CardWidth,
            Height = CardHeight,
            Margin = new Thickness(0, 0, isLast ? 0 : CardGap, 0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(5),
            Cursor = Cursors.Hand,
            SnapsToDevicePixels = true
        };
        root.SetResourceReference(Border.BackgroundProperty, win.IsFocused ? "AccentSoftFill" : "GlassCardFill");
        root.SetResourceReference(Border.BorderBrushProperty, win.IsFocused ? "AccentBrush" : "DividerBrush");

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(22) });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(PreviewHeight) });

        // Top row: Window title + hover Close button
        var header = new Grid { Margin = new Thickness(2, 0, 0, 3) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleTxt = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(win.Title) ? app.Name : win.Title,
            FontSize = 11,
            FontWeight = win.IsFocused ? FontWeights.SemiBold : FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        titleTxt.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        titleTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        header.Children.Add(titleTxt);

        var closeIcon = CoveIcons.Create(CoveIcons.Close, 9.5, "TextSecondaryBrush", strokeThickness: 1.75);
        var closeBtn = new Border
        {
            Width = 18,
            Height = 18,
            Margin = new Thickness(4, 0, 0, 0),
            CornerRadius = new CornerRadius(4),
            Cursor = Cursors.Hand,
            ToolTip = "Close window",
            Opacity = 0.72,
            Child = closeIcon
        };
        closeBtn.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");
        closeBtn.MouseEnter += (_, _) =>
        {
            closeBtn.Opacity = 1.0;
            closeBtn.SetResourceReference(Border.BackgroundProperty, "StateDangerSoftFill");
            CoveIcons.SetBrushKey(closeIcon, "StateDangerBrush");
        };
        closeBtn.MouseLeave += (_, _) =>
        {
            closeBtn.Opacity = 0.72;
            closeBtn.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");
            CoveIcons.SetBrushKey(closeIcon, "TextSecondaryBrush");
        };
        closeBtn.MouseLeftButtonDown += (_, e) => e.Handled = true;
        closeBtn.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            _runningApps.CloseWindow(win.Handle);
            AnimateClose();
        };
        Grid.SetColumn(closeBtn, 1);
        header.Children.Add(closeBtn);
        grid.Children.Add(header);

        // Live DWM thumbnail stage + fallback icon
        var previewStage = new Border
        {
            Width = PreviewWidth,
            Height = PreviewHeight,
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            SnapsToDevicePixels = true
        };
        previewStage.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");
        previewStage.SetResourceReference(Border.BorderBrushProperty, "DividerBrush");
        CoveUiChrome.AttachRoundedClip(previewStage, 4);

        var fallbackPanel = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var iconImg = new Image { Width = 32, Height = 32, HorizontalAlignment = HorizontalAlignment.Center };
        RenderOptions.SetBitmapScalingMode(iconImg, BitmapScalingMode.HighQuality);
        if (_iconCache.TryGet(app.ExecutablePath, win.Handle, decodePx: 64, out var cached) && cached is not null)
            iconImg.Source = cached;
        fallbackPanel.Children.Add(iconImg);

        if (win.IsMinimized)
        {
            var minTxt = new TextBlock
            {
                Text = "Minimized",
                FontSize = 9.5,
                Margin = new Thickness(0, 4, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            minTxt.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
            minTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            fallbackPanel.Children.Add(minTxt);
        }

        previewStage.Child = fallbackPanel;
        Grid.SetRow(previewStage, 1);
        grid.Children.Add(previewStage);

        root.Child = grid;

        var binding = new PreviewCardBinding(root, previewStage, fallbackPanel, app, win);

        root.MouseEnter += (_, _) =>
        {
            if (!win.IsFocused)
                root.SetResourceReference(Border.BackgroundProperty, "HoverPillFill");
        };
        root.MouseLeave += (_, _) =>
        {
            if (!win.IsFocused)
                root.SetResourceReference(Border.BackgroundProperty, "GlassCardFill");
        };

        // Click to activate, or drag out (>14px) to haul & drop the window onto any screen position!
        root.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            _dragCandidate = binding;
            _isHaulingWindow = false;
            _dragStartScreenDip = PointToScreen(e.GetPosition(this));
            root.CaptureMouse();
        };

        root.MouseMove += (_, e) =>
        {
            if (!ReferenceEquals(_dragCandidate, binding) || e.LeftButton != MouseButtonState.Pressed)
                return;

            if (!_runningApps.TryGetCursorPositionPx(out int cx, out int cy))
                return;

            Point curScreen = PointToScreen(e.GetPosition(this));
            if (!_isHaulingWindow)
            {
                if (Math.Abs(curScreen.X - _dragStartScreenDip.X) < 14 &&
                    Math.Abs(curScreen.Y - _dragStartScreenDip.Y) < 14)
                {
                    return;
                }

                _isHaulingWindow = true;
                ShowHaulGhost(win.Title, cx, cy);
            }
            else
            {
                MoveHaulGhost(cx, cy);
            }
        };

        root.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            bool wasCandidate = ReferenceEquals(_dragCandidate, binding);
            bool wasHaul = _isHaulingWindow;
            _dragCandidate = null;
            _isHaulingWindow = false;
            if (root.IsMouseCaptured)
                root.ReleaseMouseCapture();
            CloseHaulGhost();

            if (!wasCandidate) return;

            if (wasHaul && _runningApps.TryGetCursorPositionPx(out int dropX, out int dropY))
            {
                // Ignore drops back onto the preview popup itself
                Point localPt = e.GetPosition(this);
                bool insidePopup = localPt.X >= 0 && localPt.X <= ActualWidth && localPt.Y >= 0 && localPt.Y <= ActualHeight;
                if (!insidePopup)
                    _runningApps.MoveWindowToScreenPoint(win.Handle, dropX, dropY);
                AnimateClose();
                return;
            }

            _runningApps.ActivateWindow(win.Handle);
            AnimateClose();
        };

        root.LostMouseCapture += (_, _) =>
        {
            if (ReferenceEquals(_dragCandidate, binding))
                CancelHaul();
        };

        return binding;
    }

    private void ShowHaulGhost(string windowTitle, int screenPxX, int screenPxY)
    {
        CloseHaulGhost();

        _haulGhostLabel = new TextBlock
        {
            Text = $"Move \"{windowTitle}\" here · Esc to cancel",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 220,
            VerticalAlignment = VerticalAlignment.Center
        };
        _haulGhostLabel.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _haulGhostLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        var pill = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1.5),
            Padding = new Thickness(12, 7, 12, 7),
            Child = _haulGhostLabel
        };
        pill.SetResourceReference(Border.BackgroundProperty, "TooltipFill");
        pill.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");

        _haulGhostWindow = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            Topmost = true,
            ShowInTaskbar = false,
            ShowActivated = false,
            SizeToContent = SizeToContent.WidthAndHeight,
            IsHitTestVisible = false,
            Content = pill
        };
        _haulGhostWindow.SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(_haulGhostWindow).Handle;
            if (h != 0)
                _effects.ApplyToolWindowStyle(h, noActivate: true, clickThrough: true);
        };
        _haulGhostWindow.Show();
        MoveHaulGhost(screenPxX, screenPxY);
    }

    private void MoveHaulGhost(int screenPxX, int screenPxY)
    {
        if (_haulGhostWindow is null) return;
        var mon = _effects.GetMonitorForCursor();
        double scale = Math.Max(0.5, mon.DpiScale);
        _haulGhostWindow.Left = (screenPxX / scale) + 14;
        _haulGhostWindow.Top = (screenPxY / scale) - 18;
    }

    private void CancelHaul()
    {
        if (_dragCandidate is { Root.IsMouseCaptured: true } dc)
            dc.Root.ReleaseMouseCapture();
        _dragCandidate = null;
        _isHaulingWindow = false;
        CloseHaulGhost();
    }

    private void CloseHaulGhost()
    {
        if (_haulGhostWindow is { } ghost)
        {
            _haulGhostWindow = null;
            _haulGhostLabel = null;
            try { ghost.Close(); } catch { }
        }
    }

    private static Border MakeTransportBtn(string iconPath, string tooltip, Action onClick)
    {
        var icon = CoveIcons.Create(iconPath, 11, "TextPrimaryBrush", filled: true);
        return WrapTransportBtn(icon, tooltip, onClick);
    }

    private static Border WrapTransportBtn(UIElement child, string tooltip, Action onClick)
    {
        var btn = new Border
        {
            Width = 26,
            Height = 26,
            Margin = new Thickness(3, 0, 0, 0),
            CornerRadius = new CornerRadius(6),
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            Child = child
        };
        btn.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");
        btn.MouseEnter += (_, _) => btn.SetResourceReference(Border.BackgroundProperty, "HoverPillFill");
        btn.MouseLeave += (_, _) => btn.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");
        btn.MouseLeftButtonDown += (_, e) => e.Handled = true;
        btn.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            onClick();
        };
        return btn;
    }

    private void RegisterAllThumbnails()
    {
        UnregisterAllThumbnails();
        nint destHwnd = new WindowInteropHelper(this).Handle;
        if (destHwnd == 0) return;

        foreach (var card in _cardBindings)
        {
            if (card.Window.IsMinimized || card.App.IsRunningOnOtherWorkspace)
            {
                card.Fallback.Visibility = Visibility.Visible;
                continue;
            }

            nint thumbId = _effects.RegisterDwmThumbnail(destHwnd, card.Window.Handle);
            if (thumbId != 0 && _effects.TryQueryDwmThumbnailSourceSize(thumbId, out int srcW, out int srcH) && srcW > 0 && srcH > 0)
            {
                card.Fallback.Visibility = Visibility.Collapsed;
                _thumbs.Add(new DwmThumbSlot(thumbId, card.PreviewHost, srcW, srcH));
            }
            else
            {
                if (thumbId != 0)
                    _effects.UnregisterDwmThumbnail(thumbId);
                card.Fallback.Visibility = Visibility.Visible;
            }
        }

        UpdateAllThumbnailRects();
    }

    private void UpdateAllThumbnailRects()
    {
        if (_thumbs.Count == 0 || !IsVisible) return;

        var source = PresentationSource.FromVisual(this);
        double dpiX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        double dpiY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
        byte op = (byte)Math.Round(Math.Clamp(_currentPresence01, 0.0, 1.0) * 255.0);

        for (int i = 0; i < _thumbs.Count; i++)
        {
            var slot = _thumbs[i];
            var host = slot.Host;
            if (!host.IsLoaded || host.ActualWidth <= 0 || host.ActualHeight <= 0 || op == 0)
            {
                _effects.UpdateDwmThumbnail(slot.ThumbHandle, new ScreenRect(0, 0, 1, 1), opacity: 0);
                continue;
            }

            Point tl = host.TransformToAncestor(this).Transform(new Point(0, 0));
            Point br = host.TransformToAncestor(this).Transform(new Point(host.ActualWidth, host.ActualHeight));

            double slotL = tl.X + 2;
            double slotT = tl.Y + 2;
            double slotW = Math.Max(1, (br.X - tl.X) - 4);
            double slotH = Math.Max(1, (br.Y - tl.Y) - 4);

            double aspect = Math.Min(slotW / slot.SourceWidth, slotH / slot.SourceHeight);
            double drawW = Math.Max(12, slot.SourceWidth * aspect);
            double drawH = Math.Max(12, slot.SourceHeight * aspect);
            double drawL = slotL + ((slotW - drawW) / 2.0);
            double drawT = slotT + ((slotH - drawH) / 2.0);

            var destPx = new ScreenRect(
                (int)Math.Round(drawL * dpiX),
                (int)Math.Round(drawT * dpiY),
                (int)Math.Round((drawL + drawW) * dpiX),
                (int)Math.Round((drawT + drawH) * dpiY));

            _effects.UpdateDwmThumbnail(slot.ThumbHandle, destPx, opacity: op);
        }
    }

    private void UnregisterAllThumbnails()
    {
        foreach (var t in _thumbs)
            _effects.UnregisterDwmThumbnail(t.ThumbHandle);
        _thumbs.Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _media.MediaChanged -= OnMediaChanged;
        CancelHaul();
        UnregisterAllThumbnails();
        _springHost.Dispose();
        if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
        {
            try { Dispatcher.Invoke(() => { if (IsLoaded) Close(); }); } catch { }
        }
    }

    private sealed record PreviewCardBinding(
        Border Root,
        Border PreviewHost,
        UIElement Fallback,
        DockAppInfo App,
        DockWindowItem Window);

    private sealed record DwmThumbSlot(
        nint ThumbHandle,
        Border Host,
        int SourceWidth,
        int SourceHeight);
}
