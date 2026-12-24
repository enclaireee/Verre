using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.Win32;
using Verre.Core.Config;
using Verre.Core.Contracts;
using Verre.Core.Physics;
using Verre.DesignSystem.Controls;
using Verre.DesignSystem.Motion;

namespace Verre.Modules.Settings;

/// <summary>
/// Live-updating Tahoe Liquid Rim Settings UI for Verre powered by frosted Windows 11 Acrylic glass
/// and 120Hz damped-spring transitions. Every control syncs directly to settings.json.
/// </summary>
public sealed class SettingsWindow : AcrylicGlassWindow
{
    private readonly ISettingsStore _settingsStore;
    private readonly ITaskbarGuard _taskbarGuard;
    private readonly IWorkspaceService _workspaceService;
    private readonly IStartupService _startupService;
    private readonly IIconProvider _iconProvider;
    private readonly IReadOnlyList<ITopBarWidget> _widgets;

    private readonly SpringHost _springHost = new();
    private readonly DampedSpring _openSpring = new(0, SpringConfig.SpotlightOpen);
    private readonly DampedSpring _sectionSpring = new(1, SpringConfig.FlyoutOpen);
    private readonly TranslateTransform _sectionSlide = new(0, 0);

    private readonly StackPanel _navPanel;
    private readonly StackPanel _contentHost;
    private readonly Dictionary<string, Button> _navButtons = new();
    private string _activeSection = "top-bar";

    public SettingsWindow(
        ISettingsStore settingsStore,
        ITaskbarGuard taskbarGuard,
        IWorkspaceService workspaceService,
        IStartupService startupService,
        IIconProvider iconProvider,
        IEnumerable<ITopBarWidget> widgets)
    {
        _settingsStore = settingsStore;
        _taskbarGuard = taskbarGuard;
        _workspaceService = workspaceService;
        _startupService = startupService;
        _iconProvider = iconProvider;
        _widgets = widgets.OrderBy(w => w.Zone).ThenBy(w => w.Order).ToList();

        Title = "Verre Settings";
        Width = 840;
        Height = 620;
        Topmost = false;
        ShowInTaskbar = true;
        HideFromTaskSwitcher = false;
        DarkAcrylicAlpha = 228;
        LightAcrylicAlpha = 238;
        GlassCornerRadius = new CornerRadius(8);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var shellGrid = new Grid();
        shellGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(48) });
        shellGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1) });
        shellGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Top draggable chrome strip
        var titleBar = BuildTitleBar();
        shellGrid.Children.Add(titleBar);

        var titleDivider = new Border { Height = 1 };
        titleDivider.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
        Grid.SetRow(titleDivider, 1);
        shellGrid.Children.Add(titleDivider);

        // Two-column Operate body: Left navigation rail + Right detail pane
        var bodyGrid = new Grid();
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(206) });
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(bodyGrid, 2);

        _navPanel = new StackPanel { Margin = new Thickness(10, 12, 10, 12) };
        AddNavItem("top-bar", "\uE737", "Top Bar");
        AddNavItem("workspaces", "\uE7F4", "Workspaces & Alt+Tab");
        AddNavItem("spotlight", "\uE721", "Spotlight Search");
        AddNavItem("utilities", "\uE77F", "Super Utilities");
        AddNavItem("notch", "\uE8D6", "Living Notch & OSD");
        AddNavItem("dock", "\uE90C", "Bottom Dock");
        AddNavItem("appearance", "\uE771", "Appearance");
        AddNavItem("widgets", "\uE74C", "Widgets");
        AddNavItem("hotkeys", "\uE765", "Hotkeys & Startup");
        AddNavItem("config", "\uE943", "Config & Safety");
        bodyGrid.Children.Add(_navPanel);

        var railDivider = new Border { Width = 1 };
        railDivider.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
        Grid.SetColumn(railDivider, 1);
        bodyGrid.Children.Add(railDivider);

        _contentHost = new StackPanel
        {
            Margin = new Thickness(26, 20, 26, 24),
            RenderTransform = _sectionSlide
        };
        var scroller = new ScrollViewer { Content = _contentHost };
        scroller.SetResourceReference(FrameworkElement.StyleProperty, "LiquidThinScrollViewer");
        Grid.SetColumn(scroller, 2);
        bodyGrid.Children.Add(scroller);

        shellGrid.Children.Add(bodyGrid);
        SetGlassContent(shellGrid, new Thickness(0));

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Close();
        };

        Loaded += (_, _) =>
        {
            _springHost.RespectReduceMotion = _settingsStore.Current.Theme.RespectReduceMotion;
            _openSpring.SnapTo(0);
            ApplySpringPresence(0, slideDistanceDip: -10, minScale: 0.972);
            _springHost.Animate(_openSpring, 1.0, p => ApplySpringPresence(p, slideDistanceDip: -10, minScale: 0.972), SpringConfig.SpotlightOpen);
        };

        Closed += (_, _) => _springHost.Dispose();

        SelectSection("top-bar", animate: false);
    }

    private UIElement BuildTitleBar()
    {
        var bar = new Grid { Background = Brushes.Transparent, Margin = new Thickness(16, 0, 12, 0) };
        bar.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        };

        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var prism = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M 6,0.8 L 11.2,6 L 6,11.2 L 0.8,6 Z M 6,3.2 L 8.8,6 L 6,8.8 L 3.2,6 Z"),
            Width = 13,
            Height = 13,
            Stretch = Stretch.Uniform,
            Margin = new Thickness(0, 0, 10, 0)
        };
        prism.SetResourceReference(Shape.FillProperty, "AccentBrush");

        var title = new TextBlock
        {
            Text = "Verre Settings",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        title.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        var liveBadge = new TextBlock
        {
            Text = "Live-synced to settings.json",
            FontSize = 11,
            Margin = new Thickness(10, 1, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        liveBadge.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        left.Children.Add(prism);
        left.Children.Add(title);
        left.Children.Add(liveBadge);
        bar.Children.Add(left);

        var closeGlyph = new TextBlock { Text = "\uE8BB", FontSize = 11.5 };
        closeGlyph.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcons");
        closeGlyph.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

        var closeBtn = new Button
        {
            Content = closeGlyph,
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Close (Esc)"
        };
        closeBtn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
        closeBtn.Click += (_, _) => Close();
        bar.Children.Add(closeBtn);

        return bar;
    }

    private void AddNavItem(string id, string glyph, string label)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var icon = new TextBlock { Text = glyph, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        icon.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcons");
        icon.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

        var text = new TextBlock { Text = label, FontSize = 12.5, FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center };
        text.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        Grid.SetColumn(text, 1);

        grid.Children.Add(icon);
        grid.Children.Add(text);

        var btn = new Button
        {
            Content = grid,
            Margin = new Thickness(0, 1, 0, 2),
            Padding = new Thickness(10, 8, 10, 8)
        };
        btn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidRowButtonStyle");
        btn.Click += (_, _) => SelectSection(id);

        _navButtons[id] = btn;
        _navPanel.Children.Add(btn);
    }

    private void SelectSection(string sectionId, bool animate = true)
    {
        _activeSection = sectionId;
        foreach (var kv in _navButtons)
        {
            if (kv.Key == sectionId)
                kv.Value.SetResourceReference(Control.BackgroundProperty, "AccentSoftFill");
            else
                kv.Value.Background = Brushes.Transparent;
        }

        _contentHost.Children.Clear();
        switch (sectionId)
        {
            case "top-bar": RenderTopBarSection(); break;
            case "workspaces": RenderWorkspacesSection(); break;
            case "spotlight": RenderSpotlightSection(); break;
            case "utilities": RenderUtilitiesSection(); break;
            case "notch": RenderNotchSection(); break;
            case "dock": RenderDockSection(); break;
            case "appearance": RenderAppearanceSection(); break;
            case "widgets": RenderWidgetsSection(); break;
            case "hotkeys": RenderHotkeysAndStartupSection(); break;
            case "config": RenderConfigSection(); break;
        }

        if (animate)
        {
            _sectionSpring.SnapTo(0);
            _contentHost.Opacity = 0;
            _sectionSlide.Y = 8;
            _springHost.Animate(_sectionSpring, 1.0, p =>
            {
                _contentHost.Opacity = Math.Clamp(p, 0, 1);
                _sectionSlide.Y = 8.0 * (1.0 - Math.Clamp(p, 0, 1.02));
            }, SpringConfig.FlyoutOpen);
        }
        else
        {
            _contentHost.Opacity = 1;
            _sectionSlide.Y = 0;
        }
    }

    private void Mutate(Action<ShellSettings> update)
    {
        var cur = _settingsStore.Current;
        update(cur);
        _settingsStore.Save(cur);
    }

    private void RenderTopBarSection()
    {
        var s = _settingsStore.Current.TopBar;
        AddHeading("Top Bar", "Customizable top bar anchored cleanly to your primary display.");

        AddRow("Visual Style", "Frosted Rail is an edge-to-edge macOS menu bar with real Acrylic blur; Floating Islands uses matte pills.",
            MakeSegmented(
                [("macOS Rail", TopBarVisualStyle.FrostedRail), ("Islands", TopBarVisualStyle.FloatingIslands), ("Bare", TopBarVisualStyle.BareTransparent)],
                s.Style,
                v => Mutate(c => c.TopBar.Style = v)));

        AddRow("Bar Height", "Device-independent height in pixels (default 32px).",
            MakeSliderWithReadout(26, 48, s.HeightPx, v => $"{(int)Math.Round(v)} px",
                v => Mutate(c => c.TopBar.HeightPx = (int)Math.Round(v))));

        AddRow("Top Floating Margin", "Gap above Floating Islands from the top screen edge.",
            MakeSliderWithReadout(2, 12, s.TopMarginPx, v => $"{(int)Math.Round(v)} px",
                v => Mutate(c => c.TopBar.TopMarginPx = (int)Math.Round(v))));

        AddRow("Side Edge Padding", "Breathing room between bar clusters and screen edges.",
            MakeSliderWithReadout(2, 24, s.HorizontalPaddingPx, v => $"{(int)Math.Round(v)} px",
                v => Mutate(c => c.TopBar.HorizontalPaddingPx = (int)Math.Round(v))));

        AddRow("Island Corner Radius", "Pill roundness for Floating Islands (default 13px).",
            MakeSliderWithReadout(6, 18, s.IslandCornerRadiusPx, v => $"{(int)Math.Round(v)} px",
                v => Mutate(c => c.TopBar.IslandCornerRadiusPx = (int)Math.Round(v))));

        AddRow("Show Battery Percentage", "Display numeric percentage next to the vector battery glyph.",
            MakeToggle(s.ShowBatteryPercent, v => Mutate(c => c.TopBar.ShowBatteryPercent = v)));

        AddRow("Show Live System Stats Pill", "Display compact CPU/RAM/Network readout in the right menu bar (opens Top Processes on click).",
            MakeToggle(s.ShowLiveTelemetry, v => Mutate(c => c.TopBar.ShowLiveTelemetry = v)));

        AddRow("Reserve Screen Space (AppBar)", "Maximized windows snap cleanly below the top bar instead of hiding under it.",
            MakeToggle(s.ReserveAppBarSpace, v => Mutate(c => c.TopBar.ReserveAppBarSpace = v)));

        AddRow("Hide on Fullscreen", "Auto-hide Verre during fullscreen games or videos for zero FPS impact.",
            MakeToggle(s.HideOnFullscreen, v => Mutate(c => c.TopBar.HideOnFullscreen = v)));

        AddRow("Clock Format", "Choose a preset or customize in settings.json (standard .NET date format).",
            MakeSegmented(
                [("Thu Dec 24 11:50", "ddd MMM d  HH:mm"), ("Thu, 11:50", "ddd, HH:mm"), ("11:50 AM", "h:mm tt")],
                s.ClockFormat,
                v => Mutate(c => c.TopBar.ClockFormat = v)));
    }

    private void RenderNotchSection()
    {
        var s = _settingsStore.Current.Notch;
        AddHeading("Dynamic Island & Notch", "Single-surface spring-morphing macOS notch with Media, Privacy Dots, Smart Drop Shelf, Focus Timer, and Quick Tools.");

        AddRow("Notch Style", "Mac Notch anchors flush to the top edge with concave ears; Floating Pill hovers like iOS Dynamic Island.",
            MakeSegmented(
                [("Mac Notch", NotchVisualStyle.MacNotch), ("Floating Pill", NotchVisualStyle.FloatingPill)],
                s.Style,
                v => Mutate(c => c.Notch.Style = v)));

        AddRow("Idle Appearance", "How the notch rests when no media, privacy alert, or timer is active.",
            MakeSegmented(
                [("Minimal Notch", NotchIdleMode.MinimalPill), ("Hidden Until Active", NotchIdleMode.HiddenUntilActive)],
                s.IdleMode,
                v => Mutate(c => c.Notch.IdleMode = v)));

        AddRow("Live Mic & Camera Privacy Dots", "Shows orange/green indicators whenever an app accesses your microphone or webcam, with 1-click Mic Mute.",
            MakeToggle(s.ShowPrivacyIndicators, v => Mutate(c => c.Notch.ShowPrivacyIndicators = v)));

        AddRow("Synced Lyrics (LRCLIB)", "Fetch timestamped .lrc lyrics automatically for the active song.",
            MakeToggle(s.EnableSyncedLyrics, v => Mutate(c => c.Notch.EnableSyncedLyrics = v)));

        AddRow("Expand on Hover", "Smoothly morph open when the pointer rests over the center pill.",
            MakeToggle(s.ExpandOnHover, v => Mutate(c => c.Notch.ExpandOnHover = v)));

        AddRow("Hover Expand Delay", "Prevents accidental opens when sweeping across the top edge.",
            MakeSliderWithReadout(50, 600, s.HoverExpandDelayMs, v => $"{(int)Math.Round(v)} ms",
                v => Mutate(c => c.Notch.HoverExpandDelayMs = (int)Math.Round(v))));

        var osd = _settingsStore.Current.Osd;
        AddRow("Unified Notch OSD", "Morph Volume, Brightness, Workspace switches, and CapsLock cleanly inside the Center Notch.",
            MakeToggle(osd.Enabled, v => Mutate(c => c.Osd.Enabled = v)));
        AddRow("Show Volume & Brightness OSD", "Display liquid progress bar inside the notch when volume or brightness changes.",
            MakeToggle(osd.ShowVolume, v => Mutate(c => { c.Osd.ShowVolume = v; c.Osd.ShowBrightness = v; })));
        AddRow("Show Workspace & CapsLock OSD", "Confirm Alt+1..9 switches and CapsLock toggles briefly in the notch.",
            MakeToggle(osd.ShowWorkspaceSwitch, v => Mutate(c => { c.Osd.ShowWorkspaceSwitch = v; c.Osd.ShowCapsLock = v; })));
    }

    private void RenderWorkspacesSection()
    {
        var ws = _settingsStore.Current.Workspaces;
        var at = _settingsStore.Current.AltTab;
        AddHeading("Linux-Style Workspaces & Fluid Alt+Tab", "Instant DWM-cloaked workspaces (Alt+1..9), keyboard snapping (Win+Alt+Arrows), and 120Hz live DWM Alt+Tab.");

        AddRow("Enable Cloak Workspaces", "Switch workspaces in <5ms with Alt+1..9 and move windows with Alt+Shift+1..9.",
            MakeToggle(ws.Enabled, v => Mutate(c => c.Workspaces.Enabled = v)));

        AddRow("Strict Workspace Dock Filtering", "Show only active workspace's running apps (+ pinned apps) in the Bottom Dock.",
            MakeToggle(ws.DockFilterCurrentWorkspace, v => Mutate(c => c.Workspaces.DockFilterCurrentWorkspace = v)));

        AddRow("Follow Moved Window", "Automatically switch to the destination workspace when pressing Alt+Shift+1..9.",
            MakeToggle(ws.FollowMovedWindow, v => Mutate(c => c.Workspaces.FollowMovedWindow = v)));

        AddRow("Default Auto-Tiling (BSP)", "Start new workspaces in Hyprland-style BSP tiling mode (or toggle per workspace with Alt+T).",
            MakeToggle(ws.DefaultAutoTile, v => Mutate(c => c.Workspaces.DefaultAutoTile = v)));

        AddRow("Window Gaps (Outer / Inner)", "Uniform pixel spacing used by Win+Alt+Arrows snapping and BSP auto-tiling.",
            MakeSliderWithReadout(0, 24, ws.GapOuterPx, v => $"{(int)Math.Round(v)} px",
                v => Mutate(c => { int g = (int)Math.Round(v); c.Workspaces.GapOuterPx = g; c.Workspaces.GapInnerPx = g; })));

        AddRow("Fluid Tahoe Alt+Tab Switcher", "Replace native Windows Alt+Tab with live DWM preview strip (Space toggles all workspaces, W closes, 1–9 moves).",
            MakeToggle(at.Enabled, v => Mutate(c => c.AltTab.Enabled = v)));

        AddRow("Alt+Tab Current Workspace Default", "Start Alt+Tab filtered to active workspace (press Space while holding Alt to show all).",
            MakeToggle(at.CurrentWorkspaceOnlyDefault, v => Mutate(c => c.AltTab.CurrentWorkspaceOnlyDefault = v)));

        AddRow("Hardware DWM Live Thumbnails", "Render live 60/120Hz GPU window previews inside Alt+Tab cards.",
            MakeToggle(at.ShowLiveThumbnails, v => Mutate(c => c.AltTab.ShowLiveThumbnails = v)));

        AddRow("Same-App Cycling (Alt+`)", "Cycle between windows of the focused application like macOS Cmd+`.",
            MakeToggle(at.EnableSameAppCycle, v => Mutate(c => c.AltTab.EnableSameAppCycle = v)));

        AddRow("Emergency Workspace Recovery", "Immediately uncloak every background window across all workspaces (Ctrl+Alt+Shift+W).",
            MakeActionChip("Restore All Windows Now", () => _workspaceService.RestoreAllWindows()));
    }

    private void RenderSpotlightSection()
    {
        var sp = _settingsStore.Current.Spotlight;
        AddHeading("Verre Spotlight (Alt+Space)", "Pre-warmed Tahoe Glass launcher with native Everything IPC, inline tools, and Ctrl+K Action Panel.");

        AddRow("Enable Spotlight", "Open Verre Spotlight instantly with Alt+Space.",
            MakeToggle(sp.Enabled, v => Mutate(c => c.Spotlight.Enabled = v)));

        AddRow("Voidtools Everything IPC", "Query running Everything.exe via zero-DLL WM_COPYDATA for <2ms full-drive file search.",
            MakeToggle(sp.EnableEverythingIpc, v => Mutate(c => c.Spotlight.EnableEverythingIpc = v)));

        AddRow("Smart On-Demand Preview Pane", "Auto-open preview for rich items (colors, images, clipboard clips); toggle anytime with Ctrl+P.",
            MakeToggle(sp.EnablePreviewPane, v => Mutate(c => c.Spotlight.EnablePreviewPane = v)));

        AddRow("Frecency Smart Ranking", "Learn from your launches and promote frequent picks straight to #1.",
            MakeToggle(sp.EnableFrecency, v => Mutate(c => c.Spotlight.EnableFrecency = v)));

        AddRow("Browser Bookmarks Search", "Search Chrome, Edge, Brave, and Vivaldi bookmarks inline or with prefix 'b '.",
            MakeToggle(sp.EnableBookmarks, v => Mutate(c => c.Spotlight.EnableBookmarks = v)));

        AddRow("Maximum Results", "Number of rows shown in Spotlight list (default 8).",
            MakeSliderWithReadout(4, 14, sp.MaxResults, v => $"{(int)Math.Round(v)}",
                v => Mutate(c => c.Spotlight.MaxResults = (int)Math.Round(v))));
    }

    private void RenderUtilitiesSection()
    {
        var cb = _settingsStore.Current.Clipboard;
        var cap = _settingsStore.Current.Capture;
        AddHeading("Super Utilities", "Clipboard History (Alt+V), Quick Screen Capture Suite, and Floating Scratchpad (Alt+N).");

        AddRow("Clipboard History Capture", "Track text, code, URLs, files, and images locally with password-manager exclusion.",
            MakeToggle(cb.Enabled, v => Mutate(c => c.Clipboard.Enabled = v)));

        AddRow("Capture Images in Clipboard", "Save PNG image thumbnails to local clipboard history.",
            MakeToggle(cb.CaptureImages, v => Mutate(c => c.Clipboard.CaptureImages = v)));

        AddRow("Max Clipboard History", "Maximum unpinned entries kept locally.",
            MakeSliderWithReadout(50, 500, cb.MaxItems, v => $"{(int)Math.Round(v)}",
                v => Mutate(c => c.Clipboard.MaxItems = (int)Math.Round(v))));

        AddRow("Quick Capture Suite (OCR / Loupe / Pin)", "Enable Alt+Shift+O (WinRT OCR), Alt+Shift+C (Color Picker), and Alt+Shift+S (Region + Pin).",
            MakeToggle(cap.Enabled, v => Mutate(c => c.Capture.Enabled = v)));

        AddRow("Default Color Picker Format", "Format copied on left-click in the Loupe Color Picker (right-click cycles live).",
            MakeSegmented(
                [("HEX", "Hex"), ("RGB", "RGB"), ("HSL", "HSL")],
                cap.DefaultColorFormat,
                v => Mutate(c => c.Capture.DefaultColorFormat = v)));
    }

    private void RenderHotkeysAndStartupSection()
    {
        var hk = _settingsStore.Current.Hotkeys;
        var st = _settingsStore.Current.Startup;
        AddHeading("Hotkeys & Startup", "System startup, multi-monitor top bar, fullscreen game bypass, and shortcut reference.");

        AddRow("Start Verre on Windows Login", "Registers a clean HKCU Run startup entry for the current user.",
            MakeToggle(_startupService.IsLaunchOnLoginEnabled, v =>
            {
                _startupService.SetLaunchOnLogin(v);
                Mutate(c => c.Startup.LaunchOnWindowsLogin = v);
            }));

        AddRow("Multi-Monitor Mirror Top Bar", "Display a lightweight workspace + clock top bar on secondary monitors.",
            MakeToggle(st.MultiMonitorTopBar, v => Mutate(c => c.Startup.MultiMonitorTopBar = v)));

        AddRow("Bypass Hotkeys in Fullscreen Games", "Pass all Verre shortcuts through untouched while fullscreen apps/games are active.",
            MakeToggle(hk.BypassInFullscreen, v => Mutate(c => c.Hotkeys.BypassInFullscreen = v)));

        var shortcuts = new (string Action, string Keys)[]
        {
            ("Verre Spotlight", hk.Bindings.GetValueOrDefault("spotlight", "Alt+Space")),
            ("Fluid Alt+Tab / Same App", "Alt+Tab  ·  Alt+`"),
            ("Switch / Move Workspace", "Alt+1..9  ·  Alt+Shift+1..9  ·  Ctrl+Alt+←/→"),
            ("Smart Window Snap", "Win+Alt+← / → / ↑ / ↓"),
            ("Auto-Tile / Float / Sticky", "Alt+T  ·  Alt+F  ·  Alt+P"),
            ("Clipboard History", hk.Bindings.GetValueOrDefault("clipboard", "Alt+V")),
            ("Quick Floating Scratchpad", hk.Bindings.GetValueOrDefault("scratchpad", "Alt+N")),
            ("Screen OCR / Color / Region", "Alt+Shift+O  ·  Alt+Shift+C  ·  Alt+Shift+S"),
            ("Emergency Restore Taskbar / WS", "Ctrl+Alt+Shift+T  ·  Ctrl+Alt+Shift+W")
        };

        foreach (var (action, keys) in shortcuts)
        {
            var badge = new TextBlock
            {
                Text = keys,
                FontFamily = new FontFamily("Cascadia Code, Consolas"),
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center
            };
            badge.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
            AddRow(action, "Customizable in settings.json under hotkeys.bindings", badge);
        }
    }

    private void RenderDockSection()
    {
        var s = _settingsStore.Current.Dock;
        AddHeading("Bottom Dock", "120Hz fluid dock with cosine wave physics, neighbor push-away, drag-to-reorder, and glass menus.");

        AddRow("Enable Bottom Dock", "Show Verre's floating app dock at the bottom of your screen.",
            MakeToggle(s.Enabled, v => Mutate(c => c.Dock.Enabled = v)));

        AddRow("Dock Style", "Switch between a floating glass capsule, bottom shelf, or bare minimal icons.",
            MakeSegmented(
                [("Capsule", DockVisualStyle.FloatingCapsule), ("Shelf", DockVisualStyle.DockedGlass), ("Minimal", DockVisualStyle.MinimalIcons)],
                s.Style,
                v => Mutate(c => c.Dock.Style = v)));

        AddRow("Visibility Mode", "Smart Dodge hides gracefully when any window maximizes or overlaps the dock.",
            MakeSegmented(
                [("Smart Dodge", DockVisibilityMode.SmartDodge), ("Always Visible", DockVisibilityMode.AlwaysVisible), ("Auto-Hide", DockVisibilityMode.AlwaysAutoHide)],
                s.VisibilityMode,
                v => Mutate(c => c.Dock.VisibilityMode = v)));

        AddRow("Icon Size", "Adjusts dock icon dimensions (auto-scales smoothly on narrow displays).",
            MakeSliderWithReadout(28, 56, s.IconSizePx, v => $"{(int)Math.Round(v)} px",
                v => Mutate(c => c.Dock.IconSizePx = (int)Math.Round(v))));

        AddRow("Icon Spacing", "Horizontal breathing room between dock icons.",
            MakeSliderWithReadout(4, 18, s.ItemSpacingPx, v => $"{(int)Math.Round(v)} px",
                v => Mutate(c => c.Dock.ItemSpacingPx = (int)Math.Round(v))));

        AddRow("Corner Radius", "Roundness of the floating capsule or shelf corners.",
            MakeSliderWithReadout(6, 28, s.CornerRadiusPx, v => $"{(int)Math.Round(v)} px",
                v => Mutate(c => c.Dock.CornerRadiusPx = (int)Math.Round(v))));

        AddRow("Bottom Margin", "Floating gap above the bottom monitor edge (Capsule & Minimal modes).",
            MakeSliderWithReadout(0, 28, s.BottomMarginPx, v => $"{(int)Math.Round(v)} px",
                v => Mutate(c => c.Dock.BottomMarginPx = (int)Math.Round(v))));

        AddRow("Hover Wave Magnification", "Smooth macOS-style raised-cosine wave that gently spreads neighboring icons and breathes the glass capsule.",
            MakeToggle(s.EnableHoverMagnification, v => Mutate(c => c.Dock.EnableHoverMagnification = v)));

        AddRow("Magnification Strength", "Peak hover zoom factor (default 1.28×; drag pinned icons directly on the dock to reorder).",
            MakeSliderWithReadout(105, 155, s.MagnificationStrength * 100.0, v => $"{(v / 100.0):0.00}×",
                v => Mutate(c => c.Dock.MagnificationStrength = Math.Round(v / 100.0, 2))));

        AddRow("Show Spotlight Search Icon", "Adds a quick Search button on the left side of the dock.",
            MakeToggle(s.ShowLauncherButton, v => Mutate(c => c.Dock.ShowLauncherButton = v)));

        AddRow("Show Running Indicators", "Crisp accent pills under open/focused apps (twin dots for multiple windows).",
            MakeToggle(s.ShowRunningIndicators, v => Mutate(c => c.Dock.ShowRunningIndicators = v)));

        AddRow("Show Gliding Tooltips", "Smooth in-window frosted label pill gliding above the hovered icon.",
            MakeToggle(s.ShowTooltips, v => Mutate(c => c.Dock.ShowTooltips = v)));

        AddRow("Show Specular Glass Border", "Subtle 1px bevel highlight rim around the dock capsule.",
            MakeToggle(s.ShowBorder, v => Mutate(c => c.Dock.ShowBorder = v)));

        AddRow("Replace Windows Taskbar", "Hides the native taskbar while Verre runs (emergency toggle: Ctrl+Alt+Shift+T).",
            MakeToggle(s.ReplaceWindowsTaskbar, v => Mutate(c => c.Dock.ReplaceWindowsTaskbar = v)));

        AddRow("Auto-Restore Taskbar on Close or Kill", "Automatically unhides the Windows taskbar even if Verre is force-killed via Task Manager.",
            MakeToggle(s.RestoreTaskbarOnExitOrKill, v => Mutate(c => c.Dock.RestoreTaskbarOnExitOrKill = v)));

        // Pinned Apps Manager
        var pinHeader = new Grid { Margin = new Thickness(0, 18, 0, 8) };
        var pinTitle = new TextBlock { Text = "Pinned Apps", FontSize = 13.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        pinTitle.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
        pinTitle.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        var addBtn = new Button
        {
            Content = "+ Add App (.exe)",
            HorizontalAlignment = HorizontalAlignment.Right,
            Padding = new Thickness(10, 5, 10, 5)
        };
        addBtn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidRowButtonStyle");
        addBtn.SetResourceReference(Control.BackgroundProperty, "AccentSoftFill");
        addBtn.Click += (_, _) => BrowseAndPinApp();

        pinHeader.Children.Add(pinTitle);
        pinHeader.Children.Add(addBtn);
        _contentHost.Children.Add(pinHeader);

        for (int i = 0; i < s.PinnedApps.Count; i++)
        {
            int idx = i;
            var app = s.PinnedApps[i];
            var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var bmp = BitmapHelper.FromBytes(_iconProvider.GetAppIconPng(app.ExecutablePath), decodePixelWidth: 40);
            UIElement iconEl = bmp is not null
                ? new Image { Source = bmp, Width = 18, Height = 18, VerticalAlignment = VerticalAlignment.Center }
                : new TextBlock { Text = "\uE74C", FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
            if (iconEl is TextBlock tb)
            {
                tb.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcons");
                tb.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            }

            var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var name = new TextBlock { Text = app.Name, FontSize = 12.5, FontWeight = FontWeights.Medium };
            name.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            var path = new TextBlock { Text = app.ExecutablePath, FontSize = 10.5, TextTrimming = TextTrimming.CharacterEllipsis };
            path.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            textStack.Children.Add(name);
            textStack.Children.Add(path);
            Grid.SetColumn(textStack, 1);

            var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            actions.Children.Add(MakeSmallIconButton("\uE70E", "Move up", idx > 0, () => MovePinned(idx, -1)));
            actions.Children.Add(MakeSmallIconButton("\uE70D", "Move down", idx < s.PinnedApps.Count - 1, () => MovePinned(idx, 1)));
            actions.Children.Add(MakeSmallIconButton("\uE74D", "Unpin", true, () => RemovePinned(idx), danger: true));
            Grid.SetColumn(actions, 2);

            row.Children.Add(iconEl);
            row.Children.Add(textStack);
            row.Children.Add(actions);
            _contentHost.Children.Add(row);
        }
    }

    private void BrowseAndPinApp()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Choose an application to pin to Verre Dock",
            Filter = "Applications (*.exe)|*.exe|All files (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) != true) return;

        string exePath = dlg.FileName;
        string rawName = System.IO.Path.GetFileNameWithoutExtension(exePath);
        string niceName = string.IsNullOrWhiteSpace(rawName) ? "App" : char.ToUpperInvariant(rawName[0]) + rawName[1..];
        string id = rawName.ToLowerInvariant() + "-" + Guid.NewGuid().ToString("N")[..4];

        Mutate(c => c.Dock.PinnedApps.Add(new PinnedAppEntry(id, niceName, exePath)));
        SelectSection("dock");
    }

    private void MovePinned(int index, int delta)
    {
        Mutate(c =>
        {
            int target = index + delta;
            if (target < 0 || target >= c.Dock.PinnedApps.Count) return;
            (c.Dock.PinnedApps[index], c.Dock.PinnedApps[target]) = (c.Dock.PinnedApps[target], c.Dock.PinnedApps[index]);
        });
        SelectSection("dock");
    }

    private void RemovePinned(int index)
    {
        Mutate(c =>
        {
            if (index >= 0 && index < c.Dock.PinnedApps.Count)
                c.Dock.PinnedApps.RemoveAt(index);
        });
        SelectSection("dock");
    }

    private void RenderAppearanceSection()
    {
        var s = _settingsStore.Current.Theme;
        AddHeading("Appearance & Glass", "One-click layout presets, Tahoe Liquid Rim material, accent tint, and motion accessibility.");

        // One-click tasteful shell presets
        var presetsLabel = new TextBlock { Text = "Quick Look Presets", FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 2, 0, 6) };
        presetsLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        _contentHost.Children.Add(presetsLabel);

        var presetRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
        presetRow.Children.Add(MakeActionChip("Floating Islands", () =>
        {
            Mutate(c =>
            {
                c.TopBar.Style = TopBarVisualStyle.FloatingIslands;
                c.TopBar.TopMarginPx = 4;
                c.TopBar.IslandCornerRadiusPx = 13;
                c.Dock.Style = DockVisualStyle.FloatingCapsule;
                c.Dock.CornerRadiusPx = 18;
                c.Dock.BottomMarginPx = 8;
                c.Dock.ShowBorder = true;
                c.Theme.GlassOpacity = 0.78;
            });
            SelectSection("appearance", animate: false);
        }));
        presetRow.Children.Add(MakeActionChip("Tahoe Classic", () =>
        {
            Mutate(c =>
            {
                c.TopBar.Style = TopBarVisualStyle.FrostedRail;
                c.Dock.Style = DockVisualStyle.FloatingCapsule;
                c.Dock.CornerRadiusPx = 20;
                c.Dock.BottomMarginPx = 10;
                c.Dock.ShowBorder = true;
                c.Theme.GlassOpacity = 0.80;
            });
            SelectSection("appearance", animate: false);
        }));
        presetRow.Children.Add(MakeActionChip("Sleek Shelf", () =>
        {
            Mutate(c =>
            {
                c.TopBar.Style = TopBarVisualStyle.FrostedRail;
                c.Dock.Style = DockVisualStyle.DockedGlass;
                c.Dock.CornerRadiusPx = 14;
                c.Dock.ShowBorder = true;
                c.Theme.GlassOpacity = 0.84;
            });
            SelectSection("appearance", animate: false);
        }));
        presetRow.Children.Add(MakeActionChip("Stealth Minimal", () =>
        {
            Mutate(c =>
            {
                c.TopBar.Style = TopBarVisualStyle.BareTransparent;
                c.Dock.Style = DockVisualStyle.MinimalIcons;
                c.Dock.BottomMarginPx = 6;
                c.Dock.ShowBorder = false;
            });
            SelectSection("appearance", animate: false);
        }));
        _contentHost.Children.Add(presetRow);

        var div = new Border { Height = 1, Margin = new Thickness(0, 0, 0, 4) };
        div.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
        _contentHost.Children.Add(div);

        AddRow("Theme Mode", "Adaptive samples your wallpaper luminance and accent automatically.",
            MakeSegmented(
                [("Adaptive", ThemeModePreference.AdaptiveWallpaper), ("Dark Glass", ThemeModePreference.DarkGlass), ("Light Glass", ThemeModePreference.LightGlass)],
                s.Mode,
                v => Mutate(c => c.Theme.Mode = v)));

        AddRow("Accent Color", "Choose wallpaper-adaptive tint or a crisp curated accent.",
            MakeAccentSwatches(s.Accent, v => Mutate(c => c.Theme.Accent = v)));

        AddRow("Glass Opacity", "Controls tint density behind the top bar, dock, and flyouts.",
            MakeSliderWithReadout(35, 96, s.GlassOpacity * 100.0, v => $"{(int)Math.Round(v)}%",
                v => Mutate(c => c.Theme.GlassOpacity = Math.Round(v / 100.0, 2))));

        AddRow("Specular Rim Intensity", "Brightness of the 1px directional glass edge highlight.",
            MakeSliderWithReadout(20, 150, s.SpecularRimIntensity * 100.0, v => $"{(int)Math.Round(v)}%",
                v => Mutate(c => c.Theme.SpecularRimIntensity = Math.Round(v / 100.0, 2))));

        AddRow("Respect Reduce Motion", "Replaces spring travel with clean fades when Windows Animations are off.",
            MakeToggle(s.RespectReduceMotion, v => Mutate(c => c.Theme.RespectReduceMotion = v)));
    }

    private void RenderWidgetsSection()
    {
        AddHeading("Modular Top Bar Widgets", "Toggle any registered ITopBarWidget live without restarting Verre.");

        foreach (var widget in _widgets)
        {
            bool enabled = _settingsStore.Current.IsWidgetEnabled(widget.Id);
            bool locked = string.Equals(widget.Id, "system-menu", StringComparison.OrdinalIgnoreCase);

            var toggle = MakeToggle(enabled, v => Mutate(c => c.EnabledWidgets[widget.Id] = v));
            toggle.IsEnabled = !locked;
            if (locked) toggle.ToolTip = "Keep the Verre menu enabled for quick access to Settings and Taskbar Restore.";

            AddRow(
                widget.DisplayName,
                $"Zone: {widget.Zone}  ·  ID: \"{widget.Id}\"",
                toggle);
        }
    }

    private void RenderConfigSection()
    {
        AddHeading("Config File & Safety", "Direct access to JSON configuration, documentation, and emergency taskbar controls.");

        var pathBox = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 9, 12, 9),
            Margin = new Thickness(0, 4, 0, 12)
        };
        pathBox.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");
        var pathText = new TextBlock
        {
            Text = _settingsStore.SettingsFilePath,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap
        };
        pathText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        pathBox.Child = pathText;
        _contentHost.Children.Add(pathBox);

        var actionsRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 14) };
        actionsRow.Children.Add(MakeActionChip("Open settings.json", () => LaunchFile(_settingsStore.SettingsFilePath)));
        actionsRow.Children.Add(MakeActionChip("Open SETTINGS_REFERENCE.md", () =>
        {
            string doc = System.IO.Path.Combine(AppContext.BaseDirectory, "SETTINGS_REFERENCE.md");
            if (File.Exists(doc)) LaunchFile(doc);
        }));
        actionsRow.Children.Add(MakeActionChip("Reload from Disk", () =>
        {
            _settingsStore.Reload();
            SelectSection(_activeSection);
        }));
        _contentHost.Children.Add(actionsRow);

        AddRow("Auto-Restore Taskbar on Close or Kill", "Out-of-process watchdog automatically unhides the Windows taskbar even on Task Manager force-kill.",
            MakeToggle(_settingsStore.Current.Dock.RestoreTaskbarOnExitOrKill, v => Mutate(c => c.Dock.RestoreTaskbarOnExitOrKill = v)));

        AddRow("Native Windows Taskbar", "Emergency hotkey: Ctrl + Alt + Shift + T.",
            MakeActionChip(_taskbarGuard.IsNativeTaskbarHidden ? "Restore Taskbar Now" : "Hide Taskbar", () =>
            {
                _taskbarGuard.ToggleNativeTaskbar();
                SelectSection("config", animate: false);
            }));

        AddRow("Reset Configuration", "Restore all Verre settings back to clean defaults.",
            MakeActionChip("Reset to Defaults", () =>
            {
                _settingsStore.Save(new ShellSettings());
                SelectSection("config");
            }, danger: true));
    }

    private void AddHeading(string title, string subtitle)
    {
        var h = new TextBlock
        {
            Text = title,
            FontSize = 18,
            FontWeight = FontWeights.SemiBold
        };
        h.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
        h.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        var sub = new TextBlock
        {
            Text = subtitle,
            FontSize = 12,
            Margin = new Thickness(0, 3, 0, 14),
            TextWrapping = TextWrapping.Wrap
        };
        sub.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

        _contentHost.Children.Add(h);
        _contentHost.Children.Add(sub);
    }

    private void AddRow(string label, string description, UIElement control)
    {
        var grid = new Grid { Margin = new Thickness(0, 10, 0, 10) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
        var lbl = new TextBlock { Text = label, FontSize = 13, FontWeight = FontWeights.Medium };
        lbl.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        var desc = new TextBlock { Text = description, FontSize = 11.5, Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap };
        desc.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        left.Children.Add(lbl);
        left.Children.Add(desc);

        Grid.SetColumn(control, 1);
        grid.Children.Add(left);
        grid.Children.Add(control);
        _contentHost.Children.Add(grid);

        var div = new Border { Height = 1 };
        div.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
        _contentHost.Children.Add(div);
    }

    private static CheckBox MakeToggle(bool initial, Action<bool> onChanged)
    {
        var cb = new CheckBox { IsChecked = initial };
        cb.SetResourceReference(FrameworkElement.StyleProperty, "LiquidToggleSwitchStyle");
        cb.Checked += (_, _) => onChanged(true);
        cb.Unchecked += (_, _) => onChanged(false);
        return cb;
    }

    private static UIElement MakeSliderWithReadout(double min, double max, double initial, Func<double, string> format, Action<double> onChanged)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var readout = new TextBlock
        {
            Text = format(initial),
            Width = 52,
            FontSize = 11.5,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        };
        readout.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        Typography.SetNumeralAlignment(readout, FontNumeralAlignment.Tabular);

        var slider = new Slider { Minimum = min, Maximum = max, Value = initial, Width = 148, VerticalAlignment = VerticalAlignment.Center };
        slider.SetResourceReference(FrameworkElement.StyleProperty, "LiquidSliderStyle");
        slider.ValueChanged += (_, e) =>
        {
            readout.Text = format(e.NewValue);
            onChanged(e.NewValue);
        };

        panel.Children.Add(readout);
        panel.Children.Add(slider);
        return panel;
    }

    private static UIElement MakeSegmented<T>(IReadOnlyList<(string Label, T Value)> options, T current, Action<T> onSelect)
    {
        var wrap = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(3),
            VerticalAlignment = VerticalAlignment.Center
        };
        wrap.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");

        var strip = new StackPanel { Orientation = Orientation.Horizontal };
        var buttons = new List<(Button Btn, T Val)>();

        foreach (var opt in options)
        {
            var btn = new Button
            {
                Content = opt.Label,
                Padding = new Thickness(9, 4, 9, 4),
                FontSize = 11.5
            };
            btn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
            if (EqualityComparer<T>.Default.Equals(opt.Value, current))
                btn.SetResourceReference(Control.BackgroundProperty, "AccentSoftFill");

            var captured = opt.Value;
            btn.Click += (_, _) =>
            {
                foreach (var item in buttons)
                {
                    if (EqualityComparer<T>.Default.Equals(item.Val, captured))
                        item.Btn.SetResourceReference(Control.BackgroundProperty, "AccentSoftFill");
                    else
                        item.Btn.Background = Brushes.Transparent;
                }
                onSelect(captured);
            };
            buttons.Add((btn, opt.Value));
            strip.Children.Add(btn);
        }

        wrap.Child = strip;
        return wrap;
    }

    private static UIElement MakeAccentSwatches(AccentPreset current, Action<AccentPreset> onSelect)
    {
        var specs = new (AccentPreset Preset, string Label, Brush Swatch)[]
        {
            (AccentPreset.AdaptiveWallpaper, "Adaptive (wallpaper)", new LinearGradientBrush(Color.FromRgb(91, 164, 255), Color.FromRgb(164, 128, 255), 45)),
            (AccentPreset.SkyBlue, "Sky Blue", new SolidColorBrush(Color.FromRgb(91, 164, 255))),
            (AccentPreset.Indigo, "Indigo", new SolidColorBrush(Color.FromRgb(142, 132, 255))),
            (AccentPreset.Sage, "Sage", new SolidColorBrush(Color.FromRgb(64, 214, 164))),
            (AccentPreset.Amber, "Amber", new SolidColorBrush(Color.FromRgb(255, 184, 77))),
            (AccentPreset.Rose, "Rose", new SolidColorBrush(Color.FromRgb(255, 118, 152))),
            (AccentPreset.Monochrome, "Monochrome", new SolidColorBrush(Color.FromRgb(212, 220, 232)))
        };

        var strip = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var rings = new List<(Border Ring, AccentPreset Preset)>();

        foreach (var spec in specs)
        {
            var dot = new Border
            {
                Width = 18,
                Height = 18,
                CornerRadius = new CornerRadius(9),
                Background = spec.Swatch,
                Cursor = Cursors.Hand
            };

            var ring = new Border
            {
                Width = 24,
                Height = 24,
                CornerRadius = new CornerRadius(12),
                Margin = new Thickness(3, 0, 3, 0),
                BorderThickness = new Thickness(spec.Preset == current ? 1.5 : 0),
                Padding = new Thickness(1.5),
                ToolTip = spec.Label,
                Child = dot
            };
            ring.SetResourceReference(Border.BorderBrushProperty, "TextPrimaryBrush");

            var captured = spec.Preset;
            ring.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                foreach (var item in rings)
                    item.Ring.BorderThickness = new Thickness(item.Preset == captured ? 1.5 : 0);
                onSelect(captured);
            };

            rings.Add((ring, spec.Preset));
            strip.Children.Add(ring);
        }

        return strip;
    }

    private static Button MakeSmallIconButton(string glyph, string tooltip, bool enabled, Action onClick, bool danger = false)
    {
        var icon = new TextBlock { Text = glyph, FontSize = 12 };
        icon.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcons");
        icon.SetResourceReference(TextBlock.ForegroundProperty, danger ? "StateDangerBrush" : "TextSecondaryBrush");

        var btn = new Button
        {
            Content = icon,
            Width = 26,
            Height = 26,
            Padding = new Thickness(0),
            Margin = new Thickness(2, 0, 0, 0),
            ToolTip = tooltip,
            IsEnabled = enabled
        };
        btn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Button MakeActionChip(string label, Action onClick, bool danger = false)
    {
        var btn = new Button
        {
            Content = label,
            Margin = new Thickness(0, 0, 8, 6),
            Padding = new Thickness(12, 6, 12, 6),
            FontSize = 12
        };
        btn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidRowButtonStyle");
        btn.SetResourceReference(Control.BackgroundProperty, "SubtleControlFill");
        if (danger)
            btn.SetResourceReference(Control.ForegroundProperty, "StateDangerBrush");
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static void LaunchFile(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
    }
}
