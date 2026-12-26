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
    private readonly ICalendarAndTodoService _calendar;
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

    public ClockCalendarWidget(
        ISettingsStore settingsStore,
        FocusTimerEngine focusTimer,
        ICalendarAndTodoService calendar,
        IOsdBus osd)
    {
        _settingsStore = settingsStore;
        _focusTimer = focusTimer;
        _calendar = calendar;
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
        var flyout = new ClockCalendarFlyout(_focusTimer, _calendar, _osd);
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
        private readonly ICalendarAndTodoService _calendar;
        private readonly IOsdBus _osd;

        private readonly TextBlock _liveTime;
        private readonly TextBlock _liveDate;
        private readonly TextBlock _monthTitle;
        private readonly Grid _daysGrid;
        private readonly Border _agendaTabBtn;
        private readonly Border _todosTabBtn;
        private readonly TextBox _quickInputBox;
        private readonly TextBlock _quickPlaceholder;
        private readonly StackPanel _itemsList;
        private readonly TextBlock[] _worldClockValues = new TextBlock[WorldZones.Length];
        private readonly DispatcherTimer _secTimer;
        private DateTime _displayMonth;
        private bool _showingTodos;
        private int _lastMinuteKey = -1;
        private int _lastDayKey = -1;

        public ClockCalendarFlyout(FocusTimerEngine focus, ICalendarAndTodoService calendar, IOsdBus osd)
        {
            _focus = focus;
            _calendar = calendar;
            _osd = osd;
            _displayMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);

            var root = new StackPanel { Width = 304 };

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

            // 3b. Agenda (ICS + Quick-Add) / Local To-Dos Segmented Section
            var tabHeader = new Grid { Margin = new Thickness(2, 0, 2, 6) };
            tabHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            tabHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var tabStrip = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            _agendaTabBtn = MakeSectionTab("Agenda", active: true, () => { _showingTodos = false; UpdateTabChrome(); RenderAgendaOrTodos(); });
            _todosTabBtn = MakeSectionTab("To-Dos", active: false, () => { _showingTodos = true; UpdateTabChrome(); RenderAgendaOrTodos(); });
            _todosTabBtn.Margin = new Thickness(4, 0, 0, 0);
            tabStrip.Children.Add(_agendaTabBtn);
            tabStrip.Children.Add(_todosTabBtn);
            tabHeader.Children.Add(tabStrip);
            root.Children.Add(tabHeader);

            // Quick-add input (natural-language event OR to-do task)
            var inputHost = new Grid();
            _quickPlaceholder = new TextBlock
            {
                Text = "Dentist at 3 pm tomorrow",
                FontSize = 11.5,
                Margin = new Thickness(9, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };
            _quickPlaceholder.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
            _quickPlaceholder.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

            _quickInputBox = new TextBox
            {
                FontSize = 11.5,
                Padding = new Thickness(8, 5, 8, 5),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                VerticalContentAlignment = VerticalAlignment.Center
            };
            _quickInputBox.SetResourceReference(TextBox.FontFamilyProperty, "FontPrimary");
            _quickInputBox.SetResourceReference(TextBox.ForegroundProperty, "TextPrimaryBrush");
            _quickInputBox.SetResourceReference(TextBox.CaretBrushProperty, "AccentBrush");
            _quickInputBox.TextChanged += (_, _) =>
                _quickPlaceholder.Visibility = string.IsNullOrEmpty(_quickInputBox.Text) ? Visibility.Visible : Visibility.Collapsed;
            _quickInputBox.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    e.Handled = true;
                    SubmitQuickInput();
                }
            };

            inputHost.Children.Add(_quickPlaceholder);
            inputHost.Children.Add(_quickInputBox);

            var inputBoxBorder = new Border
            {
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 0, 6),
                Child = inputHost
            };
            inputBoxBorder.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");
            inputBoxBorder.SetResourceReference(Border.BorderBrushProperty, "DividerBrush");
            root.Children.Add(inputBoxBorder);

            _itemsList = new StackPanel();
            var itemsScroll = new ScrollViewer
            {
                MaxHeight = 132,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = _itemsList
            };
            root.Children.Add(itemsScroll);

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
            _calendar.Changed += OnCalendarChanged;
            IsVisibleChanged += (_, _) =>
            {
                if (IsVisible) { RefreshTimeAndWorldClocks(); RenderCalendar(); RenderAgendaOrTodos(); _secTimer.Start(); }
                else _secTimer.Stop();
            };

            RefreshTimeAndWorldClocks();
            RenderCalendar();
            RenderAgendaOrTodos();
        }

        private void OnCalendarChanged(object? sender, EventArgs e) =>
            Dispatcher.BeginInvoke(() =>
            {
                if (IsVisible)
                {
                    RenderCalendar();
                    RenderAgendaOrTodos();
                }
            });

        private void SubmitQuickInput()
        {
            string raw = _quickInputBox.Text?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(raw)) return;

            if (_showingTodos)
            {
                if (_calendar.AddTodo(raw) is not null)
                    _quickInputBox.Clear();
            }
            else
            {
                var added = _calendar.AddQuickEvent(raw, DateTimeOffset.Now);
                if (added is not null)
                {
                    _quickInputBox.Clear();
                    _osd.Publish(new OsdNotification(
                        OsdKind.Toast,
                        "\uE787",
                        $"Added · {added.Title} ({added.StartLocal:ddd HH:mm})",
                        DurationMs: 1600));
                }
            }
        }

        private void UpdateTabChrome()
        {
            ApplyTabVisual(_agendaTabBtn, !_showingTodos);
            ApplyTabVisual(_todosTabBtn, _showingTodos);
            _quickPlaceholder.Text = _showingTodos ? "Add a to-do and press Enter…" : "Dentist at 3 pm tomorrow";
        }

        private static Border MakeSectionTab(string label, bool active, Action onClick)
        {
            var tb = new TextBlock
            {
                Text = label,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            tb.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");

            var b = new Border
            {
                Height = 22,
                Padding = new Thickness(8, 0, 8, 0),
                CornerRadius = new CornerRadius(5),
                Cursor = Cursors.Hand,
                Child = tb
            };
            ApplyTabVisual(b, active);
            b.MouseLeftButtonUp += (_, e) => { e.Handled = true; onClick(); };
            return b;
        }

        private static void ApplyTabVisual(Border tab, bool active)
        {
            tab.SetResourceReference(Border.BackgroundProperty, active ? "AccentSoftFill" : "SubtleControlFill");
            if (tab.Child is TextBlock tb)
                tb.SetResourceReference(TextBlock.ForegroundProperty, active ? "AccentBrush" : "TextSecondaryBrush");
        }

        private void RenderAgendaOrTodos()
        {
            _itemsList.Children.Clear();

            if (_showingTodos)
            {
                var todos = _calendar.GetTodos();
                if (todos.Count == 0)
                {
                    AddEmptyHint("No to-dos yet · Type above and press Enter");
                    return;
                }

                foreach (var todo in todos)
                {
                    var row = new Grid { Margin = new Thickness(2, 2, 2, 2) };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var checkBox = new Border
                    {
                        Width = 15,
                        Height = 15,
                        CornerRadius = new CornerRadius(4),
                        BorderThickness = new Thickness(1.2),
                        VerticalAlignment = VerticalAlignment.Center,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Cursor = Cursors.Hand,
                        Child = todo.IsCompleted ? CoveIcons.Create(CoveIcons.Check, 10, "AccentForegroundBrush", strokeThickness: 2.0) : null
                    };
                    checkBox.SetResourceReference(Border.BackgroundProperty, todo.IsCompleted ? "AccentBrush" : "SubtleControlFill");
                    checkBox.SetResourceReference(Border.BorderBrushProperty, todo.IsCompleted ? "AccentBrush" : "DividerBrush");
                    checkBox.MouseLeftButtonUp += (_, e) => { e.Handled = true; _calendar.ToggleTodo(todo.Id); };

                    var title = new TextBlock
                    {
                        Text = todo.Title,
                        FontSize = 11.5,
                        VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        TextDecorations = todo.IsCompleted ? TextDecorations.Strikethrough : null,
                        Opacity = todo.IsCompleted ? 0.52 : 1.0,
                        Cursor = Cursors.Hand
                    };
                    title.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
                    title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
                    title.MouseLeftButtonUp += (_, e) => { e.Handled = true; _calendar.ToggleTodo(todo.Id); };

                    var delBtn = MakeRowDeleteBtn(() => _calendar.DeleteTodo(todo.Id));

                    Grid.SetColumn(checkBox, 0);
                    Grid.SetColumn(title, 1);
                    Grid.SetColumn(delBtn, 2);
                    row.Children.Add(checkBox);
                    row.Children.Add(title);
                    row.Children.Add(delBtn);
                    _itemsList.Children.Add(row);
                }
                return;
            }

            var upcoming = _calendar.GetEventsInRange(DateTime.Today, DateTime.Today.AddDays(14));
            if (upcoming.Count == 0)
            {
                AddEmptyHint("No upcoming events · Try \"Standup at 10am tomorrow\"");
                return;
            }

            foreach (var ev in upcoming.Take(8))
            {
                var row = new Grid { Margin = new Thickness(2, 3, 2, 3) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(68) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                string when = ev.StartLocal.Date == DateTime.Today
                    ? (ev.IsAllDay ? "Today" : ev.StartLocal.ToString("HH:mm"))
                    : ev.StartLocal.Date == DateTime.Today.AddDays(1)
                        ? (ev.IsAllDay ? "Tmrw" : $"Tmrw {ev.StartLocal:HH:mm}")
                        : (ev.IsAllDay ? ev.StartLocal.ToString("MMM d") : ev.StartLocal.ToString("ddd HH:mm"));

                var timeLbl = new TextBlock
                {
                    Text = when,
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center
                };
                timeLbl.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
                timeLbl.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
                Typography.SetNumeralAlignment(timeLbl, FontNumeralAlignment.Tabular);

                var titleLbl = new TextBlock
                {
                    Text = ev.Title,
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                titleLbl.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
                titleLbl.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

                Grid.SetColumn(timeLbl, 0);
                Grid.SetColumn(titleLbl, 1);
                row.Children.Add(timeLbl);
                row.Children.Add(titleLbl);

                if (ev.IsLocal)
                {
                    var delBtn = MakeRowDeleteBtn(() => _calendar.DeleteLocalEvent(ev.Id));
                    Grid.SetColumn(delBtn, 2);
                    row.Children.Add(delBtn);
                }

                _itemsList.Children.Add(row);
            }
        }

        private void AddEmptyHint(string text)
        {
            var tb = new TextBlock
            {
                Text = text,
                FontSize = 11,
                Margin = new Thickness(4, 4, 4, 2)
            };
            tb.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
            tb.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            _itemsList.Children.Add(tb);
        }

        private static Border MakeRowDeleteBtn(Action onDelete)
        {
            var b = new Border
            {
                Width = 18,
                Height = 18,
                CornerRadius = new CornerRadius(4),
                Cursor = Cursors.Hand,
                Opacity = 0.55,
                ToolTip = "Remove",
                Child = CoveIcons.Create(CoveIcons.Close, 9, "TextSecondaryBrush", strokeThickness: 1.7)
            };
            b.MouseEnter += (_, _) => b.Opacity = 1.0;
            b.MouseLeave += (_, _) => b.Opacity = 0.55;
            b.MouseLeftButtonUp += (_, e) => { e.Handled = true; onDelete(); };
            return b;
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

            var monthEvents = _calendar.GetEventsInRange(cursor, cursor.AddDays(42));
            var eventDates = new HashSet<DateTime>();
            foreach (var ev in monthEvents)
                eventDates.Add(ev.StartLocal.Date);

            for (int r = 0; r < 6; r++)
            {
                for (int c = 0; c < 7; c++)
                {
                    DateTime cellDate = cursor;
                    bool inMonth = cellDate.Month == _displayMonth.Month;
                    bool isToday = cellDate.Date == today;
                    bool hasEvent = eventDates.Contains(cellDate.Date);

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

                    UIElement cellChild = tb;
                    if (hasEvent)
                    {
                        var dot = new System.Windows.Shapes.Ellipse
                        {
                            Width = 3.2,
                            Height = 3.2,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Bottom,
                            Margin = new Thickness(0, 0, 0, 1.5)
                        };
                        dot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, isToday ? "AccentForegroundBrush" : "AccentBrush");
                        var g = new Grid();
                        g.Children.Add(tb);
                        g.Children.Add(dot);
                        cellChild = g;
                    }

                    var cell = new Border
                    {
                        Width = 26,
                        Height = 26,
                        CornerRadius = new CornerRadius(13),
                        Opacity = inMonth ? 1.0 : 0.40,
                        Background = Brushes.Transparent,
                        Cursor = Cursors.Hand,
                        ToolTip = $"{cellDate:ddd, MMM d, yyyy} · Click to copy",
                        Child = cellChild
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
            _calendar.Changed -= OnCalendarChanged;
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
