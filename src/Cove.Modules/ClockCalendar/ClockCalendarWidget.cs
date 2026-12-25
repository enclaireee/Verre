using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Cove.Core.Clock;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.Core.Focus;
using Cove.DesignSystem.Controls;
using WpfClipboard = System.Windows.Clipboard;

namespace Cove.Modules.ClockCalendar;

/// <summary>
/// Dedicated macOS-style Date &amp; Tabular Clock on the far right of the Top Bar.
/// Click opens an Itsycal/Dato-inspired Calendar (with WCAG-safe accent contrast &amp; click-to-copy date),
/// Live Clock, Quick Timer strip, and zero-flicker in-place updating World Clocks.
/// </summary>
public sealed class ClockCalendarWidget : ITopBarWidget
{
    private readonly ISettingsStore _settingsStore;
    private readonly FocusTimerEngine _focusTimer;
    private readonly IOsdBus _osd;

    private readonly Button _triggerButton;
    private readonly TextBlock _clockText;
    private readonly DispatcherTimer _clockTimer;
    private readonly EventHandler _timeChangedHandler;
    private ClockCalendarFlyout? _flyout;
    private string _lastClockText = string.Empty;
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
            Padding = new Thickness(8, 0, 8, 0),
            ToolTip = "Calendar & World Clock"
        };
        _triggerButton.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
        _triggerButton.Click += (_, _) => ToggleFlyout();

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => UpdateClockAndSchedule();

        _timeChangedHandler = (_, _) =>
        {
            if (!_disposed)
                _triggerButton.Dispatcher.BeginInvoke(UpdateClockAndSchedule);
        };
    }

    public object CreateView() => _triggerButton;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _settingsStore.SettingsChanged += OnSettingsChanged;
        SystemEvents.TimeChanged += _timeChangedHandler;
        _triggerButton.Dispatcher.Invoke(UpdateClockAndSchedule);
        return Task.CompletedTask;
    }

    private void OnSettingsChanged(object? sender, ShellSettings settings) =>
        _triggerButton.Dispatcher.BeginInvoke(UpdateClockAndSchedule);

    private void UpdateClockAndSchedule()
    {
        if (_disposed) return;

        var now = DateTime.Now;
        string fmt = string.IsNullOrWhiteSpace(_settingsStore.Current.TopBar.ClockFormat)
            ? "ddd MMM d  HH:mm"
            : _settingsStore.Current.TopBar.ClockFormat;

        string formatted;
        try { formatted = now.ToString(fmt); }
        catch { formatted = now.ToString("ddd MMM d  HH:mm"); }

        if (!string.Equals(formatted, _lastClockText, StringComparison.Ordinal))
        {
            _lastClockText = formatted;
            _clockText.Text = formatted;
        }

        _clockTimer.Stop();
        _clockTimer.Interval = ClockScheduleHelper.ComputeNextTickDelay(now, fmt);
        _clockTimer.Start();
    }

    private void ToggleFlyout()
    {
        if (_flyout is { IsVisible: true })
        {
            _flyout.AnimateClose();
            return;
        }

        _flyout?.Close();
        var flyout = new ClockCalendarFlyout(_focusTimer, _osd);
        flyout.Closed += (_, _) => { if (ReferenceEquals(_flyout, flyout)) _flyout = null; };
        _flyout = flyout;

        var (anchorX, bottomY) = FluidFlyoutWindow.GetAnchorPoint(_triggerButton, FlyoutAnchorAlignment.Right);
        flyout.ShowAnchoredBelow(anchorX, bottomY, FlyoutAnchorAlignment.Right);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _clockTimer.Stop();
        _settingsStore.SettingsChanged -= OnSettingsChanged;
        SystemEvents.TimeChanged -= _timeChangedHandler;
        if (_flyout is { } f && !f.Dispatcher.HasShutdownStarted && !f.Dispatcher.HasShutdownFinished)
        {
            try { f.Dispatcher.Invoke(() => { if (f.IsLoaded) f.Close(); }); } catch { }
        }
        _flyout = null;
    }

    private sealed class ClockCalendarFlyout : FluidFlyoutWindow
    {
        private static readonly (string City, TimeZoneInfo? Zone)[] WorldZones =
        [
            ("UTC", ResolveZone("UTC")),
            ("London", ResolveZone("GMT Standard Time")),
            ("New York", ResolveZone("Eastern Standard Time")),
            ("Tokyo", ResolveZone("Tokyo Standard Time"))
        ];

        private static TimeZoneInfo? ResolveZone(string id)
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch { return null; }
        }

        private readonly FocusTimerEngine _focus;
        private readonly IOsdBus _osd;

        private readonly TextBlock _liveTime;
        private readonly TextBlock _liveDate;
        private readonly TextBlock _monthTitle;
        private readonly Grid _daysGrid;
        private readonly TextBlock[] _worldClockValues = new TextBlock[WorldZones.Length];
        private readonly DispatcherTimer _secTimer;
        private DateTime _displayMonth;
        private int _lastMinuteKey = -1;
        private int _lastDayKey = -1;

        public ClockCalendarFlyout(FocusTimerEngine focus, IOsdBus osd)
        {
            _focus = focus;
            _osd = osd;
            _displayMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);

            var root = new StackPanel { Width = 280 };

            // 1. Live Digital Clock Header
            _liveTime = new TextBlock
            {
                FontSize = 24,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(2, 0, 2, 0)
            };
            _liveTime.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
            _liveTime.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            Typography.SetNumeralAlignment(_liveTime, FontNumeralAlignment.Tabular);

            _liveDate = new TextBlock
            {
                FontSize = 12,
                Margin = new Thickness(2, 2, 2, 2)
            };
            _liveDate.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

            root.Children.Add(_liveTime);
            root.Children.Add(_liveDate);
            root.Children.Add(CoveUiChrome.MakeHairlineDivider(verticalMargin: 10));

            // 2. Month Navigation Bar
            var navRow = new Grid { Margin = new Thickness(2, 0, 2, 8) };
            navRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            navRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            _monthTitle = new TextBlock
            {
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            _monthTitle.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
            _monthTitle.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

            var navBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            navBtns.Children.Add(MakeNavBtn(CoveIcons.ChevronLeft, "Previous month", () => { _displayMonth = _displayMonth.AddMonths(-1); RenderCalendar(); }));

            var todayBtn = new Button { Content = "Today", FontSize = 11, Padding = new Thickness(8, 0, 8, 0), Margin = new Thickness(2, 0, 2, 0) };
            todayBtn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
            todayBtn.Click += (_, _) => { _displayMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1); RenderCalendar(); };
            navBtns.Children.Add(todayBtn);

            navBtns.Children.Add(MakeNavBtn(CoveIcons.ChevronRight, "Next month", () => { _displayMonth = _displayMonth.AddMonths(1); RenderCalendar(); }));
            Grid.SetColumn(navBtns, 1);
            navRow.Children.Add(_monthTitle);
            navRow.Children.Add(navBtns);
            root.Children.Add(navRow);

            // 3. Weekday Headers (Mo..Su)
            var dowGrid = new Grid { Margin = new Thickness(0, 0, 0, 4) };
            string[] dows = ["Mo", "Tu", "We", "Th", "Fr", "Sa", "Su"];
            for (int c = 0; c < 7; c++)
            {
                dowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var tb = new TextBlock
                {
                    Text = dows[c],
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center
                };
                tb.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
                Grid.SetColumn(tb, c);
                dowGrid.Children.Add(tb);
            }
            root.Children.Add(dowGrid);

            // 28px rows give 26x26 today circles clean 1px breathing room (zero clipping!)
            _daysGrid = new Grid();
            for (int c = 0; c < 7; c++) _daysGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (int r = 0; r < 6; r++) _daysGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(28) });
            root.Children.Add(_daysGrid);

            root.Children.Add(CoveUiChrome.MakeHairlineDivider(verticalMargin: 10));

            // 4. Quick Timer Strip
            root.Children.Add(CoveUiChrome.MakeSectionLabel("Quick Timer", new Thickness(2, 0, 2, 6)));

            var timerRow = new Grid();
            int[] mins = [5, 15, 25, 50];
            for (int i = 0; i < mins.Length; i++)
            {
                if (i > 0) timerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
                timerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                int m = mins[i];
                var b = new Button
                {
                    Content = $"{m}m",
                    FontSize = 11.5,
                    FontWeight = FontWeights.Medium,
                    Padding = new Thickness(4, 6, 4, 6),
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

            root.Children.Add(CoveUiChrome.MakeHairlineDivider(verticalMargin: 10));

            // 5. Persistent World Clock Strip (updated in-place — zero per-second visual rebuilds!)
            var worldGrid = new Grid();
            for (int i = 0; i < WorldZones.Length; i++)
            {
                worldGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var cell = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
                var cName = new TextBlock { Text = WorldZones[i].City, FontSize = 10, HorizontalAlignment = HorizontalAlignment.Center };
                cName.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
                var cTime = new TextBlock { Text = "--:--", FontSize = 12, FontWeight = FontWeights.Medium, Margin = new Thickness(0, 2, 0, 0), HorizontalAlignment = HorizontalAlignment.Center };
                cTime.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
                Typography.SetNumeralAlignment(cTime, FontNumeralAlignment.Tabular);
                _worldClockValues[i] = cTime;

                cell.Children.Add(cName);
                cell.Children.Add(cTime);
                Grid.SetColumn(cell, i);
                worldGrid.Children.Add(cell);
            }
            root.Children.Add(worldGrid);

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

            int dayKey = (now.Year * 400) + now.DayOfYear;
            if (dayKey != _lastDayKey)
            {
                _lastDayKey = dayKey;
                _liveDate.Text = now.ToString("dddd, MMMM d, yyyy");
            }

            int minuteKey = (dayKey * 1440) + (now.Hour * 60) + now.Minute;
            if (minuteKey != _lastMinuteKey)
            {
                _lastMinuteKey = minuteKey;
                var utcNow = DateTime.UtcNow;
                for (int i = 0; i < WorldZones.Length; i++)
                {
                    var tz = WorldZones[i].Zone;
                    _worldClockValues[i].Text = tz is not null
                        ? TimeZoneInfo.ConvertTimeFromUtc(utcNow, tz).ToString("HH:mm")
                        : "--:--";
                }
            }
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
                    DateTime cellDate = cursor;
                    bool inMonth = cellDate.Month == _displayMonth.Month;
                    bool isToday = cellDate.Date == today;

                    var tb = new TextBlock
                    {
                        Text = cellDate.Day.ToString(),
                        FontSize = 11.5,
                        FontWeight = isToday ? FontWeights.SemiBold : FontWeights.Normal,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);

                    // WCAG-safe contrast ink on AccentBrush (never white-on-white in Monochrome!)
                    tb.SetResourceReference(TextBlock.ForegroundProperty,
                        isToday ? "AccentForegroundBrush" : inMonth ? "TextPrimaryBrush" : "TextMutedBrush");

                    var cell = new Border
                    {
                        Width = 26,
                        Height = 26,
                        CornerRadius = new CornerRadius(13),
                        Opacity = inMonth ? 1.0 : 0.40,
                        Background = Brushes.Transparent,
                        Cursor = Cursors.Hand,
                        ToolTip = $"{cellDate:ddd, MMM d, yyyy} · Click to copy",
                        Child = tb
                    };
                    if (isToday)
                    {
                        cell.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
                    }
                    else
                    {
                        cell.MouseEnter += (_, _) => cell.SetResourceReference(Border.BackgroundProperty, "HoverPillFill");
                        cell.MouseLeave += (_, _) => cell.Background = Brushes.Transparent;
                    }

                    cell.MouseLeftButtonUp += (_, e) =>
                    {
                        e.Handled = true;
                        string iso = cellDate.ToString("yyyy-MM-dd");
                        try { WpfClipboard.SetText(iso); } catch { }
                        _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE8C8", $"Copied {iso}", DurationMs: 1000));
                    };

                    Grid.SetRow(cell, r);
                    Grid.SetColumn(cell, c);
                    _daysGrid.Children.Add(cell);
                    cursor = cursor.AddDays(1);
                }
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            _secTimer.Stop();
            base.OnClosed(e);
        }

        private static Button MakeNavBtn(string iconPath, string tooltip, Action onClick)
        {
            var b = new Button
            {
                Content = CoveIcons.Create(iconPath, 12, "TextSecondaryBrush"),
                Width = 24,
                Height = 24,
                Padding = new Thickness(0),
                ToolTip = tooltip
            };
            b.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
            b.Click += (_, _) => onClick();
            return b;
        }
    }
}
