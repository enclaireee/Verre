using System.Text.Json;
using Cove.Core.Config;
using Cove.Core.Contracts;

namespace Cove.Core.Calendar;

/// <summary>
/// Atomic JSON store for local calendar events + local to-dos plus optional read-only .ics feed subscriptions.
/// Zero network traffic unless the user explicitly adds an https:// .ics URL in settings.
/// </summary>
public sealed class CalendarAndTodoStore : ICalendarAndTodoService
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(10) };

    private readonly ISettingsStore _settingsStore;
    private readonly string _eventsPath;
    private readonly string _todosPath;
    private readonly object _sync = new();
    private readonly List<CalendarEventItem> _localEvents = new();
    private readonly List<CalendarEventItem> _icsEvents = new();
    private readonly List<TodoItem> _todos = new();
    private readonly Timer _icsRefreshTimer;
    private bool _disposed;

    public event EventHandler? Changed;

    public CalendarAndTodoStore(ISettingsStore settingsStore, string? customDataDir = null)
    {
        _settingsStore = settingsStore;
        string dir = customDataDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Cove");
        Directory.CreateDirectory(dir);
        _eventsPath = Path.Combine(dir, "events.json");
        _todosPath = Path.Combine(dir, "todos.json");

        LoadFromDisk();

        // Only triggers network/file fetches if user configured Calendar.IcsSources
        _icsRefreshTimer = new Timer(_ => _ = RefreshIcsSourcesAsync(), null, TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(15));
        _settingsStore.SettingsChanged += OnSettingsChanged;
    }

    private void OnSettingsChanged(object? sender, ShellSettings e)
    {
        if (!_disposed && e.Calendar.IcsSources.Count > 0)
            _ = RefreshIcsSourcesAsync();
    }

    public IReadOnlyList<CalendarEventItem> GetEventsInRange(DateTime startDateLocal, DateTime endDateLocal)
    {
        lock (_sync)
        {
            var list = new List<CalendarEventItem>();
            foreach (var ev in _localEvents)
            {
                if (ev.EndLocal.DateTime >= startDateLocal && ev.StartLocal.DateTime <= endDateLocal)
                    list.Add(ev);
            }
            foreach (var ev in _icsEvents)
            {
                if (ev.EndLocal.DateTime >= startDateLocal && ev.StartLocal.DateTime <= endDateLocal)
                    list.Add(ev);
            }
            list.Sort(static (a, b) => a.StartLocal.CompareTo(b.StartLocal));
            return list;
        }
    }

    public CalendarEventItem? GetNextUpcomingEvent(DateTimeOffset nowLocal, TimeSpan lookahead)
    {
        var horizon = nowLocal.Add(lookahead);
        CalendarEventItem? best = null;
        lock (_sync)
        {
            void Check(List<CalendarEventItem> src)
            {
                for (int i = 0; i < src.Count; i++)
                {
                    var ev = src[i];
                    if (ev.IsAllDay) continue;
                    // Upcoming within lookahead OR just started within last 5 minutes
                    if (ev.StartLocal >= nowLocal.AddMinutes(-5) && ev.StartLocal <= horizon)
                    {
                        if (best is null || ev.StartLocal < best.StartLocal)
                            best = ev;
                    }
                }
            }
            Check(_localEvents);
            Check(_icsEvents);
        }
        return best;
    }

    public CalendarEventItem? AddQuickEvent(string naturalLanguageInput, DateTimeOffset? nowLocal = null)
    {
        var parsed = QuickAddParser.TryParse(naturalLanguageInput, nowLocal ?? DateTimeOffset.Now);
        if (parsed is null)
            return null;

        lock (_sync)
        {
            _localEvents.Add(parsed);
            SaveAtomic(_eventsPath, _localEvents);
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return parsed;
    }

    public void DeleteLocalEvent(string eventId)
    {
        bool removed;
        lock (_sync)
        {
            removed = _localEvents.RemoveAll(e => string.Equals(e.Id, eventId, StringComparison.Ordinal)) > 0;
            if (removed)
                SaveAtomic(_eventsPath, _localEvents);
        }
        if (removed)
            Changed?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyList<TodoItem> GetTodos()
    {
        lock (_sync)
        {
            return _todos
                .OrderBy(t => t.IsCompleted)
                .ThenByDescending(t => t.CreatedAtUtc)
                .ToList();
        }
    }

    public TodoItem? AddTodo(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return null;

        var item = new TodoItem(
            Id: Guid.NewGuid().ToString("N")[..12],
            Title: title.Trim(),
            IsCompleted: false,
            CreatedAtUtc: DateTimeOffset.UtcNow);

        lock (_sync)
        {
            _todos.Insert(0, item);
            SaveAtomic(_todosPath, _todos);
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return item;
    }

    public void ToggleTodo(string todoId)
    {
        bool changed = false;
        lock (_sync)
        {
            int idx = _todos.FindIndex(t => string.Equals(t.Id, todoId, StringComparison.Ordinal));
            if (idx >= 0)
            {
                _todos[idx] = _todos[idx] with { IsCompleted = !_todos[idx].IsCompleted };
                SaveAtomic(_todosPath, _todos);
                changed = true;
            }
        }
        if (changed)
            Changed?.Invoke(this, EventArgs.Empty);
    }

    public void DeleteTodo(string todoId)
    {
        bool removed;
        lock (_sync)
        {
            removed = _todos.RemoveAll(t => string.Equals(t.Id, todoId, StringComparison.Ordinal)) > 0;
            if (removed)
                SaveAtomic(_todosPath, _todos);
        }
        if (removed)
            Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task RefreshIcsSourcesAsync(CancellationToken ct = default)
    {
        if (_disposed) return;
        var sources = _settingsStore.Current.Calendar.IcsSources;
        if (sources.Count == 0)
        {
            bool hadAny;
            lock (_sync)
            {
                hadAny = _icsEvents.Count > 0;
                _icsEvents.Clear();
            }
            if (hadAny) Changed?.Invoke(this, EventArgs.Empty);
            return;
        }

        var winStart = DateTime.Today.AddDays(-7);
        var winEnd = DateTime.Today.AddDays(60);
        var fetched = new List<CalendarEventItem>();

        foreach (string rawSource in sources)
        {
            if (ct.IsCancellationRequested || string.IsNullOrWhiteSpace(rawSource))
                continue;

            string src = rawSource.Trim();
            try
            {
                string? content = null;
                string label = "Calendar";
                if (src.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                    src.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, src);
                    req.Headers.UserAgent.ParseAdd("CoveShell/2.3");
                    using var resp = await SharedHttp.SendAsync(req, ct).ConfigureAwait(false);
                    if (resp.IsSuccessStatusCode)
                        content = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    if (Uri.TryCreate(src, UriKind.Absolute, out var uri))
                        label = uri.Host;
                }
                else if (File.Exists(src))
                {
                    content = await File.ReadAllTextAsync(src, ct).ConfigureAwait(false);
                    label = Path.GetFileNameWithoutExtension(src);
                }

                if (!string.IsNullOrWhiteSpace(content))
                    fetched.AddRange(IcsCalendarParser.Parse(content, label, winStart, winEnd));
            }
            catch
            {
                // One unreachable .ics feed never breaks the shell or other feeds.
            }
        }

        lock (_sync)
        {
            _icsEvents.Clear();
            _icsEvents.AddRange(fetched);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void LoadFromDisk()
    {
        lock (_sync)
        {
            TryLoadList(_eventsPath, _localEvents);
            TryLoadList(_todosPath, _todos);
        }
    }

    private static void TryLoadList<T>(string path, List<T> target)
    {
        try
        {
            if (!File.Exists(path)) return;
            var loaded = JsonSerializer.Deserialize<List<T>>(File.ReadAllText(path), JsonOpts);
            if (loaded is not null)
            {
                target.Clear();
                target.AddRange(loaded);
            }
        }
        catch { }
    }

    private static void SaveAtomic<T>(string path, List<T> items)
    {
        try
        {
            string tmp = $"{path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(items, JsonOpts));
            File.Move(tmp, path, overwrite: true);
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _settingsStore.SettingsChanged -= OnSettingsChanged;
        _icsRefreshTimer.Dispose();
    }
}
