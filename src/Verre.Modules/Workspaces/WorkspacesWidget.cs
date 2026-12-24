using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Verre.Core.Contracts;
using Verre.DesignSystem.Controls;

namespace Verre.Modules.Workspaces;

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
    private string _lastSignature = string.Empty;

    public string Id => "workspaces";
    public string DisplayName => "Linux Workspaces";
    public TopBarZone Zone => TopBarZone.Left;
    public int Order => 20;

    public WorkspacesWidget(IWorkspaceService workspaces)
    {
        _workspaces = workspaces;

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
        var visible = snap.Workspaces
            .Where(w => w.IsActive || w.IsOccupied)
            .ToList();

        if (visible.Count == 0 && snap.Workspaces.Count > 0)
            visible.Add(snap.Workspaces[0]);

        string sig = string.Join("|", visible.Select(w => $"{w.Index}:{w.Label}:{w.IsActive}:{w.IsAutoTiling}:{w.WindowCount}"));
        if (string.Equals(sig, _lastSignature, StringComparison.Ordinal))
            return;
        _lastSignature = sig;

        _strip.Children.Clear();

        // Subtle separator dot/hairline separating Active App label from Workspace pills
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

        foreach (var ws in visible)
        {
            int targetIdx = ws.Index;

            var inner = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };

            var numText = new TextBlock
            {
                Text = ws.Label,
                FontSize = 11,
                FontWeight = ws.IsActive ? FontWeights.SemiBold : FontWeights.Medium,
                VerticalAlignment = VerticalAlignment.Center
            };
            numText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
            numText.SetResourceReference(TextBlock.ForegroundProperty, ws.IsActive ? "TextPrimaryBrush" : "TextSecondaryBrush");
            Typography.SetNumeralAlignment(numText, FontNumeralAlignment.Tabular);
            inner.Children.Add(numText);

            if (ws.IsAutoTiling)
            {
                var tileIcon = new Border
                {
                    Margin = new Thickness(4, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Opacity = ws.IsActive ? 0.95 : 0.65,
                    Child = VerreIcons.Create(VerreIcons.LayoutGrid, 9.5, "AccentBrush")
                };
                inner.Children.Add(tileIcon);
            }

            var pill = new Border
            {
                MinWidth = ws.IsActive ? 22 : 20,
                Height = 20,
                Padding = new Thickness(ws.IsActive ? 8 : 6, 0, ws.IsActive ? 8 : 6, 0),
                Margin = new Thickness(1, 0, 1, 0),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(ws.IsActive ? 1 : 0),
                VerticalAlignment = VerticalAlignment.Center,
                SnapsToDevicePixels = true,
                Child = inner,
                ToolTip = ws.IsAutoTiling
                    ? $"Workspace {ws.Index} ({ws.WindowCount} win · Auto-Tile)"
                    : $"Workspace {ws.Index} ({ws.WindowCount} win)"
            };

            if (ws.IsActive)
            {
                pill.SetResourceReference(Border.BackgroundProperty, "HoverPillFill");
                pill.SetResourceReference(Border.BorderBrushProperty, "DividerBrush");
            }
            else
            {
                pill.Background = Brushes.Transparent;
                pill.Opacity = 0.62;
            }

            pill.MouseEnter += (_, _) =>
            {
                if (!ws.IsActive)
                {
                    pill.Opacity = 1.0;
                    pill.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");
                }
            };
            pill.MouseLeave += (_, _) =>
            {
                if (!ws.IsActive)
                {
                    pill.Opacity = 0.62;
                    pill.Background = Brushes.Transparent;
                }
            };
            pill.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                _workspaces.SwitchToWorkspace(targetIdx);
            };

            _strip.Children.Add(pill);
        }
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
