using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Verre.Core.Config;
using Verre.Core.Contracts;
using Verre.DesignSystem.Controls;

namespace Verre.Modules.SystemMenu;

/// <summary>
/// Minimal geometric Verre emblem on the far left of the top bar.
/// Provides instant access to Taskbar safety restore, visual style toggles, settings.json, and power controls.
/// </summary>
public sealed class SystemMenuWidget : ITopBarWidget
{
    private readonly ISettingsStore _settingsStore;
    private readonly ITaskbarGuard _taskbarGuard;
    private readonly ISystemStatusService _systemStatus;
    private readonly Action _openSettings;
    private readonly Action _requestQuit;

    private Button? _triggerButton;
    private SystemMenuFlyout? _flyout;

    public string Id => "system-menu";
    public string DisplayName => "Verre System Menu";
    public TopBarZone Zone => TopBarZone.Left;
    public int Order => 0;

    public SystemMenuWidget(
        ISettingsStore settingsStore,
        ITaskbarGuard taskbarGuard,
        ISystemStatusService systemStatus,
        Action openSettings,
        Action requestQuit)
    {
        _settingsStore = settingsStore;
        _taskbarGuard = taskbarGuard;
        _systemStatus = systemStatus;
        _openSettings = openSettings;
        _requestQuit = requestQuit;
    }

    public object CreateView()
    {
        // Minimal crisp geometric glass prism glyph (12x12 vector path)
        var glyph = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M 6,0.8 L 11.2,6 L 6,11.2 L 0.8,6 Z M 6,3.2 L 8.8,6 L 6,8.8 L 3.2,6 Z"),
            Width = 12,
            Height = 12,
            Stretch = Stretch.Uniform
        };
        glyph.SetResourceReference(Shape.FillProperty, "TextPrimaryBrush");

        _triggerButton = new Button
        {
            Content = glyph,
            Padding = new Thickness(9, 4, 9, 4),
            ToolTip = "Verre Menu"
        };
        _triggerButton.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
        _triggerButton.Click += (_, _) => ToggleFlyout();
        return _triggerButton;
    }

    private void ToggleFlyout()
    {
        if (_triggerButton is null) return;

        if (_flyout is { IsVisible: true })
        {
            _flyout.AnimateClose();
            return;
        }

        _flyout?.Close();
        _flyout = new SystemMenuFlyout(_settingsStore, _taskbarGuard, _systemStatus, _openSettings, _requestQuit);
        var screenPt = _triggerButton.PointToScreen(new Point(_triggerButton.ActualWidth / 2.0, _triggerButton.ActualHeight));
        var source = PresentationSource.FromVisual(_triggerButton);
        double dpiX = source?.CompositionTarget?.TransformFromDevice.M11 ?? 1.0;
        double dpiY = source?.CompositionTarget?.TransformFromDevice.M22 ?? 1.0;
        _flyout.ShowAnchoredBelow((screenPt.X * dpiX) + 84, (screenPt.Y * dpiY) + 4);
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_flyout is { } flyout && !flyout.Dispatcher.HasShutdownStarted && !flyout.Dispatcher.HasShutdownFinished)
        {
            try { flyout.Dispatcher.Invoke(() => { if (flyout.IsLoaded) flyout.Close(); }); } catch { }
        }
        _flyout = null;
    }

    private sealed class SystemMenuFlyout : FluidFlyoutWindow
    {
        public SystemMenuFlyout(
            ISettingsStore settingsStore,
            ITaskbarGuard taskbarGuard,
            ISystemStatusService systemStatus,
            Action openSettings,
            Action requestQuit)
        {
            var stack = new StackPanel { Width = 228 };
            var cur = settingsStore.Current;

            stack.Children.Add(MakeRow(
                "\uE713",
                "Settings…",
                () =>
                {
                    AnimateClose();
                    openSettings();
                }));

            stack.Children.Add(MakeRow(
                "\uE943",
                "Edit settings.json",
                () =>
                {
                    try { Process.Start(new ProcessStartInfo(settingsStore.SettingsFilePath) { UseShellExecute = true }); } catch { }
                    AnimateClose();
                }));

            stack.Children.Add(MakeDivider());

            stack.Children.Add(MakeRow(
                "\uE7F4",
                taskbarGuard.IsNativeTaskbarHidden ? "Restore Windows Taskbar" : "Hide Windows Taskbar",
                () =>
                {
                    taskbarGuard.ToggleNativeTaskbar();
                    AnimateClose();
                }));

            stack.Children.Add(MakeRow(
                "\uE771",
                $"Top Bar: {NextTopBarLabel(cur.TopBar.Style)}",
                () =>
                {
                    cur.TopBar.Style = cur.TopBar.Style switch
                    {
                        TopBarVisualStyle.FloatingIslands => TopBarVisualStyle.FrostedRail,
                        TopBarVisualStyle.FrostedRail => TopBarVisualStyle.BareTransparent,
                        _ => TopBarVisualStyle.FloatingIslands
                    };
                    settingsStore.Save(cur);
                    AnimateClose();
                }));

            stack.Children.Add(MakeRow(
                "\uE737",
                $"Dock Style: {DockStyleLabel(cur.Dock.Style)}",
                () =>
                {
                    cur.Dock.Style = cur.Dock.Style switch
                    {
                        DockVisualStyle.FloatingCapsule => DockVisualStyle.DockedGlass,
                        DockVisualStyle.DockedGlass => DockVisualStyle.MinimalIcons,
                        _ => DockVisualStyle.FloatingCapsule
                    };
                    settingsStore.Save(cur);
                    AnimateClose();
                }));

            stack.Children.Add(MakeRow(
                "\uE90C",
                $"Dock: {CycleDockLabel(cur.Dock.VisibilityMode)}",
                () =>
                {
                    cur.Dock.VisibilityMode = cur.Dock.VisibilityMode switch
                    {
                        DockVisibilityMode.SmartDodge => DockVisibilityMode.AlwaysVisible,
                        DockVisibilityMode.AlwaysVisible => DockVisibilityMode.AlwaysAutoHide,
                        _ => DockVisibilityMode.SmartDodge
                    };
                    settingsStore.Save(cur);
                    AnimateClose();
                }));

            stack.Children.Add(MakeDivider());

            stack.Children.Add(MakeRow("\uE72E", "Lock PC", () => { AnimateClose(); systemStatus.TriggerLock(); }));
            stack.Children.Add(MakeRow("\uE708", "Sleep", () => { AnimateClose(); systemStatus.TriggerSleep(); }));
            stack.Children.Add(MakeRow("\uE7E8", "Quit Verre (Restore Taskbar)", () => { AnimateClose(); requestQuit(); }, isDanger: true));

            SetFlyoutContent(stack, new CornerRadius(14), new Thickness(6));
        }

        private static string NextTopBarLabel(TopBarVisualStyle style) => style switch
        {
            TopBarVisualStyle.FloatingIslands => "Floating Islands",
            TopBarVisualStyle.FrostedRail => "Frosted Rail",
            _ => "Bare"
        };

        private static string DockStyleLabel(DockVisualStyle style) => style switch
        {
            DockVisualStyle.FloatingCapsule => "Capsule",
            DockVisualStyle.DockedGlass => "Docked Shelf",
            _ => "Minimal Icons"
        };

        private static string CycleDockLabel(DockVisibilityMode mode) => mode switch
        {
            DockVisibilityMode.SmartDodge => "Smart Dodge",
            DockVisibilityMode.AlwaysVisible => "Always Visible",
            _ => "Auto-Hide"
        };

        private static Button MakeRow(string glyph, string label, Action onClick, bool isDanger = false)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var icon = new TextBlock
            {
                Text = glyph,
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center
            };
            icon.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcons");
            icon.SetResourceReference(TextBlock.ForegroundProperty, isDanger ? "StateDangerBrush" : "TextSecondaryBrush");

            var text = new TextBlock
            {
                Text = label,
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center
            };
            text.SetResourceReference(TextBlock.ForegroundProperty, isDanger ? "StateDangerBrush" : "TextPrimaryBrush");
            Grid.SetColumn(text, 1);

            grid.Children.Add(icon);
            grid.Children.Add(text);

            var btn = new Button { Content = grid };
            btn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidRowButtonStyle");
            btn.Click += (_, _) => onClick();
            return btn;
        }

        private static Border MakeDivider()
        {
            var b = new Border { Height = 1, Margin = new Thickness(8, 5, 8, 5) };
            b.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
            return b;
        }
    }
}
