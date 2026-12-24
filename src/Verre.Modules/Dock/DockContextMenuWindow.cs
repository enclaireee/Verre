using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Verre.Core.Contracts;
using Verre.Core.Physics;
using Verre.DesignSystem.Controls;
using Verre.DesignSystem.Motion;

namespace Verre.Modules.Dock;

/// <summary>
/// Tahoe Liquid Rim glass context menu and multi-window picker anchored cleanly above a Dock icon.
/// Backed by real Windows 11 DWM Acrylic blur, exact 8px DWMWCP_ROUND concentric geometry,
/// unified VerreIcons vector graphics, full keyboard navigation (Up/Down/Enter/Esc), and 120Hz spring physics.
/// </summary>
internal sealed class DockContextMenuWindow : AcrylicGlassWindow
{
    private readonly SpringHost _springHost = new();
    private readonly DampedSpring _openSpring = new(0.0, SpringConfig.FlyoutOpen);
    private readonly Action _onDismissed;
    private readonly List<(Button Button, Action Action)> _navRows = new();
    private int _selectedNavIndex = -1;
    private bool _isClosing;

    public DockContextMenuWindow(
        DockAppInfo app,
        BitmapSource? iconBitmap,
        bool canMoveLeft,
        bool canMoveRight,
        Action<nint> onActivateWindow,
        Action<nint> onCloseWindow,
        Action onLaunchNew,
        Action onTogglePin,
        Action<int>? onReorderPinned,
        Action onCloseAll,
        Action onDismissed,
        bool respectReduceMotion)
    {
        _onDismissed = onDismissed;
        _springHost.RespectReduceMotion = respectReduceMotion;

        DarkAcrylicAlpha = 228;
        LightAcrylicAlpha = 238;
        DarkVeilAlpha = 84;
        LightVeilAlpha = 68;
        GlassCornerRadius = new CornerRadius(8);
        SizeToContent = SizeToContent.WidthAndHeight;
        MinWidth = 232;
        MaxWidth = 296;
        Opacity = 0;

        var stack = new StackPanel();

        // 1. Header: Icon + Name + Status pill
        var header = new Grid { Margin = new Thickness(6, 2, 6, 8) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        if (iconBitmap is not null)
        {
            var img = new Image
            {
                Source = iconBitmap,
                Width = 18,
                Height = 18,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            header.Children.Add(img);
        }

        var nameText = new TextBlock
        {
            Text = app.Name,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        nameText.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
        nameText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        Grid.SetColumn(nameText, 1);
        header.Children.Add(nameText);

        string statusLabel = app.IsRunningOnOtherWorkspace && app.OtherWorkspaceIndex is int ws
            ? $"W{ws}"
            : app.IsRunning
                ? (app.WindowHandles.Count > 1 ? $"{app.WindowHandles.Count} open" : (app.IsFocused ? "Active" : "Running"))
                : "Pinned";

        var statusText = new TextBlock
        {
            Text = statusLabel,
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        statusText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        statusText.SetResourceReference(TextBlock.ForegroundProperty, app.IsFocused ? "AccentBrush" : "TextMutedBrush");

        var statusPill = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = statusText
        };
        statusPill.SetResourceReference(Border.BackgroundProperty, app.IsFocused ? "AccentSoftFill" : "SubtleControlFill");
        Grid.SetColumn(statusPill, 2);
        header.Children.Add(statusPill);
        stack.Children.Add(header);

        // 2. Open windows list
        if (app.Windows is { Count: > 0 } windows)
        {
            stack.Children.Add(VerreUiChrome.MakeHairlineDivider(verticalMargin: 4, horizontalMargin: 6));
            int shown = Math.Min(windows.Count, 6);
            for (int i = 0; i < shown; i++)
            {
                var win = windows[i];
                stack.Children.Add(BuildWindowRow(win, onActivateWindow, onCloseWindow));
            }
            if (windows.Count > shown)
            {
                var more = new TextBlock
                {
                    Text = $"+{windows.Count - shown} more windows",
                    FontSize = 10.5,
                    Margin = new Thickness(8, 4, 8, 4)
                };
                more.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
                more.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
                stack.Children.Add(more);
            }
        }

        stack.Children.Add(VerreUiChrome.MakeHairlineDivider(verticalMargin: 4, horizontalMargin: 6));

        // 3. Core app actions (unified VerreIcons)
        stack.Children.Add(BuildActionRow(VerreIcons.ExternalWindow, $"New {app.Name} Window", () =>
        {
            AnimateDismiss();
            onLaunchNew();
        }));

        stack.Children.Add(BuildActionRow(
            app.IsPinned ? VerreIcons.Unpin : VerreIcons.Pin,
            app.IsPinned ? "Unpin from Dock" : "Pin to Dock",
            () =>
            {
                AnimateDismiss();
                onTogglePin();
            }));

        if (app.IsPinned && onReorderPinned is not null && (canMoveLeft || canMoveRight))
        {
            var reorderRow = new Grid { Margin = new Thickness(2, 4, 2, 2) };
            reorderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            reorderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
            reorderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var leftBtn = BuildCompactChip(VerreIcons.ChevronLeft, "Move Left", canMoveLeft, () =>
            {
                AnimateDismiss();
                onReorderPinned(-1);
            });
            Grid.SetColumn(leftBtn, 0);

            var rightBtn = BuildCompactChip(VerreIcons.ChevronRight, "Move Right", canMoveRight, () =>
            {
                AnimateDismiss();
                onReorderPinned(1);
            });
            Grid.SetColumn(rightBtn, 2);

            reorderRow.Children.Add(leftBtn);
            reorderRow.Children.Add(rightBtn);
            stack.Children.Add(reorderRow);
        }

        if (app.IsRunning || app.IsRunningOnOtherWorkspace)
        {
            stack.Children.Add(VerreUiChrome.MakeHairlineDivider(verticalMargin: 4, horizontalMargin: 6));
            stack.Children.Add(BuildActionRow(
                VerreIcons.Close,
                app.WindowHandles.Count > 1 ? $"Close All ({app.WindowHandles.Count})" : "Quit Window",
                () =>
                {
                    AnimateDismiss();
                    onCloseAll();
                },
                isDanger: true));
        }

        SetGlassContent(stack, new Thickness(8));

        PreviewKeyDown += OnMenuKeyDown;
        Deactivated += (_, _) => AnimateDismiss();
    }

    private void OnMenuKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            AnimateDismiss();
            return;
        }

        if (_navRows.Count == 0) return;

        if (e.Key == Key.Down)
        {
            e.Handled = true;
            _selectedNavIndex = (_selectedNavIndex + 1) % _navRows.Count;
            UpdateNavHighlight();
        }
        else if (e.Key == Key.Up)
        {
            e.Handled = true;
            _selectedNavIndex = _selectedNavIndex <= 0 ? _navRows.Count - 1 : _selectedNavIndex - 1;
            UpdateNavHighlight();
        }
        else if ((e.Key == Key.Enter || e.Key == Key.Space) && _selectedNavIndex >= 0 && _selectedNavIndex < _navRows.Count)
        {
            e.Handled = true;
            _navRows[_selectedNavIndex].Action();
        }
    }

    private void UpdateNavHighlight()
    {
        for (int i = 0; i < _navRows.Count; i++)
        {
            if (i == _selectedNavIndex)
                _navRows[i].Button.SetResourceReference(Control.BackgroundProperty, "HoverPillFill");
            else
                _navRows[i].Button.Background = Brushes.Transparent;
        }
    }

    public void ShowAnchoredAbove(double anchorCenterXDip, double dockTopDip)
    {
        _isClosing = false;
        Opacity = 0.01;
        Show();
        RefreshAcrylicBackdrop();
        UpdateLayout();

        var mon = WindowEffectsBridge.Current?.GetPrimaryMonitor();
        double scale = mon is not null ? Math.Max(0.5, mon.DpiScale) : 1.0;
        double minLeft = mon is not null ? (mon.BoundsPx.Left / scale) + 8 : 8;
        double maxRight = mon is not null ? ((mon.BoundsPx.Left + mon.BoundsPx.Width) / scale) - 8 : SystemParameters.PrimaryScreenWidth - 8;
        double minTop = mon is not null ? (mon.WorkAreaPx.Top / scale) + 8 : 40;

        double w = ActualWidth > 0 ? ActualWidth : 240;
        double h = ActualHeight > 0 ? ActualHeight : 160;

        Left = Math.Round(Math.Clamp(anchorCenterXDip - (w / 2.0), minLeft, Math.Max(minLeft, maxRight - w)));
        Top = Math.Round(Math.Max(minTop, dockTopDip - h - 8));

        ForceForegroundActivate();

        _openSpring.SnapTo(0.0);
        ApplySpringPresence(0.0, slideDistanceDip: 8.0, minScale: 0.968);
        _springHost.Animate(
            _openSpring,
            target: 1.0,
            onUpdate: p => ApplySpringPresence(p, slideDistanceDip: 8.0, minScale: 0.968),
            config: SpringConfig.FlyoutOpen);
    }

    public void AnimateDismiss()
    {
        if (_isClosing)
            return;

        _isClosing = true;
        _springHost.Animate(
            _openSpring,
            target: 0.0,
            onUpdate: p => ApplySpringPresence(p, slideDistanceDip: 6.0, minScale: 0.972),
            config: SpringConfig.FlyoutClose,
            onCompleted: () =>
            {
                try { Close(); } catch { }
            });
    }

    protected override void OnClosed(EventArgs e)
    {
        _springHost.Dispose();
        _onDismissed();
        base.OnClosed(e);
    }

    private UIElement BuildWindowRow(DockWindowItem win, Action<nint> onActivate, Action<nint> onClose)
    {
        var rowGrid = new Grid();
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var focusDot = new Border
        {
            Width = 6,
            Height = 6,
            CornerRadius = new CornerRadius(3),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = win.IsFocused ? 1.0 : win.IsMinimized ? 0.25 : 0.5
        };
        focusDot.SetResourceReference(Border.BackgroundProperty, win.IsFocused ? "AccentBrush" : "TextSecondaryBrush");

        var title = new TextBlock
        {
            Text = win.Title,
            FontSize = 12,
            FontWeight = win.IsFocused ? FontWeights.SemiBold : FontWeights.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = win.IsMinimized ? 0.62 : 1.0
        };
        title.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        var leftContent = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(focusDot, System.Windows.Controls.Dock.Left);
        leftContent.Children.Add(focusDot);
        leftContent.Children.Add(title);

        Action activateAct = () =>
        {
            AnimateDismiss();
            onActivate(win.Handle);
        };

        var focusBtn = new Button
        {
            Content = leftContent,
            Padding = new Thickness(8, 6, 6, 6),
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        focusBtn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidRowButtonStyle");
        focusBtn.Click += (_, _) => activateAct();
        _navRows.Add((focusBtn, activateAct));
        Grid.SetColumn(focusBtn, 0);

        var closeBtn = new Button
        {
            Content = VerreIcons.Create(VerreIcons.Close, 10, "TextMutedBrush"),
            Width = 24,
            Height = 24,
            Padding = new Thickness(0),
            Margin = new Thickness(2, 0, 0, 0),
            ToolTip = "Close window"
        };
        closeBtn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
        closeBtn.Click += (_, e) =>
        {
            e.Handled = true;
            AnimateDismiss();
            onClose(win.Handle);
        };
        Grid.SetColumn(closeBtn, 1);

        rowGrid.Children.Add(focusBtn);
        rowGrid.Children.Add(closeBtn);
        return rowGrid;
    }

    private Button BuildActionRow(string iconPath, string label, Action onClick, bool isDanger = false)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var icon = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = VerreIcons.Create(iconPath, 13, isDanger ? "StateDangerBrush" : "TextSecondaryBrush")
        };

        var text = new TextBlock
        {
            Text = label,
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center
        };
        text.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        text.SetResourceReference(TextBlock.ForegroundProperty, isDanger ? "StateDangerBrush" : "TextPrimaryBrush");
        Grid.SetColumn(text, 1);

        grid.Children.Add(icon);
        grid.Children.Add(text);

        var btn = new Button
        {
            Content = grid,
            Padding = new Thickness(8, 6, 8, 6),
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        btn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidRowButtonStyle");
        btn.Click += (_, _) => onClick();
        _navRows.Add((btn, onClick));
        return btn;
    }

    private static Button BuildCompactChip(string iconPath, string label, bool enabled, Action onClick)
    {
        var sp = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var icon = new Border
        {
            Margin = new Thickness(0, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = VerreIcons.Create(iconPath, 11, "TextSecondaryBrush")
        };

        var text = new TextBlock
        {
            Text = label,
            FontSize = 11,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center
        };
        text.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        sp.Children.Add(icon);
        sp.Children.Add(text);

        var btn = new Button
        {
            Content = sp,
            Padding = new Thickness(8, 5, 8, 5),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            IsEnabled = enabled
        };
        btn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidRowButtonStyle");
        btn.SetResourceReference(Control.BackgroundProperty, "SubtleControlFill");
        btn.Click += (_, _) => onClick();
        return btn;
    }
}
