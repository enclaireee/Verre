using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Cove.Core.Contracts;
using Cove.DesignSystem.Controls;

namespace Cove.Modules.Workspaces;

/// <summary>
/// Dynamic Hyprland-style Workspace pills (1..9) in the Top Bar Left zone.
/// Resting minimalism: only shows the active workspace + occupied workspaces.
/// Click to jump, scroll wheel to cycle, right-click for auto-tiling and workspace actions.
/// </summary>
public sealed class WorkspacesWidget : ITopBarWidget
{
    private readonly IWorkspaceService _workspaces;
    private readonly StackPanel _strip = new()
    {
        Orientation = Orientation.Horizontal,
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly Border _container;
    private readonly WorkspacePillVisual[] _pills = new WorkspacePillVisual[9];

    public string Id => "workspaces";
    public string DisplayName => "Linux Workspaces";
    public TopBarZone Zone => TopBarZone.Left;
    public int Order => 20;

    public WorkspacesWidget(IWorkspaceService workspaces)
    {
        _workspaces = workspaces;

        // Subtle separator hairline created once (zero per-update recreation)
        var leadingSep = new Border
        {
            Width = 1,
            Height = 12,
            Margin = new Thickness(2, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.65,
            IsHitTestVisible = false
        };
        leadingSep.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
        _strip.Children.Add(leadingSep);

        // Pre-allocate fixed pool of 9 workspace pills and wire interaction handlers once
        for (int i = 0; i < _pills.Length; i++)
        {
            var pillVisual = CreatePooledPill(workspaceIndex: i + 1);
            _pills[i] = pillVisual;
            _strip.Children.Add(pillVisual.Pill);
        }

        _container = new Border
        {
            Background = Brushes.Transparent,
            Padding = new Thickness(4, 0, 4, 0),
            Height = 24,
            Cursor = Cursors.Hand,
            ToolTip = "Alt+1..9 switch · Alt+Shift+1..9 move · Alt+T auto-tile · Scroll to cycle",
            Child = _strip
        };

        _container.MouseWheel += (_, e) =>
        {
            e.Handled = true;
            _workspaces.SwitchRelative(e.Delta > 0 ? -1 : 1);
        };

        _container.ContextMenu = BuildContextMenu();
    }

    private WorkspacePillVisual CreatePooledPill(int workspaceIndex)
    {
        var inner = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        var numText = new TextBlock
        {
            Text = workspaceIndex.ToString(),
            FontSize = 11,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center
        };
        numText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        numText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        Typography.SetNumeralAlignment(numText, FontNumeralAlignment.Tabular);
        inner.Children.Add(numText);

        var tileIcon = new Border
        {
            Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.65,
            Visibility = Visibility.Collapsed,
            Child = CoveIcons.Create(CoveIcons.LayoutGrid, 9.5, "AccentBrush")
        };
        inner.Children.Add(tileIcon);

        var pill = new Border
        {
            MinWidth = 20,
            Height = 20,
            Padding = new Thickness(6, 0, 6, 0),
            Margin = new Thickness(1, 0, 1, 0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            SnapsToDevicePixels = true,
            Background = Brushes.Transparent,
            Opacity = 0.62,
            Visibility = Visibility.Collapsed,
            Child = inner
        };

        var visual = new WorkspacePillVisual(workspaceIndex, pill, numText, tileIcon);

        pill.MouseEnter += (_, _) =>
        {
            visual.IsHovered = true;
            if (!visual.IsActive)
            {
                pill.Opacity = 1.0;
                pill.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");
            }
        };
        pill.MouseLeave += (_, _) =>
        {
            visual.IsHovered = false;
            if (!visual.IsActive)
            {
                pill.Opacity = 0.62;
                pill.Background = Brushes.Transparent;
            }
        };
        pill.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            _workspaces.SwitchToWorkspace(visual.WorkspaceIndex);
        };

        return visual;
    }

    public object CreateView() => _container;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _workspaces.WorkspaceChanged += OnWorkspaceChanged;
        _container.Dispatcher.Invoke(() => Render(_workspaces.GetSnapshot()));
        return Task.CompletedTask;
    }

    private void OnWorkspaceChanged(object? sender, WorkspaceSnapshot snapshot)
    {
        _container.Dispatcher.BeginInvoke(() => Render(snapshot));
    }

    private void Render(WorkspaceSnapshot snap)
    {
        var list = snap.Workspaces;
        bool anyVisible = false;
        for (int i = 0; i < list.Count && i < _pills.Length; i++)
        {
            if (list[i].IsActive || list[i].IsOccupied)
            {
                anyVisible = true;
                break;
            }
        }

        for (int i = 0; i < _pills.Length; i++)
        {
            var visual = _pills[i];
            if (i >= list.Count)
            {
                if (visual.IsVisible)
                {
                    visual.IsVisible = false;
                    visual.Pill.Visibility = Visibility.Collapsed;
                }
                continue;
            }

            var ws = list[i];
            bool show = ws.IsActive || ws.IsOccupied || (!anyVisible && i == 0);
            if (!show)
            {
                if (visual.IsVisible)
                {
                    visual.IsVisible = false;
                    visual.Pill.Visibility = Visibility.Collapsed;
                }
                continue;
            }

            if (!visual.IsVisible)
            {
                visual.IsVisible = true;
                visual.Pill.Visibility = Visibility.Visible;
            }

            if (!string.Equals(visual.LastLabel, ws.Label, StringComparison.Ordinal))
            {
                visual.LastLabel = ws.Label;
                visual.NumText.Text = ws.Label;
            }

            bool activeChanged = !visual.Initialized || visual.IsActive != ws.IsActive;
            bool tileChanged = !visual.Initialized || visual.IsAutoTiling != ws.IsAutoTiling;
            bool countChanged = !visual.Initialized || visual.WindowCount != ws.WindowCount;

            if (activeChanged)
            {
                visual.IsActive = ws.IsActive;
                visual.NumText.FontWeight = ws.IsActive ? FontWeights.SemiBold : FontWeights.Medium;
                visual.NumText.SetResourceReference(TextBlock.ForegroundProperty, ws.IsActive ? "TextPrimaryBrush" : "TextSecondaryBrush");
                visual.TileIcon.Opacity = ws.IsActive ? 0.95 : 0.65;

                visual.Pill.MinWidth = ws.IsActive ? 22 : 20;
                visual.Pill.Padding = new Thickness(ws.IsActive ? 8 : 6, 0, ws.IsActive ? 8 : 6, 0);
                visual.Pill.BorderThickness = new Thickness(ws.IsActive ? 1 : 0);

                if (ws.IsActive)
                {
                    visual.Pill.Opacity = 1.0;
                    visual.Pill.SetResourceReference(Border.BackgroundProperty, "HoverPillFill");
                    visual.Pill.SetResourceReference(Border.BorderBrushProperty, "DividerBrush");
                }
                else
                {
                    visual.Pill.BorderBrush = null;
                    if (visual.IsHovered)
                    {
                        visual.Pill.Opacity = 1.0;
                        visual.Pill.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");
                    }
                    else
                    {
                        visual.Pill.Opacity = 0.62;
                        visual.Pill.Background = Brushes.Transparent;
                    }
                }
            }

            if (tileChanged)
            {
                visual.IsAutoTiling = ws.IsAutoTiling;
                visual.TileIcon.Visibility = ws.IsAutoTiling ? Visibility.Visible : Visibility.Collapsed;
            }

            if (tileChanged || countChanged)
            {
                visual.WindowCount = ws.WindowCount;
                visual.Pill.ToolTip = ws.IsAutoTiling
                    ? $"Workspace {ws.Index} ({ws.WindowCount} win · Auto-Tile)"
                    : $"Workspace {ws.Index} ({ws.WindowCount} win)";
            }

            visual.Initialized = true;
        }
    }

    private sealed class WorkspacePillVisual(int workspaceIndex, Border pill, TextBlock numText, Border tileIcon)
    {
        public int WorkspaceIndex { get; } = workspaceIndex;
        public Border Pill { get; } = pill;
        public TextBlock NumText { get; } = numText;
        public Border TileIcon { get; } = tileIcon;
        public bool Initialized;
        public bool IsVisible;
        public bool IsActive;
        public bool IsHovered;
        public bool IsAutoTiling;
        public int WindowCount = -1;
        public string LastLabel = workspaceIndex.ToString();
    }

    private ContextMenu BuildContextMenu()
    {
        var menu = new ContextMenu();

        var toggleTile = new MenuItem { Header = "Toggle Auto-Tiling on Active Workspace (Alt+T)" };
        toggleTile.Click += (_, _) => _workspaces.ToggleAutoTiling();
        menu.Items.Add(toggleTile);

        var jumpMenu = new MenuItem { Header = "Jump to Workspace" };
        for (int i = 1; i <= 9; i++)
        {
            int wsIdx = i;
            var item = new MenuItem { Header = $"Workspace {wsIdx}  (Alt+{wsIdx})" };
            item.Click += (_, _) => _workspaces.SwitchToWorkspace(wsIdx);
            jumpMenu.Items.Add(item);
        }
        menu.Items.Add(jumpMenu);

        menu.Items.Add(new Separator());

        var restoreAll = new MenuItem { Header = "Restore All Workspace Windows (Ctrl+Alt+Shift+W)" };
        restoreAll.Click += (_, _) => _workspaces.RestoreAllWindows();
        menu.Items.Add(restoreAll);

        return menu;
    }

    public void Dispose()
    {
        _workspaces.WorkspaceChanged -= OnWorkspaceChanged;
    }
}
