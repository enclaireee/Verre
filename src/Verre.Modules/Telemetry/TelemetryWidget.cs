using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using Verre.Core.Config;
using Verre.Core.Contracts;
using Verre.DesignSystem.Controls;

namespace Verre.Modules.Telemetry;

/// <summary>
/// Optional ultra-clean live system telemetry pill in the Top Bar Right zone (Stats / YASB style).
/// Uses 0% CPU when hidden. Clicking opens a live Activity &amp; Top Processes flyout with responsive
/// proportional usage bars and 1-click End Task.
/// </summary>
public sealed class TelemetryWidget : ITopBarWidget
{
    private readonly ISystemTelemetryService _telemetry;
    private readonly ISettingsStore _settingsStore;

    private readonly Button _triggerButton;
    private readonly TextBlock _statText;
    private readonly DispatcherTimer _pollTimer;
    private TelemetryFlyout? _flyout;
    private bool _disposed;

    public string Id => "telemetry";
    public string DisplayName => "Live System Stats & Processes";
    public TopBarZone Zone => TopBarZone.Right;
    public int Order => 5;

    public TelemetryWidget(ISystemTelemetryService telemetry, ISettingsStore settingsStore)
    {
        _telemetry = telemetry;
        _settingsStore = settingsStore;

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var ico = VerreIcons.Create(VerreIcons.Cpu, 12, "TextSecondaryBrush");
        _statText = new TextBlock
        {
            Text = "CPU —",
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        _statText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _statText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        Typography.SetNumeralAlignment(_statText, FontNumeralAlignment.Tabular);

        row.Children.Add(ico);
        row.Children.Add(_statText);

        _triggerButton = new Button
        {
            Content = row,
            Padding = new Thickness(8, 0, 8, 0),
            ToolTip = "System Activity & Top Processes"
        };
        _triggerButton.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
        _triggerButton.Click += (_, _) => ToggleFlyout();

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.8) };
        _pollTimer.Tick += (_, _) => PollOnce();
    }

    public object CreateView() => _triggerButton;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _settingsStore.SettingsChanged += OnSettingsChanged;
        _triggerButton.Dispatcher.Invoke(SyncVisibilityAndPolling);
        return Task.CompletedTask;
    }

    private void OnSettingsChanged(object? sender, ShellSettings settings) =>
        _triggerButton.Dispatcher.BeginInvoke(SyncVisibilityAndPolling);

    private void SyncVisibilityAndPolling()
    {
        var s = _settingsStore.Current;
        bool explicitEnabled = s.EnabledWidgets.TryGetValue(Id, out bool e) && e;
        bool visible = s.TopBar.ShowLiveTelemetry || explicitEnabled;

        _triggerButton.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (visible)
        {
            PollOnce();
            if (!_pollTimer.IsEnabled) _pollTimer.Start();
        }
        else
        {
            _pollTimer.Stop();
        }
    }

    private void PollOnce()
    {
        var snap = _telemetry.Sample();
        if (snap.DownloadKbps >= 512)
        {
            string dl = snap.DownloadKbps >= 1024 ? $"{snap.DownloadKbps / 1024.0:0.0}M" : $"{snap.DownloadKbps:0}K";
            _statText.Text = $"{snap.CpuPercent}% · ↓{dl}";
        }
        else
        {
            _statText.Text = $"{snap.CpuPercent}% · {snap.RamUsedGb:0.0}G";
        }
    }

    private void ToggleFlyout()
    {
        if (_flyout is { IsVisible: true })
        {
            _flyout.AnimateClose();
            return;
        }

        _flyout?.Close();
        _flyout = new TelemetryFlyout(_telemetry);

        var (anchorX, bottomY) = FluidFlyoutWindow.GetAnchorPoint(_triggerButton, FlyoutAnchorAlignment.Center);
        _flyout.ShowAnchoredBelow(anchorX, bottomY, FlyoutAnchorAlignment.Center);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pollTimer.Stop();
        _settingsStore.SettingsChanged -= OnSettingsChanged;
        if (_flyout is { } f && !f.Dispatcher.HasShutdownStarted && !f.Dispatcher.HasShutdownFinished)
        {
            try { f.Dispatcher.Invoke(() => { if (f.IsLoaded) f.Close(); }); } catch { }
        }
        _flyout = null;
    }

    private sealed class TelemetryFlyout : FluidFlyoutWindow
    {
        private readonly ISystemTelemetryService _telemetry;
        private readonly TextBlock _cpuVal;
        private readonly ColumnDefinition _cpuFillCol;
        private readonly ColumnDefinition _cpuRestCol;
        private readonly TextBlock _ramVal;
        private readonly ColumnDefinition _ramFillCol;
        private readonly ColumnDefinition _ramRestCol;
        private readonly TextBlock _netVal;
        private readonly StackPanel _procList;
        private readonly DispatcherTimer _timer;

        public TelemetryFlyout(ISystemTelemetryService telemetry)
        {
            _telemetry = telemetry;
            var root = new StackPanel { Width = 288 };

            var title = new TextBlock { Text = "System Activity", FontSize = 13, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 0, 2, 10) };
            title.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
            title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            root.Children.Add(title);

            root.Children.Add(MakeMetricRow("CPU", out _cpuVal, out _cpuFillCol, out _cpuRestCol));
            root.Children.Add(MakeMetricRow("Memory", out _ramVal, out _ramFillCol, out _ramRestCol));

            var netRow = new Grid { Margin = new Thickness(2, 4, 2, 0) };
            var netLbl = new TextBlock { Text = "Network", FontSize = 12 };
            netLbl.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            _netVal = new TextBlock { Text = "↓ 0 KB/s  ↑ 0 KB/s", FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Right };
            _netVal.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            Typography.SetNumeralAlignment(_netVal, FontNumeralAlignment.Tabular);
            netRow.Children.Add(netLbl);
            netRow.Children.Add(_netVal);
            root.Children.Add(netRow);

            root.Children.Add(VerreUiChrome.MakeHairlineDivider(verticalMargin: 10));

            root.Children.Add(VerreUiChrome.MakeSectionLabel("Top Memory Apps", new Thickness(2, 0, 2, 6)));

            _procList = new StackPanel();
            root.Children.Add(_procList);

            root.Children.Add(VerreUiChrome.MakeHairlineDivider(verticalMargin: 10));

            var taskMgrBtn = new Button { Content = "Open Task Manager", Padding = new Thickness(8, 6, 8, 6), HorizontalContentAlignment = HorizontalAlignment.Center };
            taskMgrBtn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidRowButtonStyle");
            taskMgrBtn.SetResourceReference(Control.BackgroundProperty, "SubtleControlFill");
            taskMgrBtn.Click += (_, _) =>
            {
                try { Process.Start(new ProcessStartInfo("taskmgr.exe") { UseShellExecute = true }); } catch { }
                AnimateClose();
            };
            root.Children.Add(taskMgrBtn);

            SetFlyoutContent(root, padding: new Thickness(12));

            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) };
            _timer.Tick += (_, _) => RefreshData();
            IsVisibleChanged += (_, _) =>
            {
                if (IsVisible) { RefreshData(); _timer.Start(); }
                else _timer.Stop();
            };
        }

        private void RefreshData()
        {
            var snap = _telemetry.Sample();
            double cpuFrac = Math.Clamp(snap.CpuPercent / 100.0, 0.0, 1.0);
            _cpuVal.Text = $"{snap.CpuPercent}%";
            _cpuFillCol.Width = new GridLength(cpuFrac, GridUnitType.Star);
            _cpuRestCol.Width = new GridLength(Math.Max(0.0, 1.0 - cpuFrac), GridUnitType.Star);

            double ramFrac = snap.RamTotalGb > 0 ? Math.Clamp(snap.RamUsedGb / snap.RamTotalGb, 0.0, 1.0) : 0.0;
            _ramVal.Text = $"{snap.RamUsedGb:0.0} / {snap.RamTotalGb:0.0} GB";
            _ramFillCol.Width = new GridLength(ramFrac, GridUnitType.Star);
            _ramRestCol.Width = new GridLength(Math.Max(0.0, 1.0 - ramFrac), GridUnitType.Star);

            string dl = snap.DownloadKbps >= 1024 ? $"{snap.DownloadKbps / 1024.0:0.0} MB/s" : $"{snap.DownloadKbps:0} KB/s";
            string ul = snap.UploadKbps >= 1024 ? $"{snap.UploadKbps / 1024.0:0.0} MB/s" : $"{snap.UploadKbps:0} KB/s";
            _netVal.Text = $"↓ {dl}  ↑ {ul}";

            _procList.Children.Clear();
            foreach (var p in _telemetry.GetTopProcesses(6))
            {
                int pid = p.ProcessId;
                var row = new Grid { Margin = new Thickness(2, 2, 0, 2) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var name = new TextBlock { Text = p.Name, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
                name.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

                string memStr = p.MemoryMb >= 1024 ? $"{p.MemoryMb / 1024.0:0.00} GB" : $"{p.MemoryMb:0} MB";
                var mem = new TextBlock { Text = memStr, FontSize = 11, Margin = new Thickness(8, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
                mem.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
                Typography.SetNumeralAlignment(mem, FontNumeralAlignment.Tabular);

                var killIconHost = new Border
                {
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = VerreIcons.Create(VerreIcons.Close, 10, "TextMutedBrush")
                };

                var killBtn = new Button
                {
                    Content = killIconHost,
                    Width = 22,
                    Height = 22,
                    MinHeight = 22,
                    Padding = new Thickness(0),
                    ToolTip = $"End {p.Name}"
                };
                killBtn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
                killBtn.MouseEnter += (_, _) =>
                {
                    killBtn.SetResourceReference(Control.BackgroundProperty, "StateDangerSoftFill");
                    killIconHost.Child = VerreIcons.Create(VerreIcons.Close, 10, "StateDangerBrush");
                };
                killBtn.MouseLeave += (_, _) =>
                {
                    killBtn.Background = Brushes.Transparent;
                    killIconHost.Child = VerreIcons.Create(VerreIcons.Close, 10, "TextMutedBrush");
                };
                killBtn.Click += (_, _) => { _telemetry.TryKillProcess(pid); RefreshData(); };

                Grid.SetColumn(mem, 1);
                Grid.SetColumn(killBtn, 2);
                row.Children.Add(name);
                row.Children.Add(mem);
                row.Children.Add(killBtn);
                _procList.Children.Add(row);
            }
        }

        private static StackPanel MakeMetricRow(
            string label,
            out TextBlock valueText,
            out ColumnDefinition fillCol,
            out ColumnDefinition restCol)
        {
            var stack = new StackPanel { Margin = new Thickness(2, 0, 2, 8) };
            var top = new Grid { Margin = new Thickness(0, 0, 0, 4) };
            var lbl = new TextBlock { Text = label, FontSize = 12 };
            lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

            valueText = new TextBlock { Text = "—", FontSize = 11.5, FontWeight = FontWeights.Medium, HorizontalAlignment = HorizontalAlignment.Right };
            valueText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            Typography.SetNumeralAlignment(valueText, FontNumeralAlignment.Tabular);
            top.Children.Add(lbl);
            top.Children.Add(valueText);

            var barGrid = new Grid();
            fillCol = new ColumnDefinition { Width = new GridLength(0, GridUnitType.Star) };
            restCol = new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) };
            barGrid.ColumnDefinitions.Add(fillCol);
            barGrid.ColumnDefinitions.Add(restCol);

            var fill = new Border { Height = 4, CornerRadius = new CornerRadius(2) };
            fill.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
            barGrid.Children.Add(fill);

            var track = new Border { Height = 4, CornerRadius = new CornerRadius(2), Child = barGrid };
            track.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");

            stack.Children.Add(top);
            stack.Children.Add(track);
            return stack;
        }
    }
}
