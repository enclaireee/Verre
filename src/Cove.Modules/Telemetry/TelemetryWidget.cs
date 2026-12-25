using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.DesignSystem.Controls;

namespace Cove.Modules.Telemetry;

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
    private int _pollInFlight;
    private string? _lastStatText;
    private volatile bool _disposed;

    public string Id => "telemetry";
    public string DisplayName => "Live System Stats & Processes";
    public TopBarZone Zone => TopBarZone.Right;
    public int Order => 5;

    public TelemetryWidget(ISystemTelemetryService telemetry, ISettingsStore settingsStore)
    {
        _telemetry = telemetry;
        _settingsStore = settingsStore;

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var ico = CoveIcons.Create(CoveIcons.Cpu, 12, "TextSecondaryBrush");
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
        if (_disposed || Interlocked.CompareExchange(ref _pollInFlight, 1, 0) != 0)
            return;

        _ = Task.Run(() =>
        {
            try
            {
                var snap = _telemetry.Sample();
                if (_disposed) return;

                string nextText;
                if (snap.DownloadKbps >= 512)
                {
                    string dl = snap.DownloadKbps >= 1024 ? $"{snap.DownloadKbps / 1024.0:0.0}M" : $"{snap.DownloadKbps:0}K";
                    nextText = $"{snap.CpuPercent}% · ↓{dl}";
                }
                else
                {
                    nextText = $"{snap.CpuPercent}% · {snap.RamUsedGb:0.0}G";
                }

                _ = _triggerButton.Dispatcher.BeginInvoke(() =>
                {
                    if (_disposed || string.Equals(_lastStatText, nextText, StringComparison.Ordinal))
                        return;
                    _lastStatText = nextText;
                    _statText.Text = nextText;
                });
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _pollInFlight, 0);
            }
        });
    }

    private void ToggleFlyout()
    {
        if (_flyout is { IsVisible: true })
        {
            _flyout.AnimateClose();
            return;
        }

        _flyout?.Close();
        var flyout = new TelemetryFlyout(_telemetry);
        flyout.Closed += (_, _) => { if (ReferenceEquals(_flyout, flyout)) _flyout = null; };
        _flyout = flyout;

        var (anchorX, bottomY) = FluidFlyoutWindow.GetAnchorPoint(_triggerButton, FlyoutAnchorAlignment.Center);
        flyout.ShowAnchoredBelow(anchorX, bottomY, FlyoutAnchorAlignment.Center);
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
        private const int MaxProcessRows = 6;

        private readonly ISystemTelemetryService _telemetry;
        private readonly TextBlock _cpuVal;
        private readonly ColumnDefinition _cpuFillCol;
        private readonly ColumnDefinition _cpuRestCol;
        private readonly TextBlock _ramVal;
        private readonly ColumnDefinition _ramFillCol;
        private readonly ColumnDefinition _ramRestCol;
        private readonly TextBlock _netVal;
        private readonly ProcessRowRef[] _processRows = new ProcessRowRef[MaxProcessRows];
        private readonly DispatcherTimer _timer;
        private int _refreshInFlight;
        private volatile bool _isClosed;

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

            root.Children.Add(CoveUiChrome.MakeHairlineDivider(verticalMargin: 10));

            root.Children.Add(CoveUiChrome.MakeSectionLabel("Top Memory Apps", new Thickness(2, 0, 2, 6)));

            var procList = new StackPanel();
            for (int i = 0; i < MaxProcessRows; i++)
            {
                var rowRef = CreateReusableProcessRow();
                _processRows[i] = rowRef;
                procList.Children.Add(rowRef.Row);
            }
            root.Children.Add(procList);

            root.Children.Add(CoveUiChrome.MakeHairlineDivider(verticalMargin: 10));

            var taskMgrBtn = new Button { Content = "Open Task Manager", Padding = new Thickness(8, 6, 8, 6), HorizontalContentAlignment = HorizontalAlignment.Center };
            taskMgrBtn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidRowButtonStyle");
            taskMgrBtn.SetResourceReference(Control.BackgroundProperty, "SubtleControlFill");
            taskMgrBtn.Click += (_, _) =>
            {
                try { using var _ = Process.Start(new ProcessStartInfo("taskmgr.exe") { UseShellExecute = true }); } catch { }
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

        private ProcessRowRef CreateReusableProcessRow()
        {
            var row = new Grid { Margin = new Thickness(2, 2, 0, 2), Visibility = Visibility.Collapsed };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var name = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            name.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

            var mem = new TextBlock { FontSize = 11, Margin = new Thickness(8, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
            mem.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            Typography.SetNumeralAlignment(mem, FontNumeralAlignment.Tabular);

            var killIcon = CoveIcons.Create(CoveIcons.Close, 10, "TextMutedBrush");
            var killIconHost = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = killIcon
            };

            var killBtn = new Button
            {
                Content = killIconHost,
                Width = 22,
                Height = 22,
                MinHeight = 22,
                Padding = new Thickness(0)
            };
            killBtn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
            killBtn.MouseEnter += (_, _) =>
            {
                killBtn.SetResourceReference(Control.BackgroundProperty, "StateDangerSoftFill");
                CoveIcons.SetBrushKey(killIcon, "StateDangerBrush");
            };
            killBtn.MouseLeave += (_, _) =>
            {
                killBtn.Background = Brushes.Transparent;
                CoveIcons.SetBrushKey(killIcon, "TextMutedBrush");
            };

            Grid.SetColumn(mem, 1);
            Grid.SetColumn(killBtn, 2);
            row.Children.Add(name);
            row.Children.Add(mem);
            row.Children.Add(killBtn);

            var rowRef = new ProcessRowRef(row, name, mem, killBtn);
            killBtn.Click += (_, _) =>
            {
                int pid = rowRef.CurrentPid;
                if (pid <= 0) return;
                _ = Task.Run(() =>
                {
                    _telemetry.TryKillProcess(pid);
                    if (!_isClosed)
                        _ = Dispatcher.BeginInvoke(RefreshData);
                });
            };
            return rowRef;
        }

        private void RefreshData()
        {
            if (_isClosed || Interlocked.CompareExchange(ref _refreshInFlight, 1, 0) != 0)
                return;

            _ = Task.Run(() =>
            {
                try
                {
                    var snap = _telemetry.Sample();
                    var topProcs = _telemetry.GetTopProcesses(MaxProcessRows);
                    if (_isClosed) return;

                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (_isClosed) return;
                        ApplyTelemetrySnapshot(snap, topProcs);
                    });
                }
                catch { }
                finally
                {
                    Interlocked.Exchange(ref _refreshInFlight, 0);
                }
            });
        }

        private void ApplyTelemetrySnapshot(SystemTelemetrySnapshot snap, IReadOnlyList<TopProcessInfo> topProcs)
        {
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

            int count = Math.Min(topProcs.Count, _processRows.Length);
            for (int i = 0; i < _processRows.Length; i++)
            {
                var rowRef = _processRows[i];
                if (i < count)
                {
                    var p = topProcs[i];
                    rowRef.CurrentPid = p.ProcessId;
                    if (!string.Equals(rowRef.Name.Text, p.Name, StringComparison.Ordinal))
                    {
                        rowRef.Name.Text = p.Name;
                        rowRef.KillButton.ToolTip = $"End {p.Name}";
                    }
                    string memStr = p.MemoryMb >= 1024 ? $"{p.MemoryMb / 1024.0:0.00} GB" : $"{p.MemoryMb:0} MB";
                    if (!string.Equals(rowRef.Mem.Text, memStr, StringComparison.Ordinal))
                        rowRef.Mem.Text = memStr;
                    if (rowRef.Row.Visibility != Visibility.Visible)
                        rowRef.Row.Visibility = Visibility.Visible;
                }
                else
                {
                    rowRef.CurrentPid = 0;
                    if (rowRef.Row.Visibility != Visibility.Collapsed)
                        rowRef.Row.Visibility = Visibility.Collapsed;
                }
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

        protected override void OnClosed(EventArgs e)
        {
            _isClosed = true;
            _timer.Stop();
            base.OnClosed(e);
        }

        private sealed class ProcessRowRef(Grid row, TextBlock name, TextBlock mem, Button killButton)
        {
            public Grid Row { get; } = row;
            public TextBlock Name { get; } = name;
            public TextBlock Mem { get; } = mem;
            public Button KillButton { get; } = killButton;
            public int CurrentPid { get; set; }
        }
    }
}
