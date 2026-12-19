using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;
using Xunit;

namespace Pim.Client.Tests;

public sealed class CalendarTaskServiceTests
{
    private const string CalendarId = "11111111-1111-1111-1111-111111111111";
    private const string TaskId = "33333333-3333-3333-3333-333333333333";
    private const string TaskBookId = "44444444-4444-4444-4444-444444444444";
    private const string SecondTaskId = "55555555-5555-5555-5555-555555555555";

    [Fact]
    public async Task AgendaAndTaskWorkspaceUseTypedContractReads()
    {
        var handler = new PlannerHandler();
        var api = new ApiClient(() => handler);
        api.SetAccessToken("synthetic-planner-token");
        var service = new CalendarTaskService(api);
        var from = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

        var agenda = await service.GetAgendaAsync(
            from,
            from.AddDays(7),
            search: "评审",
            calendarId: Guid.Parse(CalendarId));
        var workspace = await service.GetTaskWorkspaceAsync(
            search: "Windows",
            statuses: ["NEEDS-ACTION"],
            dueFrom: from,
            dueTo: from.AddDays(1));

        Assert.Single(agenda.Calendars);
        Assert.Single(agenda.Events.Items);
        Assert.Equal("设计评审", agenda.Events.Items[0].Title);
        Assert.Single(workspace.TaskBooks);
        Assert.Single(workspace.Tasks.Items);
        Assert.Equal("Windows 回归", workspace.Tasks.Items[0].Title);

        Assert.Equal(
            [
                "/api/v1/calendar/calendars",
                "/api/v1/calendar/events",
                "/api/v1/calendar/task-books",
                "/api/v1/calendar/tasks",
            ],
            handler.Calls.Select(call => call.Path));
        Assert.Contains("search=%E8%AF%84%E5%AE%A1", handler.Calls[1].Query, StringComparison.Ordinal);
        Assert.Contains("calendarId=" + CalendarId, handler.Calls[1].Query, StringComparison.Ordinal);
        Assert.Contains("status=NEEDS-ACTION", handler.Calls[3].Query, StringComparison.Ordinal);
        var decodedTaskQuery = Uri.UnescapeDataString(handler.Calls[3].Query);
        Assert.Contains(
            "dueFrom=2026-11-01T00:00:00.0000000+00:00",
            decodedTaskQuery,
            StringComparison.Ordinal);
        Assert.Contains(
            "dueTo=2026-11-02T00:00:00.0000000+00:00",
            decodedTaskQuery,
            StringComparison.Ordinal);
    }

    [Fact]
    public void TaskStatusQueryMatchesServerEmptyDuplicateInvalidAndConflictRules()
    {
        Assert.Empty(TaskStatusQuery.Normalize(null));
        Assert.Empty(TaskStatusQuery.Normalize(Array.Empty<string?>()));
        Assert.Empty(TaskStatusQuery.Normalize(new string?[] { null, "", "  " }));
        Assert.Equal(
            ["NEEDS-ACTION", "IN-PROCESS"],
            TaskStatusQuery.Normalize(
                new string?[] { "NEEDS-ACTION", "IN-PROCESS", "NEEDS-ACTION" }));
        Assert.Equal(
            ["COMPLETED"],
            TaskStatusQuery.Normalize("COMPLETED", null));
        Assert.Empty(TaskStatusQuery.Normalize("  ", null));

        foreach (var invalid in new[]
                 {
                     "needs-action",
                     " NEEDS-ACTION ",
                     "NEEDS-ACTION,IN-PROCESS",
                     "UNKNOWN",
                 })
        {
            Assert.Throws<ArgumentException>(
                () => TaskStatusQuery.Normalize(new string?[] { invalid }));
        }

        Assert.Throws<ArgumentException>(
            () => TaskStatusQuery.Normalize(new string?[] { "NEEDS-ACTION", "" }));
        Assert.Throws<ArgumentException>(
            () => TaskStatusQuery.Normalize(
                "NEEDS-ACTION",
                new string?[] { "IN-PROCESS" }));
        Assert.Throws<ArgumentException>(
            () => TaskStatusQuery.Normalize(
                "NEEDS-ACTION",
                Array.Empty<string?>()));
    }

    [Fact]
    public async Task TaskWorkspaceSendsRepeatedStatusesAndOmitsAnEmptyStatusFilter()
    {
        var handler = new PlannerHandler();
        var api = new ApiClient(() => handler);
        api.SetAccessToken("synthetic-planner-token");
        var service = new CalendarTaskService(api);

        await service.GetTaskWorkspaceAsync(
            statuses: ["NEEDS-ACTION", "IN-PROCESS", "NEEDS-ACTION"]);
        await service.GetTaskWorkspaceAsync(statuses: []);

        var taskQueries = handler.Calls
            .Where(call => call.Path == "/api/v1/calendar/tasks")
            .Select(call => call.Query)
            .ToArray();
        Assert.Equal(
            [
                "?status=NEEDS-ACTION&status=IN-PROCESS&page=1&pageSize=200",
                "?page=1&pageSize=200",
            ],
            taskQueries);
    }

    [Fact]
    public async Task TaskWorkspaceCanLoadEveryPageForTheTodayCollection()
    {
        var handler = new PlannerHandler(totalTaskPages: 2);
        var api = new ApiClient(() => handler);
        api.SetAccessToken("synthetic-planner-token");
        var service = new CalendarTaskService(api);

        var workspace = await service.GetTaskWorkspaceAsync(
            statuses: ["NEEDS-ACTION", "IN-PROCESS"],
            loadAllPages: true);

        Assert.Equal([TaskId, SecondTaskId], workspace.Tasks.Items.Select(task => task.Id));
        Assert.Equal(2, workspace.Tasks.TotalCount);
        Assert.Equal(
            [
                "?status=NEEDS-ACTION&status=IN-PROCESS&page=1&pageSize=200",
                "?status=NEEDS-ACTION&status=IN-PROCESS&page=2&pageSize=200",
            ],
            handler.Calls.Where(call => call.Path == "/api/v1/calendar/tasks").Select(call => call.Query));
    }

    [Fact]
    public async Task CreateActionsValidateIdentityAndSerializeWireStatuses()
    {
        var handler = new PlannerHandler();
        var api = new ApiClient(() => handler);
        api.SetAccessToken("synthetic-planner-token");
        var service = new CalendarTaskService(api);
        var start = new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.Zero);

        var createdEvent = await service.CreateEventAsync(
            Guid.Parse(CalendarId),
            "设计评审",
            start,
            start.AddHours(1),
            isAllDay: false,
            location: "会议室 A",
            description: "确认 Windows 原生日程。");
        var createdTask = await service.CreateTaskAsync(
            "Windows 回归",
            priority: 3,
            due: start.AddDays(1),
            calendarId: Guid.Parse(CalendarId),
            taskBookId: null);

        Assert.Equal(CalendarId, createdEvent.CalendarId);
        Assert.Equal(TaskId, createdTask.Id);

        var eventCall = Assert.Single(
            handler.Calls,
            call => call.Method == "POST" && call.Path == "/api/v1/calendar/events");
        var eventBody = Assert.Single(
            handler.Calls,
            call => call.Method == "POST" && call.Path == "/api/v1/calendar/events").Body!;
        using var eventDocument = JsonDocument.Parse(eventBody);
        Assert.Equal(CalendarId, eventDocument.RootElement.GetProperty("calendarId").GetString());
        Assert.Equal("设计评审", eventDocument.RootElement.GetProperty("title").GetString());
        var operationIdPair = Assert.Single(
            eventCall.Query.TrimStart('?').Split(
                '&',
                StringSplitOptions.RemoveEmptyEntries),
            pair => pair.StartsWith("clientOperationId=", StringComparison.Ordinal));
        Assert.True(Guid.TryParse(
            Uri.UnescapeDataString(operationIdPair["clientOperationId=".Length..]),
            out _));

        var taskBody = Assert.Single(
            handler.Calls,
            call => call.Method == "POST" && call.Path == "/api/v1/calendar/tasks").Body!;
        using var taskDocument = JsonDocument.Parse(taskBody);
        Assert.Equal(3, taskDocument.RootElement.GetProperty("priority").GetInt32());
        Assert.Equal(JsonValueKind.Null, taskDocument.RootElement.GetProperty("status").ValueKind);
    }

    [Fact]
    public async Task CompletingTaskSendsOnlyStatusAndProgressAndPreservesOtherFields()
    {
        var handler = new PlannerHandler();
        var api = new ApiClient(() => handler);
        api.SetAccessToken("synthetic-planner-token");
        var service = new CalendarTaskService(api);

        var completed = await service.SetTaskCompletedAsync(Guid.Parse(TaskId));

        var update = Assert.Single(handler.Calls);
        Assert.Equal("PUT", update.Method);
        Assert.Equal("/api/v1/calendar/tasks/" + TaskId, update.Path);
        using var updateDocument = JsonDocument.Parse(update.Body!);
        var body = updateDocument.RootElement;
        Assert.Equal(
            ["percentComplete", "status"],
            body.EnumerateObject().Select(field => field.Name).Order(StringComparer.Ordinal));
        Assert.Equal("COMPLETED", body.GetProperty("status").GetString());
        Assert.Equal(100, body.GetProperty("percentComplete").GetInt32());

        Assert.Equal(TaskId, completed.Id);
        Assert.Equal("COMPLETED", completed.Status);
        Assert.Equal(100, completed.PercentComplete);

        var reloaded = Assert.Single((await service.GetTaskWorkspaceAsync()).Tasks.Items);
        Assert.Equal(completed.Id, reloaded.Id);
        Assert.Equal(completed.Status, reloaded.Status);
        Assert.Equal(completed.PercentComplete, reloaded.PercentComplete);
        Assert.Equal("Windows 回归", reloaded.Title);
        Assert.Equal("保留已有说明", reloaded.Description);
        Assert.Equal(CalendarId, reloaded.CalendarId);
        Assert.Equal(TaskBookId, reloaded.TaskBookId);
        Assert.Equal(new DateTimeOffset(2026, 11, 2, 9, 0, 0, TimeSpan.Zero), reloaded.Due);
        Assert.Equal(3, reloaded.Priority);
    }

    [Fact]
    public async Task OrdinaryTaskEditCanCompleteAndExplicitlyClearFieldsTogether()
    {
        var handler = new PlannerHandler();
        var api = new ApiClient(() => handler);
        api.SetAccessToken("synthetic-planner-token");

        await api.UpdateTaskAsync(Guid.Parse(TaskId), new UpdateTaskRequest
        {
            Title = "修订任务",
            Priority = 6,
            Status = UpdateTaskRequestStatus.COMPLETED,
            PercentComplete = 100,
            Due = null,
            Description = null,
            TaskBookId = null,
        });

        using var document = JsonDocument.Parse(Assert.Single(handler.Calls).Body!);
        var body = document.RootElement;
        Assert.Equal("修订任务", body.GetProperty("title").GetString());
        Assert.Equal(6, body.GetProperty("priority").GetInt32());
        Assert.Equal("COMPLETED", body.GetProperty("status").GetString());
        Assert.Equal(100, body.GetProperty("percentComplete").GetInt32());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("due").ValueKind);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("description").ValueKind);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("taskBookId").ValueKind);
    }

    [Fact]
    public async Task CompletionNetworkFailureKeepsTheSelectedTaskOpen()
    {
        var handler = new PlannerHandler(failTaskUpdate: true);
        var api = new ApiClient(() => handler);
        api.SetAccessToken("synthetic-planner-token");
        var service = new CalendarTaskService(api);
        var selected = Assert.Single((await service.GetTaskWorkspaceAsync()).Tasks.Items);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            service.SetTaskCompletedAsync(Guid.Parse(selected.Id)));

        Assert.Single(handler.Calls, call => call.Method == "PUT");
        Assert.Equal("NEEDS-ACTION", selected.Status);
        Assert.Equal(0, selected.PercentComplete);
        var reloaded = Assert.Single((await service.GetTaskWorkspaceAsync()).Tasks.Items);
        Assert.Equal(selected.Id, reloaded.Id);
        Assert.Equal(selected.Status, reloaded.Status);
        Assert.Equal(selected.PercentComplete, reloaded.PercentComplete);
    }

    [Fact]
    public async Task CompletionReadsBackAndConfirmsWhenTheUpdateResponseIsLost()
    {
        var handler = new PlannerHandler(loseTaskUpdateResponseAfterApplying: true);
        var api = new ApiClient(() => handler);
        api.SetAccessToken("synthetic-planner-token");
        var service = new CalendarTaskService(api);

        var completed = await service.SetTaskCompletedWithReadbackAsync(Guid.Parse(TaskId));

        Assert.Equal("COMPLETED", completed.Status);
        Assert.Equal(100, completed.PercentComplete);
        Assert.Equal(
            [
                (HttpMethod.Put.Method, "/api/v1/calendar/tasks/" + TaskId),
                (HttpMethod.Get.Method, "/api/v1/calendar/tasks"),
            ],
            handler.Calls.Select(call => (call.Method, call.Path)));
        Assert.Equal(2, handler.Calls.Count);
    }

    [Fact]
    public async Task CompletionResultStaysUnknownWhenReadbackAlsoFails()
    {
        var handler = new PlannerHandler(failTaskUpdate: true, failTaskReadback: true);
        var api = new ApiClient(() => handler);
        api.SetAccessToken("synthetic-planner-token");
        var service = new CalendarTaskService(api);

        await Assert.ThrowsAsync<TaskCompletionResultUnknownException>(() =>
            service.SetTaskCompletedWithReadbackAsync(Guid.Parse(TaskId)));
    }

    [Fact]
    public async Task RetryingTheSameDraftReusesTheSuppliedOperationId()
    {
        var handler = new PlannerHandler(failFirstEvent: true);
        var api = new ApiClient(() => handler);
        api.SetAccessToken("synthetic-planner-token");
        var service = new CalendarTaskService(api);
        var start = new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.Zero);
        var operationId = Guid.Parse("99999999-9999-9999-9999-999999999999");

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            service.CreateEventAsync(
                Guid.Parse(CalendarId),
                "设计评审",
                start,
                start.AddHours(1),
                isAllDay: false,
                location: null,
                description: null,
                clientOperationId: operationId));
        await service.CreateEventAsync(
            Guid.Parse(CalendarId),
            "设计评审",
            start,
            start.AddHours(1),
            isAllDay: false,
            location: null,
            description: null,
            clientOperationId: operationId);

        var queries = handler.Calls
            .Where(call => call.Method == "POST" && call.Path == "/api/v1/calendar/events")
            .Select(call => call.Query)
            .ToArray();
        Assert.Equal(
            [
                "?clientOperationId=99999999-9999-9999-9999-999999999999",
                "?clientOperationId=99999999-9999-9999-9999-999999999999",
            ],
            queries);
    }

    [Fact]
    public async Task MismatchedServerOperationIdIsRejected()
    {
        var api = new ApiClient(() => new PlannerHandler(
            eventOperationId: Guid.NewGuid().ToString("D")));
        api.SetAccessToken("synthetic-planner-token");
        var service = new CalendarTaskService(api);
        var start = new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.Zero);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.CreateEventAsync(
                Guid.Parse(CalendarId),
                "设计评审",
                start,
                start.AddHours(1),
                isAllDay: false,
                location: null,
                description: null,
                clientOperationId: Guid.Parse("99999999-9999-9999-9999-999999999999")));
    }

    [Fact]
    public async Task MismatchedServerIdentityIsRejected()
    {
        var api = new ApiClient(() => new PlannerHandler(updateTaskId: Guid.NewGuid().ToString("D")));
        api.SetAccessToken("synthetic-planner-token");
        var service = new CalendarTaskService(api);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.SetTaskCompletedAsync(Guid.Parse(TaskId)));
    }

    private sealed class PlannerHandler(
        string? updateTaskId = null,
        string? eventOperationId = null,
        bool failFirstEvent = false,
        bool failTaskUpdate = false,
        bool loseTaskUpdateResponseAfterApplying = false,
        bool failTaskReadback = false,
        int totalTaskPages = 1) : HttpMessageHandler
    {
        public List<(string Method, string Path, string Query, string? Body)> Calls { get; } = [];
        private bool _eventFailed;
        private bool _taskUpdateResponseLost;
        private readonly JsonObject _task = new()
        {
            ["id"] = TaskId,
            ["title"] = "Windows 回归",
            ["description"] = "保留已有说明",
            ["calendarId"] = CalendarId,
            ["taskBookId"] = TaskBookId,
            ["due"] = "2026-11-02T09:00:00Z",
            ["status"] = "NEEDS-ACTION",
            ["priority"] = 3,
            ["sortOrder"] = 0,
            ["isInbox"] = false,
            ["percentComplete"] = 0,
            ["uid"] = "task-1",
            ["subTasks"] = new JsonArray(),
        };
        private readonly JsonObject _secondTask = new()
        {
            ["id"] = SecondTaskId,
            ["title"] = "第二页任务",
            ["status"] = "NEEDS-ACTION",
            ["priority"] = 4,
            ["sortOrder"] = 1,
            ["isInbox"] = false,
            ["percentComplete"] = 0,
            ["uid"] = "task-2",
            ["subTasks"] = new JsonArray(),
        };

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Calls.Add((
                request.Method.Method,
                request.RequestUri!.AbsolutePath,
                request.RequestUri.Query,
                body));

            var path = request.RequestUri.AbsolutePath;
            if (path == "/api/v1/calendar/calendars")
            {
                return Json(
                    """
                    {
                      "code": 0,
                      "data": [{
                        "id": "11111111-1111-1111-1111-111111111111",
                        "name": "工作",
                        "kind": "PERSONAL",
                        "color": "#2563EB",
                        "eventCount": 1,
                        "isDefault": true
                      }],
                      "message": "ok",
                      "timestamp": "2026-11-01T00:00:00Z"
                    }
                    """);
            }

            if (path == "/api/v1/calendar/events" && request.Method == HttpMethod.Get)
            {
                return Json(
                    """
                    {
                      "code": 0,
                      "data": {
                        "items": [{
                          "id": "22222222-2222-2222-2222-222222222222",
                          "calendarId": "11111111-1111-1111-1111-111111111111",
                          "title": "设计评审",
                          "dtStart": "2026-11-01T09:00:00Z",
                          "dtEnd": "2026-11-01T10:00:00Z",
                          "source": "Local",
                          "status": "CONFIRMED",
                          "uid": "event-1"
                        }],
                        "page": 1,
                        "pageSize": 200,
                        "totalCount": 1,
                        "totalPages": 1
                      },
                      "message": "ok",
                      "timestamp": "2026-11-01T00:00:00Z"
                    }
                    """);
            }

            if (path == "/api/v1/calendar/events" && request.Method == HttpMethod.Post)
            {
                if (failFirstEvent && !_eventFailed)
                {
                    _eventFailed = true;
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                }

                var operationId = eventOperationId ?? string.Empty;
                var operationIdJson = operationId.Length == 0
                    ? string.Empty
                    : $",\n                        \"clientOperationId\": \"{operationId}\"";
                return Json(
                    $$"""
                    {
                      "code": 0,
                      "data": {
                        "id": "22222222-2222-2222-2222-222222222222",
                        "calendarId": "11111111-1111-1111-1111-111111111111",
                        "title": "设计评审",
                        "dtStart": "2026-11-01T09:00:00Z",
                        "dtEnd": "2026-11-01T10:00:00Z",
                        "source": "Local",
                        "status": "CONFIRMED",
                        "uid": "event-1"{{operationIdJson}}
                      },
                      "message": "created",
                      "timestamp": "2026-11-01T00:00:00Z"
                    }
                    """);
            }

            if (path == "/api/v1/calendar/task-books")
            {
                return Json(
                    """
                    {
                      "code": 0,
                      "data": [{
                        "id": "44444444-4444-4444-4444-444444444444",
                        "name": "Windows",
                        "kind": "PROJECT",
                        "status": "ACTIVE",
                        "taskCount": 1
                      }],
                      "message": "ok",
                      "timestamp": "2026-11-01T00:00:00Z"
                    }
                    """);
            }

            if (path == "/api/v1/calendar/tasks" || path.StartsWith("/api/v1/calendar/tasks/", StringComparison.Ordinal))
            {
                if (request.Method == HttpMethod.Put)
                {
                    if (failTaskUpdate)
                        throw new HttpRequestException("网络连接中断。");

                    // Merge only fields that reached the HTTP boundary, including explicit nulls.
                    foreach (var field in JsonNode.Parse(body!)!.AsObject())
                        _task[field.Key] = field.Value?.DeepClone();
                    if (updateTaskId is not null)
                        _task["id"] = updateTaskId;
                    if (loseTaskUpdateResponseAfterApplying && !_taskUpdateResponseLost)
                    {
                        _taskUpdateResponseLost = true;
                        throw new HttpRequestException("服务器已处理请求，但响应连接中断。");
                    }
                }

                if (request.Method == HttpMethod.Get)
                {
                    if (failTaskReadback)
                        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

                    var page = int.Parse(
                        request.RequestUri.Query.TrimStart('?').Split('&')
                            .Single(value => value.StartsWith("page=", StringComparison.Ordinal))
                            .AsSpan(5),
                        System.Globalization.CultureInfo.InvariantCulture);
                    var taskJson = page == 1 ? _task.ToJsonString() : _secondTask.ToJsonString();
                    return Json(
                        $$"""
                        {
                          "code": 0,
                          "data": {
                            "items": [{{taskJson}}],
                            "page": {{page}},
                            "pageSize": 200,
                            "totalCount": {{totalTaskPages}},
                            "totalPages": {{totalTaskPages}}
                          },
                          "message": "ok",
                          "timestamp": "2026-11-01T00:00:00Z"
                        }
                        """);
                }

                return Json(
                    $$"""
                    {
                      "code": 0,
                      "data": {{_task.ToJsonString()}},
                      "message": "ok",
                      "timestamp": "2026-11-01T00:00:00Z"
                    }
                    """);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(string body)
            => new(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
    }
}
