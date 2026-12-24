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
using Verre.DesignSystem.Controls;

namespace Verre.Modules.Settings;

/// <summary>
/// Live-updating Tahoe Liquid Rim Settings UI for Verre.
/// Every control reads from and writes directly to ISettingsStore (settings.json) with instant preview.
/// </summary>
public sealed class SettingsWindow : Window
{
    private readonly ISettingsStore _settingsStore;
    private readonly ITaskbarGuard _taskbarGuard;
    private readonly IIconProvider _iconProvider;
    private readonly IReadOnlyList<ITopBarWidget> _widgets;

    private readonly StackPanel _navPanel;
    private readonly StackPanel _contentHost;
    private readonly Dictionary<string, Button> _navButtons = new();
    private string _activeSection = "top-bar";

    public SettingsWindow(
        ISettingsStore settingsStore,
        ITaskbarGuard taskbarGuard,
        IIconProvider iconProvider,
        IEnumerable<ITopBarWidget> widgets)
    {
        _settingsStore = settingsStore;
        _taskbarGuard = taskbarGuard;
        _iconProvider = iconProvider;
        _widgets = widgets.OrderBy(w => w.Zone).ThenBy(w => w.Order).ToList();

        Title = "Verre Settings";
        Width = 760;
        Height = 560;
        MinWidth = 680;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.CanResizeWithGrip;

        var shellGrid = new Grid();
        shellGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(46) });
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
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(192) });
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(bodyGrid, 2);

        _navPanel = new StackPanel { Margin = new Thickness(10, 12, 10, 12) };
        AddNavItem("top-bar", "\uE737", "Top Bar");
        AddNavItem("notch", "\uE8D6", "Living Notch");
        AddNavItem("dock", "\uE90C", "Bottom Dock");
        AddNavItem("appearance", "\uE771", "Appearance");
        AddNavItem("widgets", "\uE74C", "Widgets");
        AddNavItem("config", "\uE943", "Config & Safety");
        bodyGrid.Children.Add(_navPanel);

        var railDivider = new Border { Width = 1 };
        railDivider.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
        Grid.SetColumn(railDivider, 1);
        bodyGrid.Children.Add(railDivider);

        _contentHost = new StackPanel { Margin = new Thickness(24, 18, 24, 24) };
        var scroller = new ScrollViewer { Content = _contentHost };
        scroller.SetResourceReference(FrameworkElement.StyleProperty, "LiquidThinScrollViewer");
        Grid.SetColumn(scroller, 2);
        bodyGrid.Children.Add(scroller);

        shellGrid.Children.Add(bodyGrid);

        var glass = new GlassSurface
        {
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(0),
            Margin = new Thickness(16),
            Content = shellGrid
        };
        glass.SetResourceReference(GlassSurface.SurfaceBrushProperty, "GlassFlyoutFill");

        Content = glass;

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Close();
        };

        SelectSection("top-bar");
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

    private void SelectSection(string sectionId)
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
            case "notch": RenderNotchSection(); break;
            case "dock": RenderDockSection(); break;
            case "appearance": RenderAppearanceSection(); break;
            case "widgets": RenderWidgetsSection(); break;
            case "config": RenderConfigSection(); break;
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
        AddHeading("Top Bar", "Minimal macOS-style top strip anchored to your primary display.");

        AddRow("Visual Style", "Switch between native Acrylic frosted glass and a bare transparent rail.",
            MakeSegmented(
                [("Frosted Rail", TopBarVisualStyle.FrostedRail), ("Bare Transparent", TopBarVisualStyle.BareTransparent)],
                s.Style,
                v => Mutate(c => c.TopBar.Style = v)));

        AddRow("Bar Height", "Device-independent height in pixels (default 32px).",
            MakeSliderWithReadout(26, 48, s.HeightPx, v => $"{(int)Math.Round(v)} px",
                v => Mutate(c => c.TopBar.HeightPx = (int)Math.Round(v))));

        AddRow("Reserve Screen Space (AppBar)", "Maximized windows snap cleanly below the top bar instead of hiding under it.",
            MakeToggle(s.ReserveAppBarSpace, v => Mutate(c => c.TopBar.ReserveAppBarSpace = v)));

        AddRow("Hide on Fullscreen", "Auto-hide Verre during fullscreen games or videos for zero FPS impact.",
            MakeToggle(s.HideOnFullscreen, v => Mutate(c => c.TopBar.HideOnFullscreen = v)));

        AddRow("Clock Format", "Choose a preset or customize in settings.json (standard .NET date format).",
            MakeSegmented(
                [("Thu, 11:50", "ddd, HH:mm"), ("11:50", "HH:mm"), ("11:50 AM", "h:mm tt")],
                s.ClockFormat,
                v => Mutate(c => c.TopBar.ClockFormat = v)));
    }

    private void RenderNotchSection()
    {
        var s = _settingsStore.Current.Notch;
        AddHeading("Living Center Notch", "Universal media controls (SMTC) and timestamped LRCLIB synced lyrics.");

        AddRow("Idle Appearance", "How the center island looks when no media is playing.",
            MakeSegmented(
                [("Minimal Pill", NotchIdleMode.MinimalPill), ("Hidden Until Active", NotchIdleMode.HiddenUntilActive)],
                s.IdleMode,
                v => Mutate(c => c.Notch.IdleMode = v)));

        AddRow("Synced Lyrics (LRCLIB)", "Fetch timestamped .lrc lyrics automatically for the active song.",
            MakeToggle(s.EnableSyncedLyrics, v => Mutate(c => c.Notch.EnableSyncedLyrics = v)));

        AddRow("Expand on Hover", "Smoothly morph open when the pointer rests over the center pill.",
            MakeToggle(s.ExpandOnHover, v => Mutate(c => c.Notch.ExpandOnHover = v)));

        AddRow("Hover Expand Delay", "Prevents accidental opens when sweeping across the top edge.",
            MakeSliderWithReadout(50, 600, s.HoverExpandDelayMs, v => $"{(int)Math.Round(v)} ms",
                v => Mutate(c => c.Notch.HoverExpandDelayMs = (int)Math.Round(v))));
    }

    private void RenderDockSection()
    {
        var s = _settingsStore.Current.Dock;
        AddHeading("Bottom Dock", "Minimal floating glass capsule replacing the native Windows 11 taskbar.");

        AddRow("Enable Bottom Dock", "Show Verre's floating app dock at the bottom of your screen.",
            MakeToggle(s.Enabled, v => Mutate(c => c.Dock.Enabled = v)));

        AddRow("Replace Windows Taskbar", "Hides the native taskbar while Verre runs (always restored on exit or Ctrl+Alt+Shift+T).",
            MakeToggle(s.ReplaceWindowsTaskbar, v => Mutate(c => c.Dock.ReplaceWindowsTaskbar = v)));

        AddRow("Visibility Mode", "Smart Dodge hides gracefully when any window maximizes or overlaps the dock.",
            MakeSegmented(
                [("Smart Dodge", DockVisibilityMode.SmartDodge), ("Always Visible", DockVisibilityMode.AlwaysVisible), ("Auto-Hide", DockVisibilityMode.AlwaysAutoHide)],
                s.VisibilityMode,
                v => Mutate(c => c.Dock.VisibilityMode = v)));

        AddRow("Icon Size", "Adjusts floating dock icon dimensions.",
            MakeSliderWithReadout(28, 52, s.IconSizePx, v => $"{(int)Math.Round(v)} px",
                v => Mutate(c => c.Dock.IconSizePx = (int)Math.Round(v))));

        AddRow("Bottom Margin", "Floating gap above the bottom monitor edge.",
            MakeSliderWithReadout(0, 32, s.BottomMarginPx, v => $"{(int)Math.Round(v)} px",
                v => Mutate(c => c.Dock.BottomMarginPx = (int)Math.Round(v))));

        AddRow("Hover Magnification", "Spring-damped hover lift without shifting neighboring dock icons.",
            MakeToggle(s.EnableHoverMagnification, v => Mutate(c => c.Dock.EnableHoverMagnification = v)));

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
        AddHeading("Appearance & Glass", "Tahoe Liquid Rim material, wallpaper adaptation, and motion accessibility.");

        AddRow("Theme Mode", "Adaptive samples your wallpaper luminance and accent automatically.",
            MakeSegmented(
                [("Adaptive", ThemeModePreference.AdaptiveWallpaper), ("Dark Glass", ThemeModePreference.DarkGlass), ("Light Glass", ThemeModePreference.LightGlass)],
                s.Mode,
                v => Mutate(c => c.Theme.Mode = v)));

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

        AddRow("Native Windows Taskbar", "Emergency hotkey: Ctrl + Alt + Shift + T (also always restored on Quit).",
            MakeActionChip(_taskbarGuard.IsNativeTaskbarHidden ? "Restore Taskbar Now" : "Hide Taskbar", () =>
            {
                _taskbarGuard.ToggleNativeTaskbar();
                SelectSection("config");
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
