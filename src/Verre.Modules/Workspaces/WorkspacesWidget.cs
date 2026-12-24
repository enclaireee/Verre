using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Verre.Core.Contracts;

namespace Verre.Modules.Workspaces;

/// <summary>
/// Ultra-minimal Windows 11 Virtual Desktop indicator pills in the Left zone.
/// Click any dot to jump desktops, scroll wheel to cycle desktops, or click the single dot to open Task View.
/// </summary>
public sealed class WorkspacesWidget : ITopBarWidget
{
    private readonly IVirtualDesktopService _desktops;
    private readonly StackPanel _strip = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _container = new() { Background = Brushes.Transparent, Padding = new Thickness(4, 2, 4, 2), Cursor = Cursors.Hand };
    private DispatcherTimer? _pollTimer;
    private VirtualDesktopSnapshot _lastSnap = new(-1, -1, false);

    public string Id => "workspaces";
    public string DisplayName => "Virtual Desktops";
    public TopBarZone Zone => TopBarZone.Left;
    public int Order => 20;

    public WorkspacesWidget(IVirtualDesktopService desktops)
    {
        _desktops = desktops;
        _container.Child = _strip;
        _container.ToolTip = "Scroll to switch desktops · Click to jump";
        _container.MouseWheel += (_, e) =>
        {
            if (e.Delta > 0) _desktops.SwitchToPrevious();
            else if (e.Delta < 0) _desktops.SwitchToNext();
            RefreshNow();
        };
    }

    public object CreateView() => _container;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _container.Dispatcher.Invoke(() =>
        {
            RefreshNow();
            _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
            _pollTimer.Tick += (_, _) => RefreshNow();
            _pollTimer.Start();
        });
        return Task.CompletedTask;
    }

    private void RefreshNow()
    {
        var snap = _desktops.GetSnapshot();
        if (snap == _lastSnap) return;
        _lastSnap = snap;

        _strip.Children.Clear();
        if (!snap.IsAvailable || snap.DesktopCount <= 1)
        {
            // Keep resting bar ultra-minimal: tiny subtle Task View dot when only 1 desktop exists
            var single = new Border
            {
                Width = 6,
                Height = 6,
                CornerRadius = new CornerRadius(3),
                Margin = new Thickness(3, 0, 3, 0),
                Opacity = 0.45,
                ToolTip = "Desktop 1 · Click for Task View"
            };
            single.SetResourceReference(Border.BackgroundProperty, "TextSecondaryBrush");
            single.MouseLeftButtonUp += (_, _) => _desktops.OpenTaskView();
            _strip.Children.Add(single);
            return;
        }

        int shown = Math.Min(snap.DesktopCount, 8);
        for (int i = 0; i < shown; i++)
        {
            int targetIdx = i;
            bool active = i == snap.CurrentIndex;
            var pill = new Border
            {
                Width = active ? 16 : 6,
                Height = 6,
                CornerRadius = new CornerRadius(3),
                Margin = new Thickness(2.5, 0, 2.5, 0),
                Opacity = active ? 0.95 : 0.42,
                ToolTip = $"Desktop {i + 1}"
            };
            pill.SetResourceReference(Border.BackgroundProperty, active ? "TextPrimaryBrush" : "TextSecondaryBrush");
            pill.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                _desktops.SwitchToIndex(targetIdx);
                RefreshNow();
            };
            _strip.Children.Add(pill);
        }
    }

    public void Dispose()
    {
        _pollTimer?.Stop();
    }
}
