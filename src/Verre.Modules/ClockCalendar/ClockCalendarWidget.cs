using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using Verre.Core.Config;
using Verre.Core.Contracts;
using Verre.Core.Focus;
using Verre.DesignSystem.Controls;

namespace Verre.Modules.ClockCalendar;

/// <summary>
/// Dedicated macOS-style Date &amp; Tabular Clock on the far right of the Top Bar.
/// Click opens an Itsycal/Dato-inspired Calendar, Live Clock, World Clock strip, and Quick Focus Timer flyout.
/// </summary>
public sealed class ClockCalendarWidget : ITopBarWidget
{
    private readonly ISettingsStore _settingsStore;
    private readonly FocusTimerEngine _focusTimer;
    private readonly IOsdBus _osd;

    private readonly Button _triggerButton;
    private readonly TextBlock _clockText;
    private readonly DispatcherTimer _clockTimer;
    private ClockCalendarFlyout? _flyout;
    private bool _disposed;

    public string Id => "clock-calendar";
    public string DisplayName => "Clock & Calendar";
    public TopBarZone Zone => TopBarZone.Right;
    public int Order => 30;

    public ClockCalendarWidget(ISettingsStore settingsStore, FocusTimerEngine focusTimer, IOsdBus osd)
    {
        _settingsStore = settingsStore;
        _focusTimer = focusTimer;
        _osd = osd;

        _clockText = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center
        };
        _clockText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _clockText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        Typography.SetNumeralAlignment(_clockText, FontNumeralAlignment.Tabular);

        _triggerButton = new Button
        {
            Content = _clockText,
            Padding = new Thickness(7, 3, 7, 3),
            ToolTip = "Open Calendar & World Clock"
        };
        _triggerButton.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
        _triggerButton.Click += (_, _) => ToggleFlyout();

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => UpdateClock();
    }

    public object CreateView() => _triggerButton;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _settingsStore.SettingsChanged += OnSettingsChanged;
        _triggerButton.Dispatcher.Invoke(() =>
        {
            UpdateClock();
            _clockTimer.Start();
        });
        return Task.CompletedTask;
    }

    private void OnSettingsChanged(object? sender, ShellSettings settings) =>
        _triggerButton.Dispatcher.BeginInvoke(UpdateClock);

    private void UpdateClock()
    {
        string fmt = string.IsNullOrWhiteSpace(_settingsStore.Current.TopBar.ClockFormat)
            ? "ddd MMM d  HH:mm"
            : _settingsStore.Current.TopBar.ClockFormat;
        try { _clockText.Text = DateTime.Now.ToString(fmt); }
        catch { _clockText.Text = DateTime.Now.ToString("ddd MMM d  HH:mm"); }
    }

    private void ToggleFlyout()
    {
        if (_flyout is { IsVisible: true })
        {
            _flyout.AnimateClose();
            return;
        }

        _flyout?.Close();
        _flyout = new ClockCalendarFlyout(_focusTimer, _osd);

        var pt = _triggerButton.PointToScreen(new Point(_triggerButton.ActualWidth, _triggerButton.ActualHeight));
        var src = PresentationSource.FromVisual(_triggerButton);
        double dpiX = src?.CompositionTarget?.TransformFromDevice.M11 ?? 1.0;
        double dpiY = src?.CompositionTarget?.TransformFromDevice.M22 ?? 1.0;

        _flyout.ShowAnchoredBelow((pt.X * dpiX) - 146, (pt.Y * dpiY) + 4);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _clockTimer.Stop();
        _settingsStore.SettingsChanged -= OnSettingsChanged;
        if (_flyout is { } f && !f.Dispatcher.HasShutdownStarted && !f.Dispatcher.HasShutdownFinished)
        {
            try { f.Dispatcher.Invoke(() => { if (f.IsLoaded) f.Close(); }); } catch { }
        }
        _flyout = null;
    }

    private sealed class ClockCalendarFlyout : FluidFlyoutWindow
    {
        private readonly FocusTimerEngine _focus;
        private readonly IOsdBus _osd;

        private readonly TextBlock _liveTime;
        private readonly TextBlock _liveDate;
        private readonly TextBlock _monthTitle;
        private readonly Grid _daysGrid;
        private readonly StackPanel _worldClockStrip;
        private readonly DispatcherTimer _secTimer;
        private DateTime _displayMonth;

        public ClockCalendarFlyout(FocusTimerEngine focus, IOsdBus osd)
        {
            _focus = focus;
            _osd = osd;
            _displayMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);

            var root = new StackPanel { Width = 278 };

            // Live Digital Clock Header
            _liveTime = new TextBlock
            {
                FontSize = 26,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(2, 0, 2, 0)
            };
            _liveTime.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
            _liveTime.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            Typography.SetNumeralAlignment(_liveTime, FontNumeralAlignment.Tabular);

            _liveDate = new TextBlock
            {
                FontSize = 11.5,
                Margin = new Thickness(2, 1, 2, 8)
            };
            _liveDate.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

            root.Children.Add(_liveTime);
            root.Children.Add(_liveDate);
            root.Children.Add(MakeDivider());

            // Month Navigation Bar
            var navRow = new Grid { Margin = new Thickness(2, 2, 2, 8) };
            navRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            navRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            _monthTitle = new TextBlock
            {
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            _monthTitle.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

            var navBtns = new StackPanel { Orientation = Orientation.Horizontal };
            navBtns.Children.Add(MakeNavBtn(VerreIcons.ChevronLeft, "Previous month", () => { _displayMonth = _displayMonth.AddMonths(-1); RenderCalendar(); }));

            var todayBtn = new Button { Content = "Today", FontSize = 10.5, Padding = new Thickness(7, 2, 7, 2), Margin = new Thickness(2, 0, 2, 0) };
            todayBtn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
            todayBtn.Click += (_, _) => { _displayMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1); RenderCalendar(); };
            navBtns.Children.Add(todayBtn);

            navBtns.Children.Add(MakeNavBtn(VerreIcons.ChevronRight, "Next month", () => { _displayMonth = _displayMonth.AddMonths(1); RenderCalendar(); }));
            Grid.SetColumn(navBtns, 1);
            navRow.Children.Add(_monthTitle);
            navRow.Children.Add(navBtns);
            root.Children.Add(navRow);

            // Weekday Headers (Mon..Sun)
            var dowGrid = new Grid { Margin = new Thickness(0, 0, 0, 4) };
            string[] dows = ["Mo", "Tu", "We", "Th", "Fr", "Sa", "Su"];
            for (int c = 0; c < 7; c++)
            {
                dowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var tb = new TextBlock
                {
                    Text = dows[c],
                    FontSize = 10.5,
                    FontWeight = FontWeights.Medium,
                    HorizontalAlignment = HorizontalAlignment.Center
                };
                tb.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
                Grid.SetColumn(tb, c);
                dowGrid.Children.Add(tb);
            }
            root.Children.Add(dowGrid);

            _daysGrid = new Grid();
            for (int c = 0; c < 7; c++) _daysGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (int r = 0; r < 6; r++) _daysGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(25) });
            root.Children.Add(_daysGrid);

            root.Children.Add(MakeDivider());

            // Quick Focus Timer Launcher (starts in Dynamic Island!)
            var timerHeader = new TextBlock { Text = "Quick Timer (Dynamic Island)", FontSize = 10.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 0, 2, 5) };
            timerHeader.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            root.Children.Add(timerHeader);

            var timerRow = new Grid();
            int[] mins = [5, 15, 25, 50];
            for (int i = 0; i < mins.Length; i++)
            {
                if (i > 0) timerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5) });
                timerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                int m = mins[i];
                var b = new Button
                {
                    Content = $"{m}m",
                    FontSize = 11,
                    Padding = new Thickness(4, 5, 4, 5),
                    HorizontalContentAlignment = HorizontalAlignment.Center
                };
                b.SetResourceReference(FrameworkElement.StyleProperty, "LiquidRowButtonStyle");
                b.SetResourceReference(Control.BackgroundProperty, "SubtleControlFill");
                b.Click += (_, _) =>
                {
                    _focus.SetPreset(m, Math.Max(1, m / 5));
                    if (!_focus.IsRunning) _focus.TogglePause();
                    _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE823", $"Timer · {m}m started", DurationMs: 1200));
                    AnimateClose();
                };
                Grid.SetColumn(b, i * 2);
                timerRow.Children.Add(b);
            }
            root.Children.Add(timerRow);

            root.Children.Add(MakeDivider());

            // World Clock Strip
            _worldClockStrip = new StackPanel();
            root.Children.Add(_worldClockStrip);

            SetFlyoutContent(root, padding: new Thickness(12));

            _secTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _secTimer.Tick += (_, _) => RefreshTimeAndWorldClocks();
            IsVisibleChanged += (_, _) =>
            {
                if (IsVisible) { RefreshTimeAndWorldClocks(); RenderCalendar(); _secTimer.Start(); }
                else _secTimer.Stop();
            };

            RefreshTimeAndWorldClocks();
            RenderCalendar();
        }

        private void RefreshTimeAndWorldClocks()
        {
            var now = DateTime.Now;
            _liveTime.Text = now.ToString("HH:mm:ss");
            _liveDate.Text = now.ToString("dddd, MMMM d, yyyy");

            _worldClockStrip.Children.Clear();
            (string City, string TzId)[] zones =
            [
                ("UTC", "UTC"),
                ("London", "GMT Standard Time"),
                ("New York", "Eastern Standard Time"),
                ("Tokyo", "Tokyo Standard Time")
            ];

            var grid = new Grid();
            for (int i = 0; i < zones.Length; i++)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                string timeStr = "--:--";
                try
                {
                    var tz = TimeZoneInfo.FindSystemTimeZoneById(zones[i].TzId);
                    timeStr = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, tz).ToString("HH:mm");
                }
                catch { }

                var cell = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
                var cName = new TextBlock { Text = zones[i].City, FontSize = 10, HorizontalAlignment = HorizontalAlignment.Center };
                cName.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
                var cTime = new TextBlock { Text = timeStr, FontSize = 11.5, FontWeight = FontWeights.Medium, HorizontalAlignment = HorizontalAlignment.Center };
                cTime.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
                Typography.SetNumeralAlignment(cTime, FontNumeralAlignment.Tabular);

                cell.Children.Add(cName);
                cell.Children.Add(cTime);
                Grid.SetColumn(cell, i);
                grid.Children.Add(cell);
            }
            _worldClockStrip.Children.Add(grid);
        }

        private void RenderCalendar()
        {
            _monthTitle.Text = _displayMonth.ToString("MMMM yyyy", CultureInfo.CurrentCulture);
            _daysGrid.Children.Clear();

            var firstDay = _displayMonth;
            int offset = ((int)firstDay.DayOfWeek + 6) % 7; // Monday = 0
            var cursor = firstDay.AddDays(-offset);
            var today = DateTime.Today;

            for (int r = 0; r < 6; r++)
            {
                for (int c = 0; c < 7; c++)
                {
                    bool inMonth = cursor.Month == _displayMonth.Month;
                    bool isToday = cursor.Date == today;

                    var tb = new TextBlock
                    {
                        Text = cursor.Day.ToString(),
                        FontSize = 11.5,
                        FontWeight = isToday ? FontWeights.SemiBold : FontWeights.Normal,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);

                    if (isToday)
                        tb.Foreground = Brushes.White;
                    else
                        tb.SetResourceReference(TextBlock.ForegroundProperty, inMonth ? "TextPrimaryBrush" : "TextMutedBrush");

                    var cell = new Border
                    {
                        Width = 26,
                        Height = 26,
                        CornerRadius = new CornerRadius(13),
                        Opacity = inMonth ? 1.0 : 0.42,
                        Child = tb
                    };
                    if (isToday)
                        cell.SetResourceReference(Border.BackgroundProperty, "AccentBrush");

                    Grid.SetRow(cell, r);
                    Grid.SetColumn(cell, c);
                    _daysGrid.Children.Add(cell);
                    cursor = cursor.AddDays(1);
                }
            }
        }

        private static Button MakeNavBtn(string iconPath, string tooltip, Action onClick)
        {
            var b = new Button
            {
                Content = VerreIcons.Create(iconPath, 12, "TextSecondaryBrush"),
                Padding = new Thickness(4, 3, 4, 3),
                ToolTip = tooltip
            };
            b.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
            b.Click += (_, _) => onClick();
            return b;
        }

        private static Border MakeDivider()
        {
            var b = new Border { Height = 1, Margin = new Thickness(2, 7, 2, 7) };
            b.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
            return b;
        }
    }
}
