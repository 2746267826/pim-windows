using Pim.Client.Core.Contract;

namespace Pim.Client.Core.Services;

public sealed record CalendarAgenda(
    IReadOnlyList<CalendarResponse> Calendars,
    EventResponsePagedResult Events);

public sealed record TaskWorkspace(
    IReadOnlyList<TaskBookDto> TaskBooks,
    TaskResponsePagedResult Tasks);

public sealed class TaskCompletionResultUnknownException(
    Exception updateError,
    Exception readbackError)
    : Exception(
        "任务完成请求的结果暂时无法确认。请刷新任务列表后核对状态。",
        new AggregateException(updateError, readbackError));

/// <summary>Typed native calendar and task operations backed by the frozen contract.</summary>
public sealed class CalendarTaskService(ApiClient api)
{
    private readonly ApiClient _api = api ?? throw new ArgumentNullException(nameof(api));

    public async Task<CalendarAgenda> GetAgendaAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        string? search = null,
        Guid? calendarId = null,
        CancellationToken cancellationToken = default)
    {
        if (to <= from)
            throw new ArgumentException("日程结束时间必须晚于开始时间。", nameof(to));

        using var scope = _api.BeginOperationScope();
        var calendarsResponse = await _api.GetCalendarsAsync(
            ct: cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("服务器没有返回日历列表。");
        var calendars = RequireResponse(
            calendarsResponse.Code,
            calendarsResponse.Message,
            calendarsResponse.Data) ?? [];

        var eventsResponse = await _api.GetCalendarEventsAsync(
            from,
            to,
            search,
            calendarId,
            pageSize: 200,
            ct: cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("服务器没有返回日程。");
        var events = RequireResponse(
            eventsResponse.Code,
            eventsResponse.Message,
            eventsResponse.Data);
        return new CalendarAgenda(calendars, events);
    }

    public async Task<TaskWorkspace> GetTaskWorkspaceAsync(
        string? search = null,
        string? status = null,
        Guid? calendarId = null,
        IReadOnlyList<string?>? statuses = null,
        DateTimeOffset? dueFrom = null,
        DateTimeOffset? dueTo = null,
        CancellationToken cancellationToken = default,
        bool loadAllPages = false)
    {
        using var scope = _api.BeginOperationScope();
        var booksResponse = await _api.GetTaskBooksAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("服务器没有返回任务本。");
        var books = RequireResponse(
            booksResponse.Code,
            booksResponse.Message,
            booksResponse.Data) ?? [];

        var tasks = await GetTaskPagesAsync(
            search,
            status,
            calendarId,
            statuses,
            dueFrom,
            dueTo,
            loadAllPages,
            cancellationToken).ConfigureAwait(false);
        return new TaskWorkspace(books, tasks);
    }

    public async Task<TaskResponse?> GetTaskByIdAsync(
        Guid taskId,
        CancellationToken cancellationToken = default)
    {
        if (taskId == Guid.Empty)
            throw new ArgumentException("任务标识不能为空。", nameof(taskId));

        using var scope = _api.BeginOperationScope();
        for (var page = 1; ; page++)
        {
            var response = await _api.GetTasksAsync(
                page: page,
                pageSize: 200,
                ct: cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidDataException("服务器没有返回任务。");
            var result = RequireResponse(response.Code, response.Message, response.Data);
            var task = result.Items.FirstOrDefault(item =>
                string.Equals(item.Id, taskId.ToString("D"), StringComparison.OrdinalIgnoreCase));
            if (task is not null || page >= result.TotalPages)
                return task;
        }
    }

    public async Task<EventResponse> CreateEventAsync(
        Guid calendarId,
        string title,
        DateTimeOffset start,
        DateTimeOffset end,
        bool isAllDay,
        string? location,
        string? description,
        Guid? clientOperationId = null,
        CancellationToken cancellationToken = default)
    {
        if (calendarId == Guid.Empty)
            throw new ArgumentException("请选择日历。", nameof(calendarId));
        var cleanTitle = RequireTitle(title, "日程标题");
        if (end <= start)
            throw new ArgumentException("日程结束时间必须晚于开始时间。", nameof(end));
        if (clientOperationId == Guid.Empty)
            throw new ArgumentException("日程幂等键不能为空。", nameof(clientOperationId));

        var operationId = clientOperationId ?? Guid.NewGuid();
        var response = await _api.CreateCalendarEventAsync(
            new CreateEventRequest
            {
                CalendarId = calendarId.ToString("D"),
                Description = CleanOptional(description),
                DtEnd = end,
                DtStart = start,
                IsAllDay = isAllDay,
                Location = CleanOptional(location),
                Title = cleanTitle,
            },
            operationId,
            cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("服务器没有返回新日程。");
        var created = RequireResponse(response.Code, response.Message, response.Data);
        if (!string.Equals(created.CalendarId, calendarId.ToString("D"), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("服务器返回的新日程不属于所选举日历。");
        }
        if (created.ClientOperationId is { Length: > 0 } returnedOperationId
            && !string.Equals(
                returnedOperationId,
                operationId.ToString("D"),
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("服务器返回的新日程幂等键与请求不一致。");
        }

        return created;
    }

    public async Task<TaskResponse> CreateTaskAsync(
        string title,
        int priority,
        DateTimeOffset? due,
        Guid? calendarId,
        Guid? taskBookId,
        CancellationToken cancellationToken = default)
    {
        var cleanTitle = RequireTitle(title, "任务标题");
        if (priority is < 1 or > 9)
            throw new ArgumentOutOfRangeException(nameof(priority), "优先级必须在 1 到 9 之间。");

        var response = await _api.CreateTaskAsync(
            new CreateTaskRequest
            {
                CalendarId = calendarId?.ToString("D"),
                Due = due,
                Priority = priority,
                TaskBookId = taskBookId?.ToString("D"),
                Title = cleanTitle,
            },
            cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("服务器没有返回新任务。");
        return RequireResponse(response.Code, response.Message, response.Data);
    }

    public async Task<TaskResponse> SetTaskCompletedAsync(
        Guid taskId,
        CancellationToken cancellationToken = default)
    {
        if (taskId == Guid.Empty)
            throw new ArgumentException("任务标识不能为空。", nameof(taskId));
        var response = await _api.UpdateTaskAsync(
            taskId,
            new UpdateTaskRequest
            {
                PercentComplete = 100,
                Status = UpdateTaskRequestStatus.COMPLETED,
            },
            cancellationToken,
            fields: TaskUpdateFields.Completion).ConfigureAwait(false)
            ?? throw new InvalidDataException("服务器没有返回更新后的任务。");
        var task = RequireResponse(response.Code, response.Message, response.Data);
        if (!string.Equals(task.Id, taskId.ToString("D"), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("服务器返回的任务与所选任务不一致。");
        }

        return task;
    }

    public async Task<TaskResponse> SetTaskCompletedWithReadbackAsync(
        Guid taskId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await SetTaskCompletedAsync(taskId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception updateError) when (IsUnknownCompletionResult(updateError, cancellationToken))
        {
            TaskResponse? current;
            try
            {
                current = await GetTaskByIdAsync(taskId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception readbackError) when (readbackError is not OperationCanceledException)
            {
                throw new TaskCompletionResultUnknownException(updateError, readbackError);
            }

            if (current is not null
                && string.Equals(current.Status, "COMPLETED", StringComparison.Ordinal)
                && current.PercentComplete == 100)
            {
                return current;
            }

            if (current is null
                || string.Equals(current.Status, "COMPLETED", StringComparison.Ordinal))
            {
                throw new TaskCompletionResultUnknownException(
                    updateError,
                    new InvalidDataException("回读没有确认任务状态与完成度均已更新。"));
            }

            throw;
        }
    }

    private async Task<TaskResponsePagedResult> GetTaskPagesAsync(
        string? search,
        string? status,
        Guid? calendarId,
        IReadOnlyList<string?>? statuses,
        DateTimeOffset? dueFrom,
        DateTimeOffset? dueTo,
        bool loadAllPages,
        CancellationToken cancellationToken)
    {
        var firstPage = await GetTaskPageAsync(
            search, status, calendarId, statuses, dueFrom, dueTo, 1, cancellationToken)
            .ConfigureAwait(false);
        if (!loadAllPages || firstPage.TotalPages <= 1)
            return firstPage;

        var items = new List<TaskResponse>(firstPage.Items);
        for (var page = 2; page <= firstPage.TotalPages; page++)
        {
            var result = await GetTaskPageAsync(
                search, status, calendarId, statuses, dueFrom, dueTo, page, cancellationToken)
                .ConfigureAwait(false);
            items.AddRange(result.Items);
        }

        return new TaskResponsePagedResult
        {
            Items = items,
            Page = 1,
            PageSize = items.Count == 0 ? firstPage.PageSize : items.Count,
            TotalCount = firstPage.TotalCount,
            TotalPages = 1,
        };
    }

    private async Task<TaskResponsePagedResult> GetTaskPageAsync(
        string? search,
        string? status,
        Guid? calendarId,
        IReadOnlyList<string?>? statuses,
        DateTimeOffset? dueFrom,
        DateTimeOffset? dueTo,
        int page,
        CancellationToken cancellationToken)
    {
        var response = await _api.GetTasksAsync(
            search: search,
            calendarId: calendarId,
            status: status,
            statuses: statuses,
            dueFrom: dueFrom,
            dueTo: dueTo,
            page: page,
            pageSize: 200,
            ct: cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("服务器没有返回任务。");
        return RequireResponse(response.Code, response.Message, response.Data);
    }

    private static bool IsUnknownCompletionResult(Exception error, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return false;

        return error switch
        {
            TaskCanceledException => true,
            HttpRequestException { StatusCode: null } => true,
            HttpRequestException { StatusCode: { } statusCode } =>
                statusCode == System.Net.HttpStatusCode.RequestTimeout || (int)statusCode >= 500,
            _ => false,
        };
    }

    private static T RequireResponse<T>(int code, string message, T? data)
        where T : class
    {
        if (code != 0)
        {
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(message) ? "服务器操作失败。" : message);
        }

        return data ?? throw new InvalidDataException("服务器响应没有数据。");
    }

    private static string RequireTitle(string title, string field)
    {
        var clean = title.Trim();
        if (clean.Length == 0)
            throw new ArgumentException($"{field}不能为空。", nameof(title));
        if (clean.Length > 255)
            throw new ArgumentException($"{field}不能超过 255 个字符。", nameof(title));
        return clean;
    }

    private static string? CleanOptional(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
