namespace Cove.Core.Contracts;

public sealed record CalendarEventItem(
    string Id,
    string Title,
    DateTimeOffset StartLocal,
    DateTimeOffset EndLocal,
    bool IsAllDay,
    string SourceLabel,
    bool IsLocal);

public sealed record TodoItem(
    string Id,
    string Title,
    bool IsCompleted,
    DateTimeOffset CreatedAtUtc);

/// <summary>
/// Local calendar events, external read-only .ics subscriptions, natural-language Quick-Add,
/// and local to-do list shared by the Clock/Calendar flyout and Center Cove next-event glance.
/// </summary>
public interface ICalendarAndTodoService : IDisposable
{
    event EventHandler? Changed;

    IReadOnlyList<CalendarEventItem> GetEventsInRange(DateTime startDateLocal, DateTime endDateLocal);
    CalendarEventItem? GetNextUpcomingEvent(DateTimeOffset nowLocal, TimeSpan lookahead);
    CalendarEventItem? AddQuickEvent(string naturalLanguageInput, DateTimeOffset? nowLocal = null);
    void DeleteLocalEvent(string eventId);

    IReadOnlyList<TodoItem> GetTodos();
    TodoItem? AddTodo(string title);
    void ToggleTodo(string todoId);
    void DeleteTodo(string todoId);

    Task RefreshIcsSourcesAsync(CancellationToken ct = default);
}
