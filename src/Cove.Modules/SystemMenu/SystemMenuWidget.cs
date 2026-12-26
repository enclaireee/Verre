using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.DesignSystem.Controls;

namespace Cove.Modules.SystemMenu;

/// <summary>
/// Minimal macOS-style Cove System Menu on the far left of the Top Bar.
/// Surfaces Settings, Super Utilities, clean shell toggles, safe taskbar control, and power actions.
/// </summary>
public sealed class SystemMenuWidget : ITopBarWidget
{
    private readonly ISettingsStore _settingsStore;
    private readonly ITaskbarGuard _taskbarGuard;
    private readonly ISystemStatusService _systemStatus;
    private readonly IAppUpdateService _updateService;
    private readonly IShellActions _actions;

    private Button? _triggerButton;
    private SystemMenuFlyout? _flyout;
    private bool _disposed;

    public string Id => "system-menu";
    public string DisplayName => "Cove System Menu";
    public TopBarZone Zone => TopBarZone.Left;
    public int Order => 0;

    public SystemMenuWidget(
        ISettingsStore settingsStore,
        ITaskbarGuard taskbarGuard,
        ISystemStatusService systemStatus,
        IAppUpdateService updateService,
        IShellActions actions)
    {
        _settingsStore = settingsStore;
        _taskbarGuard = taskbarGuard;
        _systemStatus = systemStatus;
        _updateService = updateService;
        _actions = actions;
    }

    public object CreateView()
    {
        var glyph = CoveIcons.Create(CoveIcons.CoveMark, 14, "TextPrimaryBrush", strokeThickness: 1.75);

        _triggerButton = new Button
        {
            Content = glyph,
            Padding = new Thickness(8, 0, 8, 0),
            ToolTip = "Cove Menu"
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
        var flyout = new SystemMenuFlyout(_settingsStore, _taskbarGuard, _systemStatus, _updateService, _actions);
        flyout.Closed += (_, _) => { if (ReferenceEquals(_flyout, flyout)) _flyout = null; };
        _flyout = flyout;
        var (anchorX, bottomY) = FluidFlyoutWindow.GetAnchorPoint(_triggerButton, FlyoutAnchorAlignment.Left);
        flyout.ShowAnchoredBelow(anchorX, bottomY, FlyoutAnchorAlignment.Left);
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
            IAppUpdateService updateService,
            IShellActions actions)
        {
            var stack = new StackPanel { Width = 248 };
            var cur = settingsStore.Current;

            if (updateService.IsTryMode)
            {
                var tryPill = new Border
                {
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(8, 4, 8, 4),
                    Margin = new Thickness(4, 2, 4, 6),
                    Child = new TextBlock
                    {
                        Text = "Try Mode · Native taskbar & hotkeys untouched",
                        FontSize = 10.5,
                        FontWeight = FontWeights.SemiBold
                    }
                };
                tryPill.SetResourceReference(Border.BackgroundProperty, "AccentSoftFill");
                if (tryPill.Child is TextBlock tb)
                    tb.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
                stack.Children.Add(tryPill);
            }

            stack.Children.Add(MakeRow(CoveIcons.Settings, "Cove Settings…", "Ctrl+,", () => { AnimateClose(); actions.OpenSettings(); }));
            if (updateService.AvailableRelease is { } rel)
            {
                stack.Children.Add(MakeRow(CoveIcons.Sparkles, $"Update to Cove v{rel.Version}", "Now", () =>
                {
                    AnimateClose();
                    _ = updateService.DownloadAndApplyUpdateAsync(actions.RequestQuit);
                }));
            }
            else
            {
                stack.Children.Add(MakeRow(CoveIcons.Refresh, "Check for Updates…", $"v{updateService.CurrentVersion}", () =>
                {
                    AnimateClose();
                    _ = updateService.CheckForUpdatesAsync(manual: true);
                }));
            }
            stack.Children.Add(CoveUiChrome.MakeHairlineDivider(verticalMargin: 4, horizontalMargin: 8));

            // Daily Super Utilities
            stack.Children.Add(MakeRow(CoveIcons.Search, "Cove Command", "Alt+Space", () => { AnimateClose(); actions.OpenSpotlight(); }));
            stack.Children.Add(MakeRow(CoveIcons.Clipboard, "Clipboard History", "Alt+V", () => { AnimateClose(); actions.OpenClipboard(); }));
            stack.Children.Add(MakeRow(CoveIcons.Note, "Quick Scratchpad", "Alt+N", () => { AnimateClose(); actions.OpenScratchpad(); }));
            stack.Children.Add(MakeRow(CoveIcons.ScanText, "Screen Text OCR", "Alt+Shift+O", () => { AnimateClose(); actions.StartOcrCapture(); }));
            stack.Children.Add(MakeRow(CoveIcons.Pipette, "Color Picker", "Alt+Shift+C", () => { AnimateClose(); actions.StartColorPicker(); }));

            stack.Children.Add(CoveUiChrome.MakeHairlineDivider(verticalMargin: 4, horizontalMargin: 8));

            // Shell Appearance & Safety
            stack.Children.Add(MakeRow(
                CoveIcons.Cpu,
                cur.TopBar.ShowLiveTelemetry ? "Hide Live Stats Pill" : "Show Live Stats Pill",
                string.Empty,
                () =>
                {
                    cur.TopBar.ShowLiveTelemetry = !cur.TopBar.ShowLiveTelemetry;
                    settingsStore.Save(cur);
                    AnimateClose();
                }));

            stack.Children.Add(MakeRow(
                CoveIcons.NotchPill,
                $"Center Cove: {(cur.Notch.Style == NotchVisualStyle.MacNotch ? "Recessed Cove" : "Floating Pill")}",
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
                CoveIcons.DockLayout,
                taskbarGuard.IsNativeTaskbarHidden ? "Restore Windows Taskbar" : "Hide Windows Taskbar",
                string.Empty,
                () =>
                {
                    taskbarGuard.ToggleNativeTaskbar();
                    AnimateClose();
                }));

            stack.Children.Add(MakeRow(
                CoveIcons.FileDoc,
                "Edit settings.json",
                string.Empty,
                () =>
                {
                    try { using var _ = Process.Start(new ProcessStartInfo(settingsStore.SettingsFilePath) { UseShellExecute = true }); } catch { }
                    AnimateClose();
                }));

            stack.Children.Add(CoveUiChrome.MakeHairlineDivider(verticalMargin: 4, horizontalMargin: 8));

            stack.Children.Add(MakeRow(CoveIcons.Moon, "Sleep", string.Empty, () => { AnimateClose(); systemStatus.TriggerSleep(); }));
            stack.Children.Add(MakeRow(CoveIcons.Lock, "Lock Screen", "Win+L", () => { AnimateClose(); systemStatus.TriggerLock(); }));
            stack.Children.Add(MakeRow(CoveIcons.Refresh, "Restart PC", string.Empty, () => { AnimateClose(); systemStatus.TriggerRestart(); }));
            stack.Children.Add(MakeRow(CoveIcons.Power, "Shut Down PC", string.Empty, () => { AnimateClose(); systemStatus.TriggerShutdown(); }, isDanger: true));

            stack.Children.Add(CoveUiChrome.MakeHairlineDivider(verticalMargin: 4, horizontalMargin: 8));

            stack.Children.Add(MakeRow(CoveIcons.Refresh, "Restart Cove", string.Empty, () => { AnimateClose(); actions.RequestRestart(); }));
            stack.Children.Add(MakeRow(CoveIcons.Close, "Quit Cove", string.Empty, () => { AnimateClose(); actions.RequestQuit(); }, isDanger: true));

            SetFlyoutContent(stack, padding: new Thickness(8));
        }

        private static Button MakeRow(string iconPath, string label, string shortcut, Action onClick, bool isDanger = false)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var icon = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Child = CoveIcons.Create(iconPath, 13, isDanger ? "StateDangerBrush" : "TextSecondaryBrush")
            };

            var text = new TextBlock
            {
                Text = label,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            };
            text.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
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
                    Margin = new Thickness(12, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                sc.SetResourceReference(TextBlock.FontFamilyProperty, "FontMono");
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
    }
}
