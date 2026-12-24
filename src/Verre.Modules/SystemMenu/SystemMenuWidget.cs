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
/// Minimal macOS-style Verre System Menu on the far left of the Top Bar.
/// Surfaces Verre's daily Super Utilities, clean notch/bar toggles, safe taskbar control, and system power actions.
/// </summary>
public sealed class SystemMenuWidget : ITopBarWidget
{
    private readonly ISettingsStore _settingsStore;
    private readonly ITaskbarGuard _taskbarGuard;
    private readonly ISystemStatusService _systemStatus;
    private readonly IShellActions _actions;

    private Button? _triggerButton;
    private SystemMenuFlyout? _flyout;
    private bool _disposed;

    public string Id => "system-menu";
    public string DisplayName => "Verre System Menu";
    public TopBarZone Zone => TopBarZone.Left;
    public int Order => 0;

    public SystemMenuWidget(
        ISettingsStore settingsStore,
        ITaskbarGuard taskbarGuard,
        ISystemStatusService systemStatus,
        IShellActions actions)
    {
        _settingsStore = settingsStore;
        _taskbarGuard = taskbarGuard;
        _systemStatus = systemStatus;
        _actions = actions;
    }

    public object CreateView()
    {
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
            Padding = new Thickness(8, 4, 8, 4),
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
        _flyout = new SystemMenuFlyout(_settingsStore, _taskbarGuard, _systemStatus, _actions);
        var screenPt = _triggerButton.PointToScreen(new Point(_triggerButton.ActualWidth / 2.0, _triggerButton.ActualHeight));
        var source = PresentationSource.FromVisual(_triggerButton);
        double dpiX = source?.CompositionTarget?.TransformFromDevice.M11 ?? 1.0;
        double dpiY = source?.CompositionTarget?.TransformFromDevice.M22 ?? 1.0;
        _flyout.ShowAnchoredBelow((screenPt.X * dpiX) + 98, (screenPt.Y * dpiY) + 4);
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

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
            IShellActions actions)
        {
            var stack = new StackPanel { Width = 236 };
            var cur = settingsStore.Current;

            stack.Children.Add(MakeRow(VerreIcons.Sparkles, "Verre Settings…", "Ctrl+,", () => { AnimateClose(); actions.OpenSettings(); }));
            stack.Children.Add(MakeDivider());

            // Daily Super Utilities (immediately discoverable!)
            stack.Children.Add(MakeRow(VerreIcons.Search, "Spotlight Search", "Alt+Space", () => { AnimateClose(); actions.OpenSpotlight(); }));
            stack.Children.Add(MakeRow(VerreIcons.Clipboard, "Clipboard History", "Alt+V", () => { AnimateClose(); actions.OpenClipboard(); }));
            stack.Children.Add(MakeRow(VerreIcons.Note, "Quick Scratchpad", "Alt+N", () => { AnimateClose(); actions.OpenScratchpad(); }));
            stack.Children.Add(MakeRow(VerreIcons.ScanText, "Screen Text OCR", "Alt+Shift+O", () => { AnimateClose(); actions.StartOcrCapture(); }));
            stack.Children.Add(MakeRow(VerreIcons.Pipette, "Color Picker", "Alt+Shift+C", () => { AnimateClose(); actions.StartColorPicker(); }));

            stack.Children.Add(MakeDivider());

            // Shell Appearance & Safety
            stack.Children.Add(MakeRow(
                VerreIcons.Cpu,
                cur.TopBar.ShowLiveTelemetry ? "Hide Live Stats Pill" : "Show Live Stats Pill",
                string.Empty,
                () =>
                {
                    cur.TopBar.ShowLiveTelemetry = !cur.TopBar.ShowLiveTelemetry;
                    settingsStore.Save(cur);
                    AnimateClose();
                }));

            stack.Children.Add(MakeRow(
                VerreIcons.SnapLeft,
                $"Notch: {(cur.Notch.Style == NotchVisualStyle.MacNotch ? "Mac Notch" : "Floating Pill")}",
                string.Empty,
                () =>
                {
                    cur.Notch.Style = cur.Notch.Style == NotchVisualStyle.MacNotch
                        ? NotchVisualStyle.FloatingPill
                        : NotchVisualStyle.MacNotch;
                    settingsStore.Save(cur);
                    AnimateClose();
                }));

            stack.Children.Add(MakeRow(
                VerreIcons.Maximize,
                taskbarGuard.IsNativeTaskbarHidden ? "Restore Windows Taskbar" : "Hide Windows Taskbar",
                string.Empty,
                () =>
                {
                    taskbarGuard.ToggleNativeTaskbar();
                    AnimateClose();
                }));

            stack.Children.Add(MakeRow(
                VerreIcons.FileDoc,
                "Edit settings.json",
                string.Empty,
                () =>
                {
                    try { Process.Start(new ProcessStartInfo(settingsStore.SettingsFilePath) { UseShellExecute = true }); } catch { }
                    AnimateClose();
                }));

            stack.Children.Add(MakeDivider());

            stack.Children.Add(MakeRow(VerreIcons.Moon, "Sleep", string.Empty, () => { AnimateClose(); systemStatus.TriggerSleep(); }));
            stack.Children.Add(MakeRow(VerreIcons.Pin, "Lock Screen", "Win+L", () => { AnimateClose(); systemStatus.TriggerLock(); }));
            stack.Children.Add(MakeRow(VerreIcons.Close, "Quit Verre", string.Empty, () => { AnimateClose(); actions.RequestQuit(); }, isDanger: true));

            SetFlyoutContent(stack, padding: new Thickness(6));
        }

        private static Button MakeRow(string iconPath, string label, string shortcut, Action onClick, bool isDanger = false)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var icon = VerreIcons.Create(iconPath, 12.5, isDanger ? "StateDangerBrush" : "TextSecondaryBrush");

            var text = new TextBlock
            {
                Text = label,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            };
            text.SetResourceReference(TextBlock.ForegroundProperty, isDanger ? "StateDangerBrush" : "TextPrimaryBrush");
            Grid.SetColumn(text, 1);

            grid.Children.Add(icon);
            grid.Children.Add(text);

            if (!string.IsNullOrEmpty(shortcut))
            {
                var sc = new TextBlock
                {
                    Text = shortcut,
                    FontSize = 10.5,
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                sc.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
                Grid.SetColumn(sc, 2);
                grid.Children.Add(sc);
            }

            var btn = new Button
            {
                Content = grid,
                Padding = new Thickness(8, 6, 8, 6),
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            btn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidRowButtonStyle");
            btn.Click += (_, _) => onClick();
            return btn;
        }

        private static Border MakeDivider()
        {
            var b = new Border { Height = 1, Margin = new Thickness(8, 4, 8, 4) };
            b.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
            return b;
        }
    }
}
