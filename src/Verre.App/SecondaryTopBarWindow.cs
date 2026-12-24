using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Verre.Core.Config;
using Verre.Core.Contracts;
using Verre.Win32.Native;

namespace Verre.App;

/// <summary>
/// Whisper-quiet mirror Top Bar spawned automatically on secondary monitors when
/// MultiMonitorTopBar is enabled, displaying active workspace badge and synchronized tabular clock.
/// </summary>
public sealed class SecondaryTopBarWindow : Window
{
    private readonly DisplayMonitorInfo _monitor;
    private readonly ISettingsStore _settingsStore;
    private readonly IWorkspaceService _workspaces;
    private readonly TextBlock _wsLabel;
    private readonly TextBlock _clockLabel;
    private readonly DispatcherTimer _clockTimer;

    public SecondaryTopBarWindow(DisplayMonitorInfo monitor, ISettingsStore settingsStore, IWorkspaceService workspaces)
    {
        _monitor = monitor;
        _settingsStore = settingsStore;
        _workspaces = workspaces;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;

        double scale = Math.Max(0.5, monitor.DpiScale);
        Left = monitor.BoundsPx.Left / scale;
        Top = monitor.BoundsPx.Top / scale;
        Width = monitor.BoundsPx.Width / scale;
        Height = Math.Clamp(settingsStore.Current.TopBar.HeightPx, 26, 48);

        var grid = new Grid { Margin = new Thickness(12, 0, 12, 0) };
        _wsLabel = new TextBlock
        {
            Text = $"WS {workspaces.ActiveWorkspace}",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        _wsLabel.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _wsLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

        _clockLabel = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        _clockLabel.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _clockLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        Typography.SetNumeralAlignment(_clockLabel, FontNumeralAlignment.Tabular);

        grid.Children.Add(_wsLabel);
        grid.Children.Add(_clockLabel);

        var bg = new Border { Child = grid };
        if (settingsStore.Current.TopBar.Style != TopBarVisualStyle.BareTransparent)
            bg.SetResourceReference(Border.BackgroundProperty, "GlassTopBarFill");
        Content = bg;

        SourceInitialized += (_, _) =>
        {
            nint hwnd = new WindowInteropHelper(this).Handle;
            Win32Interop.ApplyToolWindowStyle(hwnd, noActivate: true);
            if (settingsStore.Current.TopBar.Style != TopBarVisualStyle.BareTransparent)
            {
                byte tint = Verre.DesignSystem.Controls.AdaptiveThemeManager.IsCurrentlyLight ? (byte)236 : (byte)16;
                Win32Interop.EnableAcrylicBlur(hwnd, 110, tint, tint, (byte)Math.Min(255, tint + 6));
            }
        };

        _workspaces.WorkspaceChanged += OnWorkspaceChanged;
        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => UpdateClock();
        UpdateClock();
        _clockTimer.Start();
    }

    private void OnWorkspaceChanged(object? sender, WorkspaceSnapshot snap) =>
        Dispatcher.BeginInvoke(() => _wsLabel.Text = $"WS {snap.ActiveWorkspace}");

    private void UpdateClock()
    {
        string fmt = string.IsNullOrWhiteSpace(_settingsStore.Current.TopBar.ClockFormat)
            ? "ddd, HH:mm"
            : _settingsStore.Current.TopBar.ClockFormat;
        try { _clockLabel.Text = DateTime.Now.ToString(fmt); }
        catch { _clockLabel.Text = DateTime.Now.ToString("ddd, HH:mm"); }
    }

    protected override void OnClosed(EventArgs e)
    {
        _clockTimer.Stop();
        _workspaces.WorkspaceChanged -= OnWorkspaceChanged;
        base.OnClosed(e);
    }
}
