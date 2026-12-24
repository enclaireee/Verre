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
/// Backed by real Windows 11 DWM Acrylic blur and 120Hz damped spring rise/retract animations.
/// Replaces the clunky unstyled Win32/WPF default white ContextMenu.
/// </summary>
internal sealed class DockContextMenuWindow : AcrylicGlassWindow
{
    private readonly SpringHost _springHost = new();
    private readonly DampedSpring _openSpring = new(0.0, SpringConfig.FlyoutOpen);
    private readonly Action _onDismissed;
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
        DarkVeilAlpha = 88;
        LightVeilAlpha = 72;
        GlassCornerRadius = new CornerRadius(10);
        SizeToContent = SizeToContent.WidthAndHeight;
        MinWidth = 224;
        MaxWidth = 288;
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
            FontSize = 12.5,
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
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center
        };
        statusText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        statusText.SetResourceReference(TextBlock.ForegroundProperty, app.IsFocused ? "AccentBrush" : "TextMutedBrush");

        var statusPill = new Border
        {
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(5.5, 1.5, 5.5, 1.5),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = statusText
        };
        statusPill.SetResourceReference(Border.BackgroundProperty, app.IsFocused ? "AccentSoftFill" : "SubtleControlFill");
        Grid.SetColumn(statusPill, 2);
        header.Children.Add(statusPill);
        stack.Children.Add(header);

        // 2. Open windows list (lets user jump to or close any specific window!)
        if (app.Windows is { Count: > 0 } windows)
        {
            stack.Children.Add(MakeDivider());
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
                    Margin = new Thickness(10, 2, 10, 4)
                };
                more.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
                more.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
                stack.Children.Add(more);
            }
        }

        stack.Children.Add(MakeDivider());

        // 3. Core app actions
        stack.Children.Add(BuildActionRow("\uE8A7", $"New {app.Name} Window", () =>
        {
            AnimateDismiss();
            onLaunchNew();
        }));

        stack.Children.Add(BuildActionRow(
            app.IsPinned ? "\uE77A" : "\uE718",
            app.IsPinned ? "Unpin from Dock" : "Pin to Dock",
            () =>
            {
                AnimateDismiss();
                onTogglePin();
            }));

        // Quick reorder chips for pinned apps (complements direct drag-to-reorder)
        if (app.IsPinned && onReorderPinned is not null && (canMoveLeft || canMoveRight))
        {
            var reorderRow = new Grid { Margin = new Thickness(2, 3, 2, 2) };
            reorderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            reorderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
            reorderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var leftBtn = BuildCompactChip("\uE76B", "Move Left", canMoveLeft, () =>
            {
                AnimateDismiss();
                onReorderPinned(-1);
            });
            Grid.SetColumn(leftBtn, 0);

            var rightBtn = BuildCompactChip("\uE76C", "Move Right", canMoveRight, () =>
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
            stack.Children.Add(MakeDivider());
            stack.Children.Add(BuildActionRow(
                "\uE8BB",
                app.WindowHandles.Count > 1 ? $"Close All ({app.WindowHandles.Count})" : "Quit Window",
                () =>
                {
                    AnimateDismiss();
                    onCloseAll();
                },
                isDanger: true));
        }

        SetGlassContent(stack, new Thickness(6));

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                AnimateDismiss();
            }
        };

        Deactivated += (_, _) => AnimateDismiss();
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

        double w = ActualWidth > 0 ? ActualWidth : 236;
        double h = ActualHeight > 0 ? ActualHeight : 160;

        Left = Math.Round(Math.Clamp(anchorCenterXDip - (w / 2.0), minLeft, Math.Max(minLeft, maxRight - w)));
        Top = Math.Round(Math.Max(minTop, dockTopDip - h - 10));

        ForceForegroundActivate();

        _openSpring.SnapTo(0.0);
        ApplySpringPresence(0.0, slideDistanceDip: 10.0, minScale: 0.96);
        _springHost.Animate(
            _openSpring,
            target: 1.0,
            onUpdate: p => ApplySpringPresence(p, slideDistanceDip: 10.0, minScale: 0.96),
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
            onUpdate: p => ApplySpringPresence(p, slideDistanceDip: 8.0, minScale: 0.965),
            config: SpringConfig.FlyoutClose,
            onCompleted: () =>
            {
                try
                {
                    Close();
                }
                catch { }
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
            Width = 5,
            Height = 5,
            CornerRadius = new CornerRadius(2.5),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = win.IsFocused ? 1.0 : win.IsMinimized ? 0.25 : 0.5
        };
        focusDot.SetResourceReference(Border.BackgroundProperty, win.IsFocused ? "AccentBrush" : "TextSecondaryBrush");

        var title = new TextBlock
        {
            Text = win.Title,
            FontSize = 11.5,
            FontWeight = win.IsFocused ? FontWeights.SemiBold : FontWeights.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = win.IsMinimized ? 0.65 : 1.0
        };
        title.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        var leftContent = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(focusDot, System.Windows.Controls.Dock.Left);
        leftContent.Children.Add(focusDot);
        leftContent.Children.Add(title);

        var focusBtn = new Button
        {
            Content = leftContent,
            Padding = new Thickness(8, 5.5, 6, 5.5),
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        focusBtn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidRowButtonStyle");
        focusBtn.Click += (_, _) =>
        {
            AnimateDismiss();
            onActivate(win.Handle);
        };
        Grid.SetColumn(focusBtn, 0);

        var closeGlyph = new TextBlock
        {
            Text = "\uE8BB",
            FontSize = 9.5,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        closeGlyph.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcons");
        closeGlyph.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        var closeBtn = new Button
        {
            Content = closeGlyph,
            Width = 24,
            Height = 24,
            Padding = new Thickness(0),
            Margin = new Thickness(2, 0, 2, 0),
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

    private static Button BuildActionRow(string iconGlyph, string label, Action onClick, bool isDanger = false)
    {
        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        var glyph = new TextBlock
        {
            Text = iconGlyph,
            FontSize = 12,
            Width = 20,
            VerticalAlignment = VerticalAlignment.Center
        };
        glyph.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcons");
        glyph.SetResourceReference(TextBlock.ForegroundProperty, isDanger ? "StateDangerBrush" : "TextSecondaryBrush");

        var text = new TextBlock
        {
            Text = label,
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center
        };
        text.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        text.SetResourceReference(TextBlock.ForegroundProperty, isDanger ? "StateDangerBrush" : "TextPrimaryBrush");

        content.Children.Add(glyph);
        content.Children.Add(text);

        var btn = new Button
        {
            Content = content,
            Padding = new Thickness(8, 6, 8, 6)
        };
        btn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidRowButtonStyle");
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Button BuildCompactChip(string glyph, string label, bool enabled, Action onClick)
    {
        var sp = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var icon = new TextBlock
        {
            Text = glyph,
            FontSize = 10,
            Margin = new Thickness(0, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        icon.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcons");
        icon.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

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
            Padding = new Thickness(6, 4.5, 6, 4.5),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            IsEnabled = enabled
        };
        btn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidRowButtonStyle");
        btn.SetResourceReference(Control.BackgroundProperty, "SubtleControlFill");
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Border MakeDivider()
    {
        var b = new Border
        {
            Height = 1,
            Margin = new Thickness(6, 4, 6, 4)
        };
        b.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
        return b;
    }
}
