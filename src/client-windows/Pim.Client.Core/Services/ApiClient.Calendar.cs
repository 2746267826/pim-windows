using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Pim.Client.Core.Contract;

namespace Pim.Client.Core.Services;

public enum TaskUpdateFields
{
    All,
    Completion,
}

public partial class ApiClient
{
    /// <summary><c>GET /api/v1/calendar/calendars</c>。</summary>
    public Task<CalendarResponseListApiResponse?> GetCalendarsAsync(
        string? kind = null,
        CancellationToken ct = default)
        => SendAsync<CalendarResponseListApiResponse>(
            ContractOperation.GetCalendars,
            null,
            null,
            ct,
            queryValues: [("kind", kind)]);

    /// <summary><c>GET /api/v1/calendar/events</c>。</summary>
    public Task<EventResponsePagedResultApiResponse?> GetCalendarEventsAsync(
        DateTimeOffset? start = null,
        DateTimeOffset? end = null,
        string? search = null,
        Guid? calendarId = null,
        int page = 1,
        int pageSize = 50,
        CancellationToken ct = default)
    {
        if (page < 1)
            throw new ArgumentOutOfRangeException(nameof(page));
        if (pageSize is < 1 or > 200)
            throw new ArgumentOutOfRangeException(nameof(pageSize));

        return SendAsync<EventResponsePagedResultApiResponse>(
            ContractOperation.GetCalendarEvents,
            null,
            null,
            ct,
            queryValues:
            [
                ("start", FormatQueryDateTime(start)),
                ("end", FormatQueryDateTime(end)),
                ("search", search),
                ("calendarId", calendarId?.ToString("D")),
                ("page", page.ToString(CultureInfo.InvariantCulture)),
                ("pageSize", pageSize.ToString(CultureInfo.InvariantCulture)),
            ]);
    }

    /// <summary><c>POST /api/v1/calendar/events</c>。</summary>
    public Task<EventResponseApiResponse?> CreateCalendarEventAsync(
        CreateEventRequest request,
        Guid? clientOperationId = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var queryValues = clientOperationId is null
            ? null
            : new (string Name, string? Value)[]
            {
                ("clientOperationId", RequireGuid(
                    clientOperationId.Value,
                    nameof(clientOperationId)).ToString("D")),
            };
        return SendAsync<EventResponseApiResponse>(
            ContractOperation.CreateCalendarEvent,
            null,
            request,
            ct,
            queryValues: queryValues);
    }

    /// <summary><c>GET /api/v1/calendar/task-books</c>。</summary>
    public Task<TaskBookDtoIReadOnlyListApiResponse?> GetTaskBooksAsync(
        CancellationToken ct = default)
        => SendAsync<TaskBookDtoIReadOnlyListApiResponse>(
            ContractOperation.GetTaskBooks,
            null,
            null,
            ct);

    /// <summary><c>GET /api/v1/calendar/tasks</c>。</summary>
    public Task<TaskResponsePagedResultApiResponse?> GetTasksAsync(
        bool? inbox = null,
        string? search = null,
        Guid? calendarId = null,
        string? status = null,
        int? priority = null,
        DateTimeOffset? plannedFrom = null,
        DateTimeOffset? plannedTo = null,
        DateTimeOffset? dueFrom = null,
        DateTimeOffset? dueTo = null,
        int page = 1,
        int pageSize = 100,
        IReadOnlyList<string?>? statuses = null,
        CancellationToken ct = default)
    {
        if (page < 1)
            throw new ArgumentOutOfRangeException(nameof(page));
        if (pageSize is < 1 or > 200)
            throw new ArgumentOutOfRangeException(nameof(pageSize));

        var statusValues = TaskStatusQuery.Normalize(status, statuses)
            .Select(status => (Name: "status", Value: (string?)status))
            .ToArray();

        return SendAsync<TaskResponsePagedResultApiResponse>(
            ContractOperation.GetTasks,
            null,
            null,
            ct,
            queryValues:
            [
                ("inbox", inbox?.ToString().ToLowerInvariant()),
                ("search", search),
                ("calendarId", calendarId?.ToString("D")),
                .. statusValues,
                ("priority", priority?.ToString(CultureInfo.InvariantCulture)),
                ("plannedFrom", FormatQueryDateTime(plannedFrom)),
                ("plannedTo", FormatQueryDateTime(plannedTo)),
                ("dueFrom", FormatQueryDateTime(dueFrom)),
                ("dueTo", FormatQueryDateTime(dueTo)),
                ("page", page.ToString(CultureInfo.InvariantCulture)),
                ("pageSize", pageSize.ToString(CultureInfo.InvariantCulture)),
            ]);
    }

    /// <summary><c>POST /api/v1/calendar/tasks</c>。</summary>
    public Task<TaskResponseApiResponse?> CreateTaskAsync(
        CreateTaskRequest request,
        CancellationToken ct = default)
        => SendJsonAsync<TaskResponseApiResponse>(
            ContractOperation.CreateTask,
            request ?? throw new ArgumentNullException(nameof(request)),
            ct);

    /// <summary><c>PUT /api/v1/calendar/tasks/{id}</c>。</summary>
    public Task<TaskResponseApiResponse?> UpdateTaskAsync(
        Guid id,
        UpdateTaskRequest request,
        CancellationToken ct = default,
        TaskUpdateFields fields = TaskUpdateFields.All)
    {
        ArgumentNullException.ThrowIfNull(request);
        // The server merges by field presence. Ordinary edits can explicitly clear nullable fields.
        return SendAsync<TaskResponseApiResponse>(
            ContractOperation.UpdateTask,
            [("id", RequireGuid(id, nameof(id)).ToString("D"))],
            fields switch
            {
                TaskUpdateFields.All => request,
                TaskUpdateFields.Completion => new { request.Status, request.PercentComplete },
                _ => throw new ArgumentOutOfRangeException(nameof(fields)),
            },
            ct);
    }
}
