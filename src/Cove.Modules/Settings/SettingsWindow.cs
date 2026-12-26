using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using Cove.Core.Compose;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.Core.Physics;
using Cove.DesignSystem.Controls;
using Cove.DesignSystem.Motion;

namespace Cove.Modules.Settings;

/// <summary>
/// macOS System Settings / Linear-grade Cove Indirect Glass Settings UI for Cove.
/// Features grouped sidebar navigation with unified CoveIcons, card-grouped setting rows
/// (zero divider soup), visual Quick Look preset schematics, concentric segmented controls,
/// tactile keycap shortcut tables, live theme backdrop sync, and 120Hz spring transitions.
/// </summary>
public sealed class SettingsWindow : AcrylicGlassWindow
{
    private static readonly SolidColorBrush PresetNotchBrush = CreateFrozenBrush(Color.FromRgb(10, 12, 16));

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }

    private readonly ISettingsStore _settingsStore;
    private readonly ITaskbarGuard _taskbarGuard;
    private readonly IWorkspaceService _workspaceService;
    private readonly IStartupService _startupService;
    private readonly IAppUpdateService _updateService;
    private readonly IShellActions _shellActions;
    private readonly IBitmapIconCache _iconCache;
    private readonly IReadOnlyList<WidgetDescriptor> _widgets;

    private readonly SpringHost _springHost = new();
    private readonly DampedSpring _openSpring = new(0, SpringConfig.SpotlightOpen);
    private readonly DampedSpring _sectionSpring = new(1, SpringConfig.FlyoutOpen);
    private readonly TranslateTransform _sectionSlide = new(0, 0);

    private readonly DispatcherTimer _sliderPreviewTimer;
    private readonly DispatcherTimer _sliderSaveTimer;
    private bool _sliderPreviewDirty;
    private bool _sliderDiskDirty;

    private readonly StackPanel _navPanel;
    private readonly ScrollViewer _contentScroller;
    private readonly StackPanel _contentHost;
    private readonly Dictionary<string, NavItemRef> _navItems = new();
    private StackPanel? _pinnedAppsStack;
    private long _pinnedListGen;
    private string? _selectedNavId;
    private string _activeSection = "top-bar";

    public SettingsWindow(
        ISettingsStore settingsStore,
        ITaskbarGuard taskbarGuard,
        IWorkspaceService workspaceService,
        IStartupService startupService,
        IAppUpdateService updateService,
        IShellActions shellActions,
        IBitmapIconCache iconCache,
        IEnumerable<ITopBarWidget> widgets)
        : this(
            settingsStore,
            taskbarGuard,
            workspaceService,
            startupService,
            updateService,
            shellActions,
            iconCache,
            widgets.Select(w => new WidgetDescriptor(w.Id, w.DisplayName, w.Zone, w.Order)))
    {
    }

    public SettingsWindow(
        ISettingsStore settingsStore,
        ITaskbarGuard taskbarGuard,
        IWorkspaceService workspaceService,
        IStartupService startupService,
        IAppUpdateService updateService,
        IShellActions shellActions,
        IBitmapIconCache iconCache,
        IEnumerable<WidgetDescriptor>? widgetDescriptors = null)
    {
        _settingsStore = settingsStore;
        _taskbarGuard = taskbarGuard;
        _workspaceService = workspaceService;
        _startupService = startupService;
        _updateService = updateService;
        _shellActions = shellActions;
        _iconCache = iconCache;
        _widgets = (widgetDescriptors ?? ShellWidgetCatalog.BuiltIn).OrderBy(w => w.Zone).ThenBy(w => w.Order).ToList();

        _sliderPreviewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _sliderPreviewTimer.Tick += (_, _) => FlushSliderPreview();

        _sliderSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _sliderSaveTimer.Tick += (_, _) => FlushSliderChanges();

        Title = "Cove Settings";
        Width = 884;
        Height = 640;
        MinWidth = 760;
        MinHeight = 520;
        // Keep ResizeMode.NoResize so Windows 11 WS_THICKFRAME never paints a light Aero frame
        // over ACCENT_ENABLE_ACRYLICBLURBEHIND; smooth resizing is handled by a clean corner Thumb.
        ResizeMode = ResizeMode.NoResize;
        Topmost = false;
        ShowInTaskbar = true;
        HideFromTaskSwitcher = false;
        DarkAcrylicAlpha = 230;
        LightAcrylicAlpha = 240;
        GlassCornerRadius = new CornerRadius(8);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var shellGrid = new Grid();
        shellGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(48) });
        shellGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1) });
        shellGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // 1. Top draggable chrome bar
        shellGrid.Children.Add(BuildTitleBar());

        var titleDivider = CoveUiChrome.MakeHairlineDivider(verticalMargin: 0);
        Grid.SetRow(titleDivider, 1);
        shellGrid.Children.Add(titleDivider);

        // 2. Two-column Operate body: Grouped sidebar + Grouped detail pane
        var bodyGrid = new Grid();
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(bodyGrid, 2);

        _navPanel = new StackPanel { Margin = new Thickness(12, 12, 12, 16) };

        AddNavGroup("SHELL", first: true);
        AddNavItem("top-bar", CoveIcons.TopBarLayout, "Top Bar");
        AddNavItem("notch", CoveIcons.NotchPill, "Center Cove & OSD");
        AddNavItem("dock", CoveIcons.DockLayout, "Bottom Dock");
        AddNavItem("widgets", CoveIcons.LayoutGrid, "Widgets");

        AddNavGroup("UTILITIES");
        AddNavItem("workspaces", CoveIcons.Layers, "Workspaces & Alt+Tab");
        AddNavItem("spotlight", CoveIcons.Search, "Cove Command");
        AddNavItem("utilities", CoveIcons.Clipboard, "Super Utilities");

        AddNavGroup("SYSTEM");
        AddNavItem("appearance", CoveIcons.Palette, "Appearance");
        AddNavItem("hotkeys", CoveIcons.Keyboard, "Hotkeys & Startup");
        AddNavItem("config", CoveIcons.Sliders, "Config & Safety");

        var navScroller = new ScrollViewer { Content = _navPanel };
        navScroller.SetResourceReference(FrameworkElement.StyleProperty, "LiquidThinScrollViewer");
        bodyGrid.Children.Add(navScroller);

        var railDivider = new Border { Width = 1 };
        railDivider.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
        Grid.SetColumn(railDivider, 1);
        bodyGrid.Children.Add(railDivider);

        _contentHost = new StackPanel
        {
            Margin = new Thickness(28, 20, 28, 28),
            RenderTransform = _sectionSlide
        };
        _contentScroller = new ScrollViewer { Content = _contentHost };
        _contentScroller.SetResourceReference(FrameworkElement.StyleProperty, "LiquidThinScrollViewer");
        Grid.SetColumn(_contentScroller, 2);
        bodyGrid.Children.Add(_contentScroller);

        shellGrid.Children.Add(bodyGrid);

        // Clean corner resize thumb (preserves ResizeMode.NoResize so DWM Acrylic stays pure dark/light glass)
        var resizeThumb = new Thumb
        {
            Width = 14,
            Height = 14,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Cursor = Cursors.SizeNWSE,
            Opacity = 0.01,
            ToolTip = "Drag to resize"
        };
        resizeThumb.DragDelta += (_, e) =>
        {
            Width = Math.Clamp(Width + e.HorizontalChange, MinWidth, Math.Max(MinWidth, SystemParameters.WorkArea.Width - 48));
            Height = Math.Clamp(Height + e.VerticalChange, MinHeight, Math.Max(MinHeight, SystemParameters.WorkArea.Height - 48));
        };
        Grid.SetRow(resizeThumb, 2);
        shellGrid.Children.Add(resizeThumb);

        SetGlassContent(shellGrid, new Thickness(0));

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Close();
        };

        Loaded += (_, _) =>
        {
            _springHost.RespectReduceMotion = _settingsStore.Current.Theme.RespectReduceMotion;
            _openSpring.SnapTo(0);
            ApplySpringPresence(0, slideDistanceDip: -8, minScale: 0.976);
            _springHost.Animate(_openSpring, 1.0, p => ApplySpringPresence(p, slideDistanceDip: -8, minScale: 0.976), SpringConfig.SpotlightOpen);
        };

        Closed += (_, _) =>
        {
            FlushSliderChanges();
            _springHost.Dispose();
        };

        SelectSection("top-bar", animate: false, resetScroll: true);
    }

    private UIElement BuildTitleBar()
    {
        var bar = new Grid { Background = Brushes.Transparent, Margin = new Thickness(16, 0, 12, 0) };
        bar.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed)
                DragMove();
        };

        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var brandMark = new Border
        {
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = CoveIcons.Create(CoveIcons.CoveMark, 15, "AccentBrush", strokeThickness: 1.85)
        };

        var title = new TextBlock
        {
            Text = "Cove Settings",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        title.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        var liveDot = new Ellipse { Width = 6, Height = 6, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center };
        liveDot.SetResourceReference(Shape.FillProperty, "StateSuccessBrush");

        var liveLbl = new TextBlock { Text = "Live Sync", FontSize = 10.5, FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center };
        liveLbl.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        var liveRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        liveRow.Children.Add(liveDot);
        liveRow.Children.Add(liveLbl);

        var livePill = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(12, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "All changes save atomically to settings.json",
            Child = liveRow
        };
        livePill.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");

        left.Children.Add(brandMark);
        left.Children.Add(title);
        left.Children.Add(livePill);
        bar.Children.Add(left);

        var winCtrls = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };

        var minBtn = new Button
        {
            Content = CoveIcons.Create(CoveIcons.Minimize, 12, "TextSecondaryBrush"),
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 4, 0),
            ToolTip = "Minimize"
        };
        minBtn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
        minBtn.Click += (_, _) => WindowState = WindowState.Minimized;

        var closeBtn = new Button
        {
            Content = CoveIcons.Create(CoveIcons.Close, 12, "TextSecondaryBrush"),
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            ToolTip = "Close (Esc)"
        };
        closeBtn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
        closeBtn.Click += (_, _) => Close();

        winCtrls.Children.Add(minBtn);
        winCtrls.Children.Add(closeBtn);
        bar.Children.Add(winCtrls);

        return bar;
    }

    private void AddNavGroup(string title, bool first = false)
    {
        var lbl = new TextBlock
        {
            Text = title,
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(10, first ? 2 : 14, 8, 6),
            Opacity = 0.72
        };
        lbl.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        _navPanel.Children.Add(lbl);
    }

    private void AddNavItem(string id, string iconPath, string label)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var activeBar = new Border
        {
            Width = 3,
            Height = 14,
            CornerRadius = new CornerRadius(1.5),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Hidden
        };
        activeBar.SetResourceReference(Border.BackgroundProperty, "AccentBrush");

        var icon = CoveIcons.Create(iconPath, 13.5, "TextSecondaryBrush");
        var iconHost = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = icon
        };
        Grid.SetColumn(iconHost, 1);

        var text = new TextBlock
        {
            Text = label,
            FontSize = 12.5,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        text.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        Grid.SetColumn(text, 2);

        grid.Children.Add(activeBar);
        grid.Children.Add(iconHost);
        grid.Children.Add(text);

        var btn = new Button
        {
            Content = grid,
            Margin = new Thickness(0, 1, 0, 1),
            Padding = new Thickness(6, 7, 10, 7),
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        btn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidRowButtonStyle");
        btn.Click += (_, _) => SelectSection(id, animate: true, resetScroll: true);

        _navItems[id] = new NavItemRef(btn, activeBar, icon, text);
        _navPanel.Children.Add(btn);
    }

    private static void ApplyNavItemState(NavItemRef item, bool active)
    {
        if (active)
            item.Button.SetResourceReference(Control.BackgroundProperty, "AccentSoftFill");
        else
            item.Button.Background = Brushes.Transparent;

        item.ActiveBar.Visibility = active ? Visibility.Visible : Visibility.Hidden;
        CoveIcons.SetBrushKey(item.Icon, active ? "AccentBrush" : "TextSecondaryBrush");
        item.Label.SetResourceReference(TextBlock.ForegroundProperty, active ? "TextPrimaryBrush" : "TextSecondaryBrush");
        item.Label.FontWeight = active ? FontWeights.SemiBold : FontWeights.Medium;
    }

    public void SelectSectionById(string? sectionId)
    {
        if (string.IsNullOrWhiteSpace(sectionId)) return;
        if (_navItems.ContainsKey(sectionId))
            SelectSection(sectionId, animate: false, resetScroll: true);
    }

    private void SelectSection(string sectionId, bool animate = true, bool resetScroll = true)
    {
        _activeSection = sectionId;
        _pinnedAppsStack = null;

        if (_selectedNavId is not null && _selectedNavId != sectionId && _navItems.TryGetValue(_selectedNavId, out var prevNav))
            ApplyNavItemState(prevNav, active: false);
        if (_navItems.TryGetValue(sectionId, out var nextNav))
            ApplyNavItemState(nextNav, active: true);
        _selectedNavId = sectionId;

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

        if (resetScroll)
            _contentScroller.ScrollToTop();

        if (animate)
        {
            _sectionSpring.SnapTo(0);
            _contentHost.Opacity = 0;
            _sectionSlide.Y = 6;
            _springHost.Animate(_sectionSpring, 1.0, p =>
            {
                _contentHost.Opacity = Math.Clamp(p, 0, 1);
                _sectionSlide.Y = 6.0 * (1.0 - Math.Clamp(p, 0, 1.02));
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
        FlushSliderChanges();
        var cur = _settingsStore.Current;
        update(cur);
        _settingsStore.Save(cur);
    }

    private void MutateSlider(Action<ShellSettings> update)
    {
        var cur = _settingsStore.Current;
        update(cur);
        _sliderPreviewDirty = true;
        _sliderDiskDirty = true;
        if (!_sliderPreviewTimer.IsEnabled)
            _sliderPreviewTimer.Start();
        _sliderSaveTimer.Stop();
        _sliderSaveTimer.Start();
    }

    private void FlushSliderPreview()
    {
        _sliderPreviewTimer.Stop();
        if (!_sliderPreviewDirty) return;
        _sliderPreviewDirty = false;
        _settingsStore.NotifyPreview(_settingsStore.Current);
    }

    private void FlushSliderChanges()
    {
        _sliderPreviewTimer.Stop();
        _sliderSaveTimer.Stop();
        if (_sliderPreviewDirty)
        {
            _sliderPreviewDirty = false;
            _settingsStore.NotifyPreview(_settingsStore.Current);
        }
        if (_sliderDiskDirty)
        {
            _sliderDiskDirty = false;
            _settingsStore.PersistCurrent();
        }
    }

    private void CancelPendingSliderSave()
    {
        _sliderPreviewTimer.Stop();
        _sliderSaveTimer.Stop();
        _sliderPreviewDirty = false;
        _sliderDiskDirty = false;
    }

    private void RenderTopBarSection()
    {
        var s = _settingsStore.Current.TopBar;
        AddHeading("Top Bar", "Minimal top bar anchored cleanly to your primary display.");

        AddGroup("Style & Geometry",
            MakeSettingRow("Visual Style", "Frosted Rail spans edge-to-edge with Acrylic blur; Floating Islands wraps zones in glass pills.",
                MakeSegmented(
                    [("Frosted Rail", TopBarVisualStyle.FrostedRail), ("Islands", TopBarVisualStyle.FloatingIslands), ("Bare", TopBarVisualStyle.BareTransparent)],
                    s.Style,
                    v => Mutate(c => c.TopBar.Style = v))),
            MakeSettingRow("Bar Height", "Device-independent height in pixels (default 30px).",
                MakeSliderWithReadout(26, 48, s.HeightPx, v => $"{(int)Math.Round(v)} px",
                    v => MutateSlider(c => c.TopBar.HeightPx = (int)Math.Round(v)))),
            MakeSettingRow("Top Floating Margin", "Gap above Floating Islands from the top screen edge.",
                MakeSliderWithReadout(2, 12, s.TopMarginPx, v => $"{(int)Math.Round(v)} px",
                    v => MutateSlider(c => c.TopBar.TopMarginPx = (int)Math.Round(v)))),
            MakeSettingRow("Side Edge Padding", "Breathing room between bar clusters and screen edges.",
                MakeSliderWithReadout(2, 24, s.HorizontalPaddingPx, v => $"{(int)Math.Round(v)} px",
                    v => MutateSlider(c => c.TopBar.HorizontalPaddingPx = (int)Math.Round(v)))),
            MakeSettingRow("Island Corner Radius", "Pill curvature for Floating Islands (default 12px).",
                MakeSliderWithReadout(6, 18, s.IslandCornerRadiusPx, v => $"{(int)Math.Round(v)} px",
                    v => MutateSlider(c => c.TopBar.IslandCornerRadiusPx = (int)Math.Round(v)))));

        AddGroup("Indicators & Behavior",
            MakeSettingRow("Clock Format", "Display format on the far right (custom .NET strings supported in settings.json).",
                MakeSegmented(
                    [("Thu Dec 24 11:50", "ddd MMM d  HH:mm"), ("Thu, 11:50", "ddd, HH:mm"), ("11:50 AM", "h:mm tt")],
                    s.ClockFormat,
                    v => Mutate(c => c.TopBar.ClockFormat = v))),
            MakeSettingRow("Show Battery Percentage", "Display numeric percentage beside the vector battery glyph.",
                MakeToggle(s.ShowBatteryPercent, v => Mutate(c => c.TopBar.ShowBatteryPercent = v))),
            MakeSettingRow("Show Live System Stats Pill", "Display compact CPU/RAM/Network readout in the right menu bar.",
                MakeToggle(s.ShowLiveTelemetry, v => Mutate(c => c.TopBar.ShowLiveTelemetry = v))),
            MakeSettingRow("Host System Tray Icons", "Mirror background app tray icons in Control Center and allow pinning icons to the top bar.",
                MakeToggle(s.EnableSystemTrayHost, v => Mutate(c => c.TopBar.EnableSystemTrayHost = v))),
            MakeSettingRow("AI Plan Limits Ring (Opt-In)", "Show quiet circular usage rings for local Claude Code / T3 Code / custom JSON usage limits.",
                MakeToggle(_settingsStore.Current.AiUsage.Enabled, v => Mutate(c =>
                {
                    c.AiUsage.Enabled = v;
                    c.EnabledWidgets["ai-usage"] = v;
                }))),
            MakeSettingRow("Reserve Screen Space (AppBar)", "Maximized windows snap below the top bar instead of hiding beneath it.",
                MakeToggle(s.ReserveAppBarSpace, v => Mutate(c => c.TopBar.ReserveAppBarSpace = v))),
            MakeSettingRow("Hide on Fullscreen", "Auto-hide Cove during fullscreen games or videos for zero FPS impact.",
                MakeToggle(s.HideOnFullscreen, v => Mutate(c => c.TopBar.HideOnFullscreen = v))));
    }

    private void RenderNotchSection()
    {
        var s = _settingsStore.Current.Notch;
        var osd = _settingsStore.Current.Osd;
        AddHeading("Center Cove & OSD", "Single-surface 120Hz recessed bay with Media, Privacy Dots, Drop Shelf, and Focus Timer.");

        AddGroup("Center Cove Appearance",
            MakeSettingRow("Cove Style", "Recessed Cove anchors flush to the top edge; Floating Pill hovers centered in the top bar.",
                MakeSegmented(
                    [("Recessed Cove", NotchVisualStyle.MacNotch), ("Floating Pill", NotchVisualStyle.FloatingPill)],
                    s.Style,
                    v => Mutate(c => c.Notch.Style = v))),
            MakeSettingRow("Idle Appearance", "How the Center Cove rests when no media, privacy alert, or timer is active.",
                MakeSegmented(
                    [("Minimal Cove", NotchIdleMode.MinimalPill), ("Hidden Until Active", NotchIdleMode.HiddenUntilActive)],
                    s.IdleMode,
                    v => Mutate(c => c.Notch.IdleMode = v))),
            MakeSettingRow("Expand on Hover", "Morph open smoothly when the pointer rests over the center pill.",
                MakeToggle(s.ExpandOnHover, v => Mutate(c => c.Notch.ExpandOnHover = v))),
            MakeSettingRow("Hover Expand Delay", "Prevents accidental opens when sweeping across the top edge.",
                MakeSliderWithReadout(50, 600, s.HoverExpandDelayMs, v => $"{(int)Math.Round(v)} ms",
                    v => MutateSlider(c => c.Notch.HoverExpandDelayMs = (int)Math.Round(v)))));

        AddGroup("Media, Privacy & Unified OSD",
            MakeSettingRow("Live Mic & Camera Privacy Dots", "Shows amber/green indicators whenever an app accesses your microphone or webcam.",
                MakeToggle(s.ShowPrivacyIndicators, v => Mutate(c => c.Notch.ShowPrivacyIndicators = v))),
            MakeSettingRow("Offline 2FA / OTP Code Detection", "Locally spot verification codes in Windows notifications and show a 1-click Copy chip in Center Cove.",
                MakeToggle(s.EnableOtpDetection, v => Mutate(c => c.Notch.EnableOtpDetection = v))),
            MakeSettingRow("Screenshot Landing & Quick Markup", "Briefly land new screenshots in Center Cove for instant drag-out or quick Draw annotation.",
                MakeToggle(s.EnableScreenshotLanding, v => Mutate(c => c.Notch.EnableScreenshotLanding = v))),
            MakeSettingRow("Next Calendar Event Glance", "Briefly glance upcoming Agenda / .ics events in Center Cove 15 minutes before start.",
                MakeToggle(_settingsStore.Current.Calendar.ShowNextEventInNotch, v => Mutate(c => c.Calendar.ShowNextEventInNotch = v))),
            MakeSettingRow("Synced Lyrics (LRCLIB)", "Fetch timestamped .lrc lyrics automatically for the active song.",
                MakeToggle(s.EnableSyncedLyrics, v => Mutate(c => c.Notch.EnableSyncedLyrics = v))),
            MakeSettingRow("Unified Notch OSD", "Morph Volume, Brightness, Workspace switches, and CapsLock inside the notch.",
                MakeToggle(osd.Enabled, v => Mutate(c => c.Osd.Enabled = v))),
            MakeSettingRow("Volume & Brightness OSD", "Display liquid progress bar inside the notch on hardware key changes.",
                MakeToggle(osd.ShowVolume, v => Mutate(c => { c.Osd.ShowVolume = v; c.Osd.ShowBrightness = v; }))),
            MakeSettingRow("Workspace & CapsLock OSD", "Briefly confirm Alt+1..9 switches and CapsLock toggles.",
                MakeToggle(osd.ShowWorkspaceSwitch, v => Mutate(c => { c.Osd.ShowWorkspaceSwitch = v; c.Osd.ShowCapsLock = v; }))));
    }

    private void RenderWorkspacesSection()
    {
        var ws = _settingsStore.Current.Workspaces;
        var at = _settingsStore.Current.AltTab;
        AddHeading("Workspaces & Alt+Tab", "Instant DWM-cloaked workspaces (Alt+1..9), keyboard snapping, and 120Hz live DWM Alt+Tab.");

        AddGroup("Cloak Workspaces & Tiling",
            MakeSettingRow("Enable Cloak Workspaces", "Switch workspaces in <5ms with Alt+1..9 and move windows with Alt+Shift+1..9.",
                MakeToggle(ws.Enabled, v => Mutate(c => c.Workspaces.Enabled = v))),
            MakeSettingRow("Strict Workspace Dock Filtering", "Show only the active workspace's running apps (+ pinned apps) in the Dock.",
                MakeToggle(ws.DockFilterCurrentWorkspace, v => Mutate(c => c.Workspaces.DockFilterCurrentWorkspace = v))),
            MakeSettingRow("Follow Moved Window", "Automatically switch to the destination workspace after Alt+Shift+1..9.",
                MakeToggle(ws.FollowMovedWindow, v => Mutate(c => c.Workspaces.FollowMovedWindow = v))),
            MakeSettingRow("Default Auto-Tiling (BSP)", "Start new workspaces in Hyprland-style BSP tiling (toggle per workspace with Alt+T).",
                MakeToggle(ws.DefaultAutoTile, v => Mutate(c => c.Workspaces.DefaultAutoTile = v))),
            MakeSettingRow("Window Gaps", "Uniform spacing used by Win+Alt+Arrows snapping and BSP auto-tiling.",
                MakeSliderWithReadout(0, 24, ws.GapOuterPx, v => $"{(int)Math.Round(v)} px",
                    v => MutateSlider(c => { int g = (int)Math.Round(v); c.Workspaces.GapOuterPx = g; c.Workspaces.GapInnerPx = g; }))),
            MakeSettingRow("Emergency Workspace Recovery", "Immediately uncloak every background window across all workspaces (Ctrl+Alt+Shift+W).",
                MakeActionButton("Restore All Windows", () => _workspaceService.RestoreAllWindows())));

        AddGroup("Fluid Alt+Tab Switcher",
            MakeSettingRow("Replace Native Alt+Tab", "Live DWM preview strip (type to filter, 1–9 jump, Del close, Shift+1–9 move workspace).",
                MakeToggle(at.Enabled, v => Mutate(c => c.AltTab.Enabled = v))),
            MakeSettingRow("Current Workspace Default", "Start Alt+Tab filtered to the active workspace (press Space while holding Alt for all).",
                MakeToggle(at.CurrentWorkspaceOnlyDefault, v => Mutate(c => c.AltTab.CurrentWorkspaceOnlyDefault = v))),
            MakeSettingRow("Hardware DWM Live Thumbnails", "Render live 60/120Hz GPU window previews inside Alt+Tab cards.",
                MakeToggle(at.ShowLiveThumbnails, v => Mutate(c => c.AltTab.ShowLiveThumbnails = v))),
            MakeSettingRow("Same-App Cycling (Alt+`)", "Cycle between windows of the focused application.",
                MakeToggle(at.EnableSameAppCycle, v => Mutate(c => c.AltTab.EnableSameAppCycle = v))));
    }

    private void RenderSpotlightSection()
    {
        var sp = _settingsStore.Current.Spotlight;
        AddHeading("Cove Command", "Pre-warmed Indirect Glass launcher (Alt+Space) with Everything IPC, inline tools, and Ctrl+K Actions.");

        AddGroup("Search & Ranking",
            MakeSettingRow("Enable Cove Command", "Open Cove Command instantaneously with Alt+Space.",
                MakeToggle(sp.Enabled, v => Mutate(c => c.Spotlight.Enabled = v))),
            MakeSettingRow("Voidtools Everything IPC", "Query running Everything.exe via WM_COPYDATA for <2ms full-drive file search.",
                MakeToggle(sp.EnableEverythingIpc, v => Mutate(c => c.Spotlight.EnableEverythingIpc = v))),
            MakeSettingRow("Smart On-Demand Preview Pane", "Auto-open preview for colors, images, and clipboard items; toggle anytime with Ctrl+P.",
                MakeToggle(sp.EnablePreviewPane, v => Mutate(c => c.Spotlight.EnablePreviewPane = v))),
            MakeSettingRow("Frecency Smart Ranking", "Learn from launches and promote frequent picks straight to #1.",
                MakeToggle(sp.EnableFrecency, v => Mutate(c => c.Spotlight.EnableFrecency = v))),
            MakeSettingRow("Browser Bookmarks Search", "Search Chrome, Edge, Brave, and Vivaldi bookmarks inline or with prefix 'b '.",
                MakeToggle(sp.EnableBookmarks, v => Mutate(c => c.Spotlight.EnableBookmarks = v))),
            MakeSettingRow("Maximum Results", "Visible rows in Spotlight list before scrolling (default 8).",
                MakeSliderWithReadout(4, 14, sp.MaxResults, v => $"{(int)Math.Round(v)}",
                    v => MutateSlider(c => c.Spotlight.MaxResults = (int)Math.Round(v)))));
    }

    private void RenderUtilitiesSection()
    {
        var cb = _settingsStore.Current.Clipboard;
        var cap = _settingsStore.Current.Capture;
        AddHeading("Super Utilities", "Local Clipboard History (Alt+V), Quick Screen Capture Suite, and Floating Scratchpad (Alt+N).");

        AddGroup("Clipboard History",
            MakeSettingRow("Clipboard Capture", "Track text, code, URLs, files, and images locally with password-manager exclusion.",
                MakeToggle(cb.Enabled, v => Mutate(c => c.Clipboard.Enabled = v))),
            MakeSettingRow("Capture Images", "Save PNG image thumbnails into local clipboard history.",
                MakeToggle(cb.CaptureImages, v => Mutate(c => c.Clipboard.CaptureImages = v))),
            MakeSettingRow("Maximum History Items", "Unpinned entries retained locally on disk.",
                MakeSliderWithReadout(50, 500, cb.MaxItems, v => $"{(int)Math.Round(v)}",
                    v => MutateSlider(c => c.Clipboard.MaxItems = (int)Math.Round(v)))));

        AddGroup("Quick Screen Capture Suite",
            MakeSettingRow("Enable Capture Suite", "Enable Alt+Shift+O (WinRT OCR), Alt+Shift+C (Color Loupe), and Alt+Shift+S (Region + Pin).",
                MakeToggle(cap.Enabled, v => Mutate(c => c.Capture.Enabled = v))),
            MakeSettingRow("Default Color Format", "Format copied on left-click in the Color Picker (right-click cycles live).",
                MakeSegmented(
                    [("HEX", "Hex"), ("RGB", "RGB"), ("HSL", "HSL")],
                    cap.DefaultColorFormat,
                    v => Mutate(c => c.Capture.DefaultColorFormat = v))));
    }

    private void RenderHotkeysAndStartupSection()
    {
        var hk = _settingsStore.Current.Hotkeys;
        var st = _settingsStore.Current.Startup;
        AddHeading("Hotkeys & Startup", "Windows login integration, multi-monitor top bar, fullscreen game bypass, and shortcut map.");

        AddGroup("Startup & Display",
            MakeSettingRow("Start Cove on Windows Login", "Registers a clean HKCU Run startup entry for the current user.",
                MakeToggle(_startupService.IsLaunchOnLoginEnabled, v =>
                {
                    _startupService.SetLaunchOnLogin(v);
                    Mutate(c => c.Startup.LaunchOnWindowsLogin = v);
                })),
            MakeSettingRow("Multi-Monitor Mirror Top Bar", "Display a quiet workspace and clock top bar on secondary monitors.",
                MakeToggle(st.MultiMonitorTopBar, v => Mutate(c => c.Startup.MultiMonitorTopBar = v))),
            MakeSettingRow("Bypass Hotkeys in Fullscreen Games", "Pass all shortcuts through untouched while fullscreen apps or games run.",
                MakeToggle(hk.BypassInFullscreen, v => Mutate(c => c.Hotkeys.BypassInFullscreen = v))),
            MakeSettingRow("Check for GitHub Updates", "Gently checks GitHub Releases without ever installing automatically (rollback-safe).",
                MakeToggle(st.CheckForUpdates, v => Mutate(c => c.Startup.CheckForUpdates = v))),
            MakeSettingRow(
                _updateService.AvailableRelease is { } rel ? $"Cove v{rel.Version} Available" : $"Cove v{_updateService.CurrentVersion}",
                _updateService.StatusMessage,
                _updateService.AvailableRelease is not null
                    ? MakeActionButton("Update Now", () => _ = _updateService.DownloadAndApplyUpdateAsync(_shellActions.RequestQuit))
                    : MakeActionButton("Check Now", () => _ = _updateService.CheckForUpdatesAsync(manual: true).ContinueWith(_ =>
                        Dispatcher.BeginInvoke(() => { if (_activeSection == "hotkeys") SelectSection("hotkeys", animate: false, resetScroll: false); })))));

        // Clean tactile keycap table (zero repeated boilerplate!)
        var shortcuts = new (string Action, string[] Keys)[]
        {
            ("Spotlight Search", [hk.Bindings.GetValueOrDefault("spotlight", "Alt+Space")]),
            ("Fluid Alt+Tab / Same App", ["Alt+Tab", "Alt+`"]),
            ("Switch Workspace", ["Alt+1..9", "Ctrl+Alt+←/→"]),
            ("Move Window to Workspace", ["Alt+Shift+1..9"]),
            ("Smart Window Snap", ["Win+Alt+Arrows"]),
            ("Auto-Tile / Float / Sticky", ["Alt+T", "Alt+F", "Alt+P"]),
            ("Clipboard History", [hk.Bindings.GetValueOrDefault("clipboard", "Alt+V")]),
            ("Quick Scratchpad", [hk.Bindings.GetValueOrDefault("scratchpad", "Alt+N")]),
            ("OCR / Color Picker / Region", ["Alt+Shift+O", "Alt+Shift+C", "Alt+Shift+S"]),
            ("Emergency Restore Taskbar / WS", ["Ctrl+Alt+Shift+T", "Ctrl+Alt+Shift+W"])
        };

        var shortcutRows = new List<UIElement>(shortcuts.Length);
        foreach (var (action, keys) in shortcuts)
        {
            var rowGrid = new Grid { Margin = new Thickness(16, 9, 16, 9) };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var lbl = new TextBlock { Text = action, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
            lbl.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
            lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

            var caps = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            for (int i = 0; i < keys.Length; i++)
            {
                var cap = CoveUiChrome.MakeKeycap(keys[i]);
                if (i > 0) cap.Margin = new Thickness(6, 0, 0, 0);
                caps.Children.Add(cap);
            }
            Grid.SetColumn(caps, 1);

            rowGrid.Children.Add(lbl);
            rowGrid.Children.Add(caps);
            shortcutRows.Add(rowGrid);
        }

        AddGroup("Keyboard Shortcuts", shortcutRows.ToArray());

        var note = new TextBlock
        {
            Text = "Bindings can be customized anytime under \"hotkeys.bindings\" in settings.json.",
            FontSize = 11.5,
            Margin = new Thickness(4, -6, 4, 8)
        };
        note.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        _contentHost.Children.Add(note);
    }

    private void RenderDockSection()
    {
        var s = _settingsStore.Current.Dock;
        AddHeading("Bottom Dock", "120Hz GPU-composited dock with raised-cosine magnification, drag-to-reorder, and quadruple-safe taskbar guard.");

        AddGroup("Layout & Visibility",
            MakeSettingRow("Enable Bottom Dock", "Show Cove's floating app dock at the bottom of your primary monitor.",
                MakeToggle(s.Enabled, v => Mutate(c => c.Dock.Enabled = v))),
            MakeSettingRow("Dock Style", "Floating glass capsule, edge-anchored shelf, or bare minimal icons.",
                MakeSegmented(
                    [("Capsule", DockVisualStyle.FloatingCapsule), ("Shelf", DockVisualStyle.DockedGlass), ("Minimal", DockVisualStyle.MinimalIcons)],
                    s.Style,
                    v => Mutate(c => c.Dock.Style = v))),
            MakeSettingRow("Visibility Mode", "Smart Dodge slides away whenever any window maximizes or overlaps the dock.",
                MakeSegmented(
                    [("Smart Dodge", DockVisibilityMode.SmartDodge), ("Always Visible", DockVisibilityMode.AlwaysVisible), ("Auto-Hide", DockVisibilityMode.AlwaysAutoHide)],
                    s.VisibilityMode,
                    v => Mutate(c => c.Dock.VisibilityMode = v))),
            MakeSettingRow("Replace Windows Taskbar", "Hides the native taskbar while Cove runs (emergency toggle: Ctrl+Alt+Shift+T).",
                MakeToggle(s.ReplaceWindowsTaskbar, v => Mutate(c => c.Dock.ReplaceWindowsTaskbar = v))),
            MakeSettingRow("Auto-Restore Taskbar on Close or Kill", "Detached watchdog restores the Windows taskbar even on force-kill.",
                MakeToggle(s.RestoreTaskbarOnExitOrKill, v => Mutate(c => c.Dock.RestoreTaskbarOnExitOrKill = v))));

        AddGroup("Sizing & Physics",
            MakeSettingRow("Icon Size", "Dock icon dimensions (auto-scales smoothly when many apps are open).",
                MakeSliderWithReadout(28, 56, s.IconSizePx, v => $"{(int)Math.Round(v)} px",
                    v => MutateSlider(c => c.Dock.IconSizePx = (int)Math.Round(v)))),
            MakeSettingRow("Icon Spacing", "Horizontal breathing room between dock icons.",
                MakeSliderWithReadout(4, 18, s.ItemSpacingPx, v => $"{(int)Math.Round(v)} px",
                    v => MutateSlider(c => c.Dock.ItemSpacingPx = (int)Math.Round(v)))),
            MakeSettingRow("Corner Radius", "Curvature of the floating capsule or shelf corners.",
                MakeSliderWithReadout(6, 28, s.CornerRadiusPx, v => $"{(int)Math.Round(v)} px",
                    v => MutateSlider(c => c.Dock.CornerRadiusPx = (int)Math.Round(v)))),
            MakeSettingRow("Bottom Margin", "Floating gap above the bottom monitor edge.",
                MakeSliderWithReadout(0, 28, s.BottomMarginPx, v => $"{(int)Math.Round(v)} px",
                    v => MutateSlider(c => c.Dock.BottomMarginPx = (int)Math.Round(v)))),
            MakeSettingRow("Hover Wave Magnification", "Smooth raised-cosine wave that gently spreads neighboring icons.",
                MakeToggle(s.EnableHoverMagnification, v => Mutate(c => c.Dock.EnableHoverMagnification = v))),
            MakeSettingRow("Magnification Strength", "Peak hover zoom factor (default 1.28×).",
                MakeSliderWithReadout(105, 155, s.MagnificationStrength * 100.0, v => $"{(v / 100.0):0.00}×",
                    v => MutateSlider(c => c.Dock.MagnificationStrength = Math.Round(v / 100.0, 2)))));

        AddGroup("Chrome & Indicators",
            MakeSettingRow("Show Spotlight Search Icon", "Adds a quick Search launcher squircle on the left of the dock.",
                MakeToggle(s.ShowLauncherButton, v => Mutate(c => c.Dock.ShowLauncherButton = v))),
            MakeSettingRow("Show Running Indicators", "Subtle accent pills beneath open and focused apps.",
                MakeToggle(s.ShowRunningIndicators, v => Mutate(c => c.Dock.ShowRunningIndicators = v))),
            MakeSettingRow("Show Gliding Tooltips", "Frosted label pill gliding smoothly above hovered icons.",
                MakeToggle(s.ShowTooltips, v => Mutate(c => c.Dock.ShowTooltips = v))),
            MakeSettingRow("Live Window Previews on Hover", "Show live DWM window thumbnails above hovered running Dock apps (drag to move across screens).",
                MakeToggle(s.ShowHoverWindowPreviews, v => Mutate(c => c.Dock.ShowHoverWindowPreviews = v))),
            MakeSettingRow("Inline Media Controls on Preview", "Show Play/Pause/Prev/Next controls inside the hover preview of the active media player.",
                MakeToggle(s.EnableDockMediaControls, v => Mutate(c => c.Dock.EnableDockMediaControls = v))),
            MakeSettingRow("Middle-Click Dock App", "Choose whether middle-clicking a Dock icon opens a new window or closes the app.",
                MakeSegmented(
                    [("New Window", DockMiddleClickAction.NewWindow), ("Close App", DockMiddleClickAction.CloseApp)],
                    s.MiddleClickAction,
                    v => Mutate(c => c.Dock.MiddleClickAction = v))),
            MakeSettingRow("Show Specular Glass Border", "Subtle 1px directional highlight rim around the dock capsule.",
                MakeToggle(s.ShowBorder, v => Mutate(c => c.Dock.ShowBorder = v))));

        // Pinned Apps Card with Add App header button
        var pinHeader = new Grid { Margin = new Thickness(4, 4, 4, 8) };
        var pinTitle = new TextBlock { Text = "Pinned Apps", FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        pinTitle.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        pinTitle.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

        var addBtnContent = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        addBtnContent.Children.Add(CoveIcons.Create(CoveIcons.Plus, 11.5, "AccentBrush", strokeThickness: 2.0));
        var addLbl = new TextBlock { Text = "Add App", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(5, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        addLbl.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        addBtnContent.Children.Add(addLbl);

        var addBtn = new Button
        {
            Content = addBtnContent,
            HorizontalAlignment = HorizontalAlignment.Right,
            Padding = new Thickness(10, 5, 10, 5)
        };
        addBtn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidRowButtonStyle");
        addBtn.SetResourceReference(Control.BackgroundProperty, "AccentSoftFill");
        addBtn.Click += (_, _) => BrowseAndPinApp();

        pinHeader.Children.Add(pinTitle);
        pinHeader.Children.Add(addBtn);
        _contentHost.Children.Add(pinHeader);

        _pinnedAppsStack = new StackPanel();
        var pinCard = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 0, 16),
            SnapsToDevicePixels = true,
            Child = _pinnedAppsStack
        };
        pinCard.SetResourceReference(Border.BackgroundProperty, "GlassCardFill");
        pinCard.SetResourceReference(Border.BorderBrushProperty, "DividerBrush");
        _contentHost.Children.Add(pinCard);

        RebuildPinnedAppsList();
    }

    private void RebuildPinnedAppsList()
    {
        if (_pinnedAppsStack is null) return;
        long gen = Interlocked.Increment(ref _pinnedListGen);
        _pinnedAppsStack.Children.Clear();

        var pinned = _settingsStore.Current.Dock.PinnedApps;
        if (pinned.Count == 0)
        {
            var empty = new TextBlock { Text = "No pinned apps yet · Click Add App or right-click any running Dock icon", FontSize = 12, Margin = new Thickness(16, 14, 16, 14) };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            _pinnedAppsStack.Children.Add(empty);
            return;
        }

        for (int i = 0; i < pinned.Count; i++)
        {
            if (i > 0)
                _pinnedAppsStack.Children.Add(CoveUiChrome.MakeHairlineDivider(verticalMargin: 0, horizontalMargin: 16));

            int idx = i;
            var app = pinned[i];
            var row = new Grid { Margin = new Thickness(16, 10, 12, 10) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var iconHost = new Border
            {
                Width = 22,
                Height = 22,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left
            };

            if (_iconCache.TryGet(app.ExecutablePath, 0, decodePx: 44, out var bmp))
            {
                iconHost.Child = bmp is not null
                    ? new Image { Source = bmp, Width = 20, Height = 20, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left }
                    : CoveIcons.Create(CoveIcons.DockLayout, 15, "TextSecondaryBrush");
            }
            else
            {
                iconHost.Child = CoveIcons.Create(CoveIcons.DockLayout, 15, "TextSecondaryBrush");
                string exePath = app.ExecutablePath;
                _ = _iconCache.GetOrLoadAsync(exePath, 0, decodePx: 44).ContinueWith(t =>
                {
                    var loaded = t.Status == TaskStatus.RanToCompletion ? t.Result : null;
                    if (loaded is null || Volatile.Read(ref _pinnedListGen) != gen) return;
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (!IsLoaded || Volatile.Read(ref _pinnedListGen) != gen) return;
                        iconHost.Child = new Image { Source = loaded, Width = 20, Height = 20, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
                    });
                }, TaskScheduler.Default);
            }

            var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
            var name = new TextBlock { Text = app.Name, FontSize = 12.5, FontWeight = FontWeights.Medium };
            name.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            var path = new TextBlock { Text = app.ExecutablePath, FontSize = 11, Margin = new Thickness(0, 1, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
            path.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            textStack.Children.Add(name);
            textStack.Children.Add(path);
            Grid.SetColumn(textStack, 1);

            var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            actions.Children.Add(MakeSmallIconButton(CoveIcons.ChevronUp, "Move up", idx > 0, () => MovePinned(idx, -1)));
            actions.Children.Add(MakeSmallIconButton(CoveIcons.ChevronDown, "Move down", idx < pinned.Count - 1, () => MovePinned(idx, 1)));
            actions.Children.Add(MakeSmallIconButton(CoveIcons.Trash, "Unpin", true, () => RemovePinned(idx), danger: true));
            Grid.SetColumn(actions, 2);

            row.Children.Add(iconHost);
            row.Children.Add(textStack);
            row.Children.Add(actions);
            _pinnedAppsStack.Children.Add(row);
        }
    }

    private void BrowseAndPinApp()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Choose an application to pin to Cove Dock",
            Filter = "Applications (*.exe)|*.exe|All files (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) != true) return;

        string exePath = dlg.FileName;
        string rawName = System.IO.Path.GetFileNameWithoutExtension(exePath);
        string niceName = string.IsNullOrWhiteSpace(rawName) ? "App" : char.ToUpperInvariant(rawName[0]) + rawName[1..];
        string id = rawName.ToLowerInvariant() + "-" + Guid.NewGuid().ToString("N")[..4];

        Mutate(c => c.Dock.PinnedApps.Add(new PinnedAppEntry(id, niceName, exePath)));
        RebuildPinnedAppsList();
    }

    private void MovePinned(int index, int delta)
    {
        Mutate(c =>
        {
            int target = index + delta;
            if (target < 0 || target >= c.Dock.PinnedApps.Count) return;
            (c.Dock.PinnedApps[index], c.Dock.PinnedApps[target]) = (c.Dock.PinnedApps[target], c.Dock.PinnedApps[index]);
        });
        RebuildPinnedAppsList();
    }

    private void RemovePinned(int index)
    {
        Mutate(c =>
        {
            if (index >= 0 && index < c.Dock.PinnedApps.Count)
                c.Dock.PinnedApps.RemoveAt(index);
        });
        RebuildPinnedAppsList();
    }

    private void RenderAppearanceSection()
    {
        var cur = _settingsStore.Current;
        var s = cur.Theme;
        AddHeading("Appearance & Glass", "Visual layout presets, Cove Indirect Glass material, accent color, and motion accessibility.");

        // 1. Visual Quick Look Preset Cards (mini desktop schematics!)
        var presetsTitle = CoveUiChrome.MakeSectionLabel("Quick Look Presets", new Thickness(4, 0, 4, 8));
        _contentHost.Children.Add(presetsTitle);

        var presetGrid = new Grid { Margin = new Thickness(0, 0, 0, 18) };
        for (int i = 0; i < 4; i++)
        {
            if (i > 0) presetGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            presetGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        bool isIslandsPreset = cur.TopBar.Style == TopBarVisualStyle.FloatingIslands && cur.Dock.Style == DockVisualStyle.FloatingCapsule;
        bool isCoveClassicPreset = cur.TopBar.Style == TopBarVisualStyle.FrostedRail && cur.Dock.Style == DockVisualStyle.FloatingCapsule;
        bool isShelfPreset = cur.TopBar.Style == TopBarVisualStyle.FrostedRail && cur.Dock.Style == DockVisualStyle.DockedGlass;
        bool isStealthPreset = cur.TopBar.Style == TopBarVisualStyle.BareTransparent && cur.Dock.Style == DockVisualStyle.MinimalIcons;

        var c1 = MakePresetCard("Floating Islands", TopBarVisualStyle.FloatingIslands, DockVisualStyle.FloatingCapsule, isIslandsPreset, () =>
        {
            Mutate(c =>
            {
                c.TopBar.Style = TopBarVisualStyle.FloatingIslands;
                c.TopBar.TopMarginPx = 4;
                c.TopBar.IslandCornerRadiusPx = 12;
                c.Dock.Style = DockVisualStyle.FloatingCapsule;
                c.Dock.CornerRadiusPx = 18;
                c.Dock.BottomMarginPx = 8;
                c.Dock.ShowBorder = true;
                c.Theme.GlassOpacity = 0.78;
            });
            SelectSection("appearance", animate: false, resetScroll: false);
        });

        var c2 = MakePresetCard("Cove Classic", TopBarVisualStyle.FrostedRail, DockVisualStyle.FloatingCapsule, isCoveClassicPreset, () =>
        {
            Mutate(c =>
            {
                c.TopBar.Style = TopBarVisualStyle.FrostedRail;
                c.Dock.Style = DockVisualStyle.FloatingCapsule;
                c.Dock.CornerRadiusPx = 18;
                c.Dock.BottomMarginPx = 8;
                c.Dock.ShowBorder = true;
                c.Theme.GlassOpacity = 0.78;
            });
            SelectSection("appearance", animate: false, resetScroll: false);
        });

        var c3 = MakePresetCard("Sleek Shelf", TopBarVisualStyle.FrostedRail, DockVisualStyle.DockedGlass, isShelfPreset, () =>
        {
            Mutate(c =>
            {
                c.TopBar.Style = TopBarVisualStyle.FrostedRail;
                c.Dock.Style = DockVisualStyle.DockedGlass;
                c.Dock.CornerRadiusPx = 14;
                c.Dock.ShowBorder = true;
                c.Theme.GlassOpacity = 0.84;
            });
            SelectSection("appearance", animate: false, resetScroll: false);
        });

        var c4 = MakePresetCard("Stealth Minimal", TopBarVisualStyle.BareTransparent, DockVisualStyle.MinimalIcons, isStealthPreset, () =>
        {
            Mutate(c =>
            {
                c.TopBar.Style = TopBarVisualStyle.BareTransparent;
                c.Dock.Style = DockVisualStyle.MinimalIcons;
                c.Dock.BottomMarginPx = 6;
                c.Dock.ShowBorder = false;
            });
            SelectSection("appearance", animate: false, resetScroll: false);
        });

        Grid.SetColumn(c1, 0);
        Grid.SetColumn(c2, 2);
        Grid.SetColumn(c3, 4);
        Grid.SetColumn(c4, 6);
        presetGrid.Children.Add(c1);
        presetGrid.Children.Add(c2);
        presetGrid.Children.Add(c3);
        presetGrid.Children.Add(c4);
        _contentHost.Children.Add(presetGrid);

        // 2. Material & Color Controls
        AddGroup("Material & Accent",
            MakeSettingRow("Theme Mode", "Adaptive samples your wallpaper luminance automatically; glass updates live.",
                MakeSegmented(
                    [("Adaptive", ThemeModePreference.AdaptiveWallpaper), ("Dark Glass", ThemeModePreference.DarkGlass), ("Light Glass", ThemeModePreference.LightGlass)],
                    s.Mode,
                    v => Mutate(c => c.Theme.Mode = v))),
            MakeSettingRow("Accent Color", "Choose wallpaper-adaptive tint or a curated high-contrast accent.",
                MakeAccentSwatches(s.Accent, v => Mutate(c => c.Theme.Accent = v))),
            MakeSettingRow("Glass Opacity", "Controls tint density behind the top bar, dock, flyouts, and overlays.",
                MakeSliderWithReadout(35, 96, s.GlassOpacity * 100.0, v => $"{(int)Math.Round(v)}%",
                    v => MutateSlider(c => c.Theme.GlassOpacity = Math.Round(v / 100.0, 2)))),
            MakeSettingRow("Specular Rim Intensity", "Brightness of the 1px directional glass edge highlight.",
                MakeSliderWithReadout(20, 150, s.SpecularRimIntensity * 100.0, v => $"{(int)Math.Round(v)}%",
                    v => MutateSlider(c => c.Theme.SpecularRimIntensity = Math.Round(v / 100.0, 2)))),
            MakeSettingRow("Respect Reduce Motion", "Replaces spring travel with clean fades when Windows Animations are disabled.",
                MakeToggle(s.RespectReduceMotion, v => Mutate(c => c.Theme.RespectReduceMotion = v))));
    }

    private static Border MakePresetCard(string title, TopBarVisualStyle barStyle, DockVisualStyle dockStyle, bool isActive, Action onClick)
    {
        // Mini schematic screen preview illustrating actual bar + dock geometry
        var screen = new Grid { Height = 52, Margin = new Thickness(0, 0, 0, 8) };
        var wallpaperBg = new Border { CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(1) };
        wallpaperBg.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");
        wallpaperBg.SetResourceReference(Border.BorderBrushProperty, "DividerBrush");
        screen.Children.Add(wallpaperBg);

        // Mini Top Bar representation
        if (barStyle == TopBarVisualStyle.FrostedRail)
        {
            var rail = new Border { Height = 7, VerticalAlignment = VerticalAlignment.Top, CornerRadius = new CornerRadius(4, 4, 0, 0), Margin = new Thickness(1, 1, 1, 0), Opacity = 0.85 };
            rail.SetResourceReference(Border.BackgroundProperty, "TextMutedBrush");
            screen.Children.Add(rail);
        }
        else if (barStyle == TopBarVisualStyle.FloatingIslands)
        {
            var islands = new Grid { VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(4, 3, 4, 0), Height = 6 };
            var l = new Border { Width = 28, HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(3), Opacity = 0.85 };
            l.SetResourceReference(Border.BackgroundProperty, "TextMutedBrush");
            var r = new Border { Width = 26, HorizontalAlignment = HorizontalAlignment.Right, CornerRadius = new CornerRadius(3), Opacity = 0.85 };
            r.SetResourceReference(Border.BackgroundProperty, "TextMutedBrush");
            islands.Children.Add(l);
            islands.Children.Add(r);
            screen.Children.Add(islands);
        }

        // Mini Center Notch dot
        var notch = new Border { Width = 18, Height = 5, CornerRadius = new CornerRadius(2.5), VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 2, 0, 0), Background = PresetNotchBrush };
        screen.Children.Add(notch);

        // Mini Dock representation
        if (dockStyle == DockVisualStyle.FloatingCapsule)
        {
            var cap = new Border { Width = 54, Height = 10, CornerRadius = new CornerRadius(5), VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 4), Opacity = 0.9 };
            cap.SetResourceReference(Border.BackgroundProperty, isActive ? "AccentBrush" : "TextMutedBrush");
            screen.Children.Add(cap);
        }
        else if (dockStyle == DockVisualStyle.DockedGlass)
        {
            var shelf = new Border { Width = 62, Height = 10, CornerRadius = new CornerRadius(4, 4, 0, 0), VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 1), Opacity = 0.9 };
            shelf.SetResourceReference(Border.BackgroundProperty, isActive ? "AccentBrush" : "TextMutedBrush");
            screen.Children.Add(shelf);
        }
        else
        {
            var dots = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 5) };
            for (int d = 0; d < 4; d++)
            {
                var sq = new Border { Width = 6, Height = 6, CornerRadius = new CornerRadius(1.5), Margin = new Thickness(2, 0, 2, 0), Opacity = 0.85 };
                sq.SetResourceReference(Border.BackgroundProperty, isActive ? "AccentBrush" : "TextMutedBrush");
                dots.Children.Add(sq);
            }
            screen.Children.Add(dots);
        }

        var footer = new Grid();
        var lbl = new TextBlock
        {
            Text = title,
            FontSize = 11.5,
            FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Medium,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        lbl.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        lbl.SetResourceReference(TextBlock.ForegroundProperty, isActive ? "TextPrimaryBrush" : "TextSecondaryBrush");
        footer.Children.Add(lbl);

        if (isActive)
        {
            var chk = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Child = CoveIcons.Create(CoveIcons.Check, 11, "AccentBrush", strokeThickness: 2.2)
            };
            footer.Children.Add(chk);
        }

        var content = new StackPanel();
        content.Children.Add(screen);
        content.Children.Add(footer);

        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            Child = content
        };
        card.SetResourceReference(Border.BackgroundProperty, isActive ? "AccentSoftFill" : "GlassCardFill");
        card.SetResourceReference(Border.BorderBrushProperty, isActive ? "AccentBorderBrush" : "DividerBrush");
        card.MouseEnter += (_, _) =>
        {
            if (!isActive) card.SetResourceReference(Border.BackgroundProperty, "HoverPillFill");
        };
        card.MouseLeave += (_, _) =>
        {
            if (!isActive) card.SetResourceReference(Border.BackgroundProperty, "GlassCardFill");
        };
        card.MouseLeftButtonUp += (_, e) => { e.Handled = true; onClick(); };
        return card;
    }

    private void RenderWidgetsSection()
    {
        AddHeading("Modular Top Bar Widgets", "Toggle any registered ITopBarWidget live without restarting Cove.");

        var rows = new List<UIElement>();
        foreach (var widget in _widgets)
        {
            bool enabled = _settingsStore.Current.IsWidgetEnabled(widget.Id);
            bool locked = string.Equals(widget.Id, "system-menu", StringComparison.OrdinalIgnoreCase);

            var toggle = MakeToggle(enabled, v => Mutate(c => c.EnabledWidgets[widget.Id] = v));
            toggle.IsEnabled = !locked;
            if (locked) toggle.ToolTip = "Keep the Cove menu enabled for quick access to Settings and Taskbar Restore.";

            rows.Add(MakeSettingRow(
                widget.DisplayName,
                $"Zone: {widget.Zone}  ·  ID: \"{widget.Id}\"",
                toggle));
        }

        AddGroup("Registered Modules", rows.ToArray());
    }

    private void RenderConfigSection()
    {
        AddHeading("Config & Safety", "Direct access to JSON configuration, documentation, and emergency taskbar controls.");

        var pathContent = new Grid { Margin = new Thickness(16, 12, 16, 12) };
        pathContent.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pathContent.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var pathStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        var pathLbl = new TextBlock { Text = "Settings File", FontSize = 13, FontWeight = FontWeights.Medium };
        pathLbl.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        var pathText = new TextBlock
        {
            Text = _settingsStore.SettingsFilePath,
            FontSize = 11,
            Margin = new Thickness(0, 3, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };
        pathText.SetResourceReference(TextBlock.FontFamilyProperty, "FontMono");
        pathText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        pathStack.Children.Add(pathLbl);
        pathStack.Children.Add(pathText);

        var fileBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        fileBtns.Children.Add(MakeActionButton("Open JSON", () => LaunchFile(_settingsStore.SettingsFilePath)));
        var reloadBtn = MakeActionButton("Reload", () =>
        {
            CancelPendingSliderSave();
            _settingsStore.Reload();
            SelectSection(_activeSection, animate: false, resetScroll: false);
        });
        reloadBtn.Margin = new Thickness(6, 0, 0, 0);
        fileBtns.Children.Add(reloadBtn);
        Grid.SetColumn(fileBtns, 1);

        pathContent.Children.Add(pathStack);
        pathContent.Children.Add(fileBtns);

        AddGroup("Configuration File",
            pathContent,
            MakeSettingRow("Settings Reference", "Open SETTINGS_REFERENCE.md for complete schema documentation.",
                MakeActionButton("Open Reference", () =>
                {
                    string doc = System.IO.Path.Combine(AppContext.BaseDirectory, "SETTINGS_REFERENCE.md");
                    if (File.Exists(doc)) LaunchFile(doc);
                })));

        AddGroup("Safety & Recovery",
            MakeSettingRow("Auto-Restore Taskbar on Close or Kill", "Out-of-process watchdog automatically unhides the Windows taskbar even on Task Manager force-kill.",
                MakeToggle(_settingsStore.Current.Dock.RestoreTaskbarOnExitOrKill, v => Mutate(c => c.Dock.RestoreTaskbarOnExitOrKill = v))),
            MakeSettingRow("Native Windows Taskbar", "Emergency hotkey: Ctrl + Alt + Shift + T.",
                MakeActionButton(_taskbarGuard.IsNativeTaskbarHidden ? "Restore Taskbar Now" : "Hide Taskbar", () =>
                {
                    _taskbarGuard.ToggleNativeTaskbar();
                    SelectSection("config", animate: false, resetScroll: false);
                })),
            MakeSettingRow("Reset Configuration", "Restore all Cove settings back to clean defaults.",
                MakeActionButton("Reset to Defaults", () =>
                {
                    CancelPendingSliderSave();
                    _settingsStore.Save(new ShellSettings());
                    SelectSection("config", animate: false, resetScroll: false);
                }, danger: true)));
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
            LineHeight = 18,
            Margin = new Thickness(0, 4, 0, 16),
            TextWrapping = TextWrapping.Wrap
        };
        sub.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

        _contentHost.Children.Add(h);
        _contentHost.Children.Add(sub);
    }

    /// <summary>
    /// Wraps related settings inside one calm rounded card with hairline dividers strictly between rows.
    /// </summary>
    private void AddGroup(string? groupTitle, params UIElement[] rows)
    {
        if (!string.IsNullOrWhiteSpace(groupTitle))
        {
            var titleBlock = new TextBlock
            {
                Text = groupTitle,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(4, 2, 4, 8)
            };
            titleBlock.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
            titleBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            _contentHost.Children.Add(titleBlock);
        }

        var stack = new StackPanel();
        for (int i = 0; i < rows.Length; i++)
        {
            if (i > 0)
                stack.Children.Add(CoveUiChrome.MakeHairlineDivider(verticalMargin: 0, horizontalMargin: 16));
            stack.Children.Add(rows[i]);
        }

        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 0, 16),
            SnapsToDevicePixels = true,
            Child = stack
        };
        card.SetResourceReference(Border.BackgroundProperty, "GlassCardFill");
        card.SetResourceReference(Border.BorderBrushProperty, "DividerBrush");
        _contentHost.Children.Add(card);
    }

    private static Grid MakeSettingRow(string label, string description, UIElement control)
    {
        var grid = new Grid { Margin = new Thickness(16, 12, 16, 12) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 20, 0) };
        var lbl = new TextBlock { Text = label, FontSize = 13, FontWeight = FontWeights.Medium };
        lbl.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        var desc = new TextBlock
        {
            Text = description,
            FontSize = 11.5,
            LineHeight = 16.5,
            Margin = new Thickness(0, 2, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };
        desc.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        left.Children.Add(lbl);
        left.Children.Add(desc);

        Grid.SetColumn(control, 1);
        grid.Children.Add(left);
        grid.Children.Add(control);
        return grid;
    }

    private static CheckBox MakeToggle(bool initial, Action<bool> onChanged)
    {
        var cb = new CheckBox { IsChecked = initial };
        cb.SetResourceReference(FrameworkElement.StyleProperty, "LiquidToggleSwitchStyle");
        cb.Checked += (_, _) => onChanged(true);
        cb.Unchecked += (_, _) => onChanged(false);
        return cb;
    }

    private UIElement MakeSliderWithReadout(double min, double max, double initial, Func<double, string> format, Action<double> onChanged)
    {
        int lastRounded = (int)Math.Round(initial);
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var readout = new TextBlock
        {
            Text = format(lastRounded),
            Width = 50,
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        };
        readout.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        Typography.SetNumeralAlignment(readout, FontNumeralAlignment.Tabular);

        var slider = new Slider
        {
            Minimum = min,
            Maximum = max,
            Value = lastRounded,
            TickFrequency = 1.0,
            IsSnapToTickEnabled = true,
            Width = 148,
            VerticalAlignment = VerticalAlignment.Center
        };
        slider.SetResourceReference(FrameworkElement.StyleProperty, "LiquidSliderStyle");
        slider.ValueChanged += (_, e) =>
        {
            int rounded = (int)Math.Round(e.NewValue);
            if (rounded == lastRounded) return;
            lastRounded = rounded;
            readout.Text = format(rounded);
            onChanged(rounded);
        };
        slider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => FlushSliderChanges()));
        slider.PreviewMouseLeftButtonUp += (_, _) =>
        {
            if (_sliderDiskDirty)
                FlushSliderChanges();
        };
        slider.KeyUp += (_, _) =>
        {
            if (_sliderDiskDirty)
                FlushSliderChanges();
        };

        panel.Children.Add(readout);
        panel.Children.Add(slider);
        return panel;
    }

    /// <summary>
    /// Concentric segmented control (Outer=8, Padding=2, Inner=6) with elevated active pill.
    /// </summary>
    private static UIElement MakeSegmented<T>(IReadOnlyList<(string Label, T Value)> options, T current, Action<T> onSelect)
    {
        var wrap = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(2),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            SnapsToDevicePixels = true
        };
        wrap.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");
        wrap.SetResourceReference(Border.BorderBrushProperty, "DividerBrush");

        var strip = new StackPanel { Orientation = Orientation.Horizontal };
        var buttons = new List<(Button Btn, T Val)>();

        static void ApplySegmentState(Button btn, bool active)
        {
            if (active)
            {
                btn.SetResourceReference(Control.BackgroundProperty, "SurfaceElevatedBrush");
                btn.SetResourceReference(Control.BorderBrushProperty, "SurfaceElevatedBorderBrush");
                btn.FontWeight = FontWeights.SemiBold;
            }
            else
            {
                btn.Background = Brushes.Transparent;
                btn.BorderBrush = Brushes.Transparent;
                btn.FontWeight = FontWeights.Normal;
            }
        }

        foreach (var opt in options)
        {
            var btn = new Button
            {
                Content = opt.Label,
                Padding = new Thickness(10, 4, 10, 4),
                MinHeight = 24,
                FontSize = 11.5,
                BorderThickness = new Thickness(1)
            };
            btn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
            ApplySegmentState(btn, EqualityComparer<T>.Default.Equals(opt.Value, current));

            var captured = opt.Value;
            btn.Click += (_, _) =>
            {
                foreach (var item in buttons)
                    ApplySegmentState(item.Btn, EqualityComparer<T>.Default.Equals(item.Val, captured));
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
        // Adaptive swatch reflects live sampled accent without generic purple-blue slop gradient
        var liveAccent = AdaptiveThemeManager.CurrentAccentColor;
        var specs = new (AccentPreset Preset, string Label, Color Color, bool IsAdaptive)[]
        {
            (AccentPreset.AdaptiveWallpaper, "Adaptive (Wallpaper)", liveAccent, true),
            (AccentPreset.CoveWarm, "Cove Warm", Color.FromRgb(230, 169, 92), false),
            (AccentPreset.SkyBlue, "Sky Blue", Color.FromRgb(91, 164, 255), false),
            (AccentPreset.Indigo, "Indigo", Color.FromRgb(142, 132, 255), false),
            (AccentPreset.Sage, "Sage", Color.FromRgb(64, 214, 164), false),
            (AccentPreset.Amber, "Amber", Color.FromRgb(255, 184, 77), false),
            (AccentPreset.Rose, "Rose", Color.FromRgb(255, 118, 152), false),
            (AccentPreset.Monochrome, "Monochrome", Color.FromRgb(218, 224, 234), false)
        };

        var strip = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var items = new List<(Border Ring, Border CheckHost, AccentPreset Preset)>();

        foreach (var spec in specs)
        {
            var rgb = new RgbColor(spec.Color.R, spec.Color.G, spec.Color.B);
            var fg = rgb.IdealForeground();
            var fgBrush = new SolidColorBrush(Color.FromRgb(fg.R, fg.G, fg.B));
            fgBrush.Freeze();

            var checkHost = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = spec.Preset == current ? Visibility.Visible : Visibility.Collapsed,
                Child = CoveIcons.CreateFixed(spec.IsAdaptive ? CoveIcons.Sparkles : CoveIcons.Check, 10, fgBrush, strokeThickness: 2.2)
            };

            var dotBrush = new SolidColorBrush(spec.Color);
            dotBrush.Freeze();
            var dot = new Border
            {
                Width = 18,
                Height = 18,
                CornerRadius = new CornerRadius(9),
                Background = dotBrush,
                Cursor = Cursors.Hand,
                Child = checkHost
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
                foreach (var it in items)
                {
                    bool active = it.Preset == captured;
                    it.Ring.BorderThickness = new Thickness(active ? 1.5 : 0);
                    it.CheckHost.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
                }
                onSelect(captured);
            };

            items.Add((ring, checkHost, spec.Preset));
            strip.Children.Add(ring);
        }

        return strip;
    }

    private static Button MakeSmallIconButton(string iconPath, string tooltip, bool enabled, Action onClick, bool danger = false)
    {
        var btn = new Button
        {
            Content = CoveIcons.Create(iconPath, 12, danger ? "StateDangerBrush" : "TextSecondaryBrush"),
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

    private static Button MakeActionButton(string label, Action onClick, bool danger = false)
    {
        var btn = new Button
        {
            Content = label,
            Padding = new Thickness(12, 6, 12, 6),
            BorderThickness = new Thickness(1),
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        btn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidRowButtonStyle");
        btn.SetResourceReference(Control.BackgroundProperty, danger ? "StateDangerSoftFill" : "SubtleControlFill");
        btn.SetResourceReference(Control.BorderBrushProperty, danger ? "StateDangerBrush" : "DividerBrush");
        if (danger)
            btn.SetResourceReference(Control.ForegroundProperty, "StateDangerBrush");
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static void LaunchFile(string path)
    {
        try { using var _ = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
    }

    private sealed record NavItemRef(Button Button, Border ActiveBar, UIElement Icon, TextBlock Label);
}
