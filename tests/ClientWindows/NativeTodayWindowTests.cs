using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Pim.Client.App;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;
using Xunit;

namespace Pim.Client.App.Tests;

[Collection(WpfApplicationCollection.Name)]
public sealed class NativeTodayWindowTests(WpfApplicationFixture wpf)
{
    // WO-M05-WINDOWS-TODAY / M05 confirmation (lines 17-20, L03 lines 62-72):
    // Today is the Beijing (Asia/Shanghai) business day [04:00, next-day 04:00).
    // Device-local date never changes attribution; calendar natural-day views stay distinct.
    [Fact]
    public void TodayRangeAt0130BeijingAttributesToPreviousBusinessDay()
    {
        var now = new DateTimeOffset(2026, 11, 26, 1, 30, 0, TimeSpan.FromHours(8));

        var (start, end) = NativeTodayWindow.GetBusinessDayRange(now);

        Assert.Equal(
            new DateTimeOffset(2026, 11, 25, 4, 0, 0, TimeSpan.FromHours(8)),
            start);
        Assert.Equal(
            new DateTimeOffset(2026, 11, 26, 4, 0, 0, TimeSpan.FromHours(8)),
            end);
        Assert.Equal(TimeSpan.FromDays(1), end - start);
    }

    [Fact]
    public void TodayRangeBoundary0359StaysPreviousDayAnd0400StartsNewDay()
    {
        var beforeFour = new DateTimeOffset(2026, 11, 26, 3, 59, 0, TimeSpan.FromHours(8));
        var atFour = new DateTimeOffset(2026, 11, 26, 4, 0, 0, TimeSpan.FromHours(8));

        var (beforeStart, beforeEnd) = NativeTodayWindow.GetBusinessDayRange(beforeFour);
        var (atStart, atEnd) = NativeTodayWindow.GetBusinessDayRange(atFour);

        Assert.Equal(
            new DateTimeOffset(2026, 11, 25, 4, 0, 0, TimeSpan.FromHours(8)), beforeStart);
        Assert.Equal(
            new DateTimeOffset(2026, 11, 26, 4, 0, 0, TimeSpan.FromHours(8)), beforeEnd);
        Assert.Equal(
            new DateTimeOffset(2026, 11, 26, 4, 0, 0, TimeSpan.FromHours(8)), atStart);
        Assert.Equal(
            new DateTimeOffset(2026, 11, 27, 4, 0, 0, TimeSpan.FromHours(8)), atEnd);
    }

    [Fact]
    public void TodayRangeNonShanghaiOffsetYieldsIdenticalBeijingRangeForSameInstant()
    {
        // Same instant expressed in a non-+08:00 offset: 2026-11-25 17:30 UTC == 2026-11-26 01:30 +08:00.
        var beijing = new DateTimeOffset(2026, 11, 26, 1, 30, 0, TimeSpan.FromHours(8));
        var otherOffset = new DateTimeOffset(2026, 11, 25, 18, 30, 0, TimeSpan.FromHours(1));
        Assert.Equal(beijing, otherOffset);

        var (beijingStart, beijingEnd) = NativeTodayWindow.GetBusinessDayRange(beijing);
        var (otherStart, otherEnd) = NativeTodayWindow.GetBusinessDayRange(otherOffset);

        Assert.Equal(beijingStart, otherStart);
        Assert.Equal(beijingEnd, otherEnd);
        Assert.Equal(
            new DateTimeOffset(2026, 11, 25, 4, 0, 0, TimeSpan.FromHours(8)), otherStart);
        Assert.Equal(
            new DateTimeOffset(2026, 11, 26, 4, 0, 0, TimeSpan.FromHours(8)), otherEnd);
    }

    [Fact]
    public void SelectOpenTasksIncludesTodayStartsAndDueTimesPlusOverdueAndDeduplicates()
    {
        var now = new DateTimeOffset(2026, 11, 25, 12, 0, 0, TimeSpan.FromHours(8));
        var (start, end) = NativeTodayWindow.GetBusinessDayRange(now);
        var tasks = new[]
        {
            Task("started", "NEEDS-ACTION", 3, null, start: start.AddHours(2)),
            Task("due-today", "NEEDS-ACTION", 5, now.AddHours(2)),
            Task("overdue", "IN-PROCESS", 1, start.AddHours(-1)),
            Task("today-past-due", "NEEDS-ACTION", 2, now.AddHours(-1)),
            Task("future", "NEEDS-ACTION", 9, end.AddHours(2)),
            Task("future-start", "NEEDS-ACTION", 9, null, start: end),
            Task("completed", "COMPLETED", 9, start.AddHours(-1)),
            Task("cancelled", "CANCELLED", 9, start.AddHours(-1)),
            Task("overdue", "IN-PROCESS", 1, start.AddHours(-1), title: "duplicate"),
        };

        var selected = NativeTodayWindow.SelectOpenTasks(
            tasks, start, end, now, NativeTodayWindow.TodayTaskSortMode.Due);

        Assert.Equal(
            ["overdue", "today-past-due", "due-today", "started"],
            selected.Select(task => task.Id));
    }

    [Fact]
    public void TodaySortsFullCollectionBeforeTakingPreviewAndPersistsSelection()
    {
        var now = new DateTimeOffset(2026, 11, 25, 10, 0, 0, TimeSpan.FromHours(8));
        var (start, end) = NativeTodayWindow.GetBusinessDayRange(now);
        var tasks = Enumerable.Range(0, NativeTodayWindow.TaskPreviewLimit + 2)
            .Select(index => Task(
                $"task-{index:D2}",
                "NEEDS-ACTION",
                index + 1,
                now.AddHours(index)))
            .ToArray();
        var dueSorted = NativeTodayWindow.SelectOpenTasks(
            tasks, start, end, now, NativeTodayWindow.TodayTaskSortMode.Due);
        var prioritySorted = NativeTodayWindow.SelectOpenTasks(
            tasks, start, end, now, NativeTodayWindow.TodayTaskSortMode.Priority);

        Assert.Equal(tasks.Length, dueSorted.Count);
        Assert.Equal(tasks.Length, prioritySorted.Count);
        Assert.Equal(
            ["task-00", "task-01", "task-02", "task-03", "task-04", "task-05"],
            NativeTodayWindow.SelectTaskPreview(dueSorted, showAll: false).Select(task => task.Id));
        Assert.Equal(
            ["task-07", "task-06", "task-05", "task-04", "task-03", "task-02"],
            NativeTodayWindow.SelectTaskPreview(prioritySorted, showAll: false).Select(task => task.Id));
        Assert.Equal(tasks.Length, NativeTodayWindow.SelectTaskPreview(dueSorted, showAll: true).Count);

        wpf.Run(() =>
        {
            var api = new ApiClient();
            var auth = new AuthService(api, Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()));
            var preferences = new DaemonConfig { TodayTaskSortMode = "Priority" };
            var today = new NativeTodayWindow(new CalendarTaskService(api), auth, api, preferences);
            try
            {
                Assert.Equal("优先级", today.TaskSortBox.SelectedItem);
                today.TaskSortBox.SelectedItem = "截止时间";
                Assert.Equal("Due", preferences.TodayTaskSortMode);
                var reloaded = JsonSerializer.Deserialize<DaemonConfig>(
                    JsonSerializer.Serialize(preferences));
                Assert.Equal("Due", reloaded!.TodayTaskSortMode);
            }
            finally
            {
                today.Close();
            }
        });
    }

    [Fact]
    public void SelectOpenTasksUsesBeijingHalfOpenEndAndBothSortTieBreakers()
    {
        var atFour = new DateTimeOffset(2026, 11, 25, 4, 0, 0, TimeSpan.FromHours(8));
        var nextFour = atFour.AddDays(1);
        var now = atFour.AddHours(8);
        var (start, end) = NativeTodayWindow.GetBusinessDayRange(atFour);
        var tasks = new[]
        {
            Task("previous", "NEEDS-ACTION", 9, atFour.AddTicks(-1)),
            Task("same-low", "NEEDS-ACTION", 1, atFour.AddHours(1)),
            Task("same-high", "NEEDS-ACTION", 9, atFour.AddHours(1)),
            Task("tie-b", "NEEDS-ACTION", 9, atFour.AddHours(1), title: "Alpha"),
            Task("tie-a", "NEEDS-ACTION", 9, atFour.AddHours(1), title: "Zulu"),
            Task("last", "IN-PROCESS", 9, nextFour.AddTicks(-1)),
            Task("end", "NEEDS-ACTION", 9, nextFour),
            Task("next", "NEEDS-ACTION", 9, nextFour.AddHours(1)),
            Task("end-start", "NEEDS-ACTION", 9, null, start: nextFour),
        };

        Assert.Equal(
            ["previous", "same-high", "tie-a", "tie-b", "same-low", "last"],
            NativeTodayWindow.SelectOpenTasks(
                tasks, start, end, now, NativeTodayWindow.TodayTaskSortMode.Due)
                .Select(task => task.Id));
        Assert.Equal(
            ["previous", "same-high", "tie-a", "tie-b", "last", "same-low"],
            NativeTodayWindow.SelectOpenTasks(
                tasks, start, end, now, NativeTodayWindow.TodayTaskSortMode.Priority)
                .Select(task => task.Id));
    }

    [Fact]
    public void TaskCreationFormsOfferPrioritiesOneToNineWithFiveSelectedAndNineHighest()
    {
        wpf.Run(() =>
        {
            var api = new ApiClient();
            var auth = new AuthService(api, Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()));
            var service = new CalendarTaskService(api);
            var today = new NativeTodayWindow(service, auth, api);
            var planner = new NativePlannerWindow(service, auth, api);
            try
            {
                foreach (var box in new[] { today.TaskPriorityBox, planner.TaskPriorityBox })
                {
                    Assert.Equal(Enumerable.Range(1, 9), box.Items.Cast<int>());
                    Assert.Equal(5, Assert.IsType<int>(box.SelectedItem));
                }

                const string priorityLabel = "优先级（9 最高，1 最低）";
                Assert.Equal(priorityLabel, today.TaskPriorityBox.ToolTip);
                var labels = LogicalTreeHelper.GetChildren(planner.TaskPriorityBox.Parent).OfType<TextBlock>();
                Assert.Contains(labels, label => label.Text == priorityLabel);
            }
            finally
            {
                planner.Close();
                today.Close();
            }
        });
    }

    [Fact]
    public void WindowExposesTodayReadCreateCompleteAndErrorEmptyStates()
    {
        var xaml = ReadRepoFile("src", "client-windows", "Pim.Client.App", "NativeTodayWindow.xaml");
        var code = ReadRepoFile(
            "src",
            "client-windows",
            "Pim.Client.App",
            "NativeTodayWindow.xaml.cs");

        foreach (var label in new[]
                 {
                     "Title=\"今日\"",
                     "今日任务",
                     "今日日程",
                     "刷新今日",
                     "标记所选完成",
                     "快速新建今日任务",
                     "原生日历与任务",
                 })
        {
            Assert.Contains(label, xaml, StringComparison.Ordinal);
        }

        Assert.Contains("GetTaskWorkspaceAsync(", code, StringComparison.Ordinal);
        Assert.Contains("loadAllPages: true", code, StringComparison.Ordinal);
        Assert.Contains("IsInTodayOrOverdue", code, StringComparison.Ordinal);
        Assert.Contains("TaskPreviewLimit = 6", code, StringComparison.Ordinal);
        Assert.Contains("· 逾期", code, StringComparison.Ordinal);
        Assert.Contains("GetAgendaAsync(_dayStart, _dayEnd)", code, StringComparison.Ordinal);
        Assert.Contains("CreateTaskAsync(", code, StringComparison.Ordinal);
        Assert.Contains("SetTaskCompletedWithReadbackAsync(", code, StringComparison.Ordinal);
        Assert.Contains("ExternalScopeChanged", code, StringComparison.Ordinal);
        Assert.Contains("今天没有待办任务", code, StringComparison.Ordinal);
        Assert.Contains("今天暂无日程", code, StringComparison.Ordinal);
        Assert.Contains("读取今日任务失败", code, StringComparison.Ordinal);
        Assert.Contains("读取今日日程失败", code, StringComparison.Ordinal);
        Assert.DoesNotContain("EmbeddedWebViewHost", code, StringComparison.Ordinal);
        Assert.DoesNotContain("Process.Start", code, StringComparison.Ordinal);
    }

    [Fact]
    public void TodayAndPlannerResolveUnknownCompletionResultsByReadback()
    {
        var todayCode = ReadRepoFile(
            "src", "client-windows", "Pim.Client.App", "NativeTodayWindow.xaml.cs");
        var plannerCode = ReadRepoFile(
            "src", "client-windows", "Pim.Client.App", "NativePlannerWindow.xaml.cs");

        Assert.Contains("SetTaskCompletedWithReadbackAsync(taskId)", todayCode, StringComparison.Ordinal);
        Assert.Contains("TaskCompletionResultUnknownException", todayCode, StringComparison.Ordinal);
        Assert.Contains("SetTaskCompletedWithReadbackAsync(taskId)", plannerCode, StringComparison.Ordinal);
        Assert.Contains("TaskCompletionResultUnknownException", plannerCode, StringComparison.Ordinal);
    }

    [Fact]
    public void TrayWorkspaceAndAppShareNativeTodayEntries()
    {
        var tray = ReadRepoFile("src", "client-windows", "Pim.Client.App", "TrayIcon.cs");
        var workbenchXaml = ReadRepoFile(
            "src",
            "client-windows",
            "Pim.Client.App",
            "NativeWorkbenchWindow.xaml");
        var workbenchCode = ReadRepoFile(
            "src",
            "client-windows",
            "Pim.Client.App",
            "NativeWorkbenchWindow.xaml.cs");
        var appCode = ReadRepoFile("src", "client-windows", "Pim.Client.App", "App.xaml.cs");

        Assert.Contains(
            "menu.Items.Add(\"原生今日\", null, (_, _) => OpenNativeTodayWindow());",
            tray,
            StringComparison.Ordinal);
        Assert.Contains("App.ShowTodayWindow()", tray, StringComparison.Ordinal);
        Assert.Contains("Tag=\"Today\"", workbenchXaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"OnNavigateToPage\"", workbenchXaml, StringComparison.Ordinal);
        Assert.Contains("今日（Web 兼容）", workbenchXaml, StringComparison.Ordinal);
        Assert.Contains("case \"Today\":", workbenchCode, StringComparison.Ordinal);
        Assert.Contains("App.ShowTodayWindow(this)", workbenchCode, StringComparison.Ordinal);
        Assert.Contains("App.ShowPlannerWindow(this)", workbenchCode, StringComparison.Ordinal);
        Assert.Contains(
            "Current.Windows.OfType<NativeTodayWindow>()",
            appCode,
            StringComparison.Ordinal);
        Assert.Contains(
            "internal static void ShowTodayWindow(Window? owner = null)",
            appCode,
            StringComparison.Ordinal);
        Assert.Contains(
            "new NativeTodayWindow { Owner = owner }.Show()",
            appCode,
            StringComparison.Ordinal);
        Assert.Contains("WindowSummoner.BringToFront(existing)", appCode, StringComparison.Ordinal);
    }

    [Fact]
    public void SameAccountRefreshFailureRetainsTaskAndEventRowsDetailAndTaskBook()
    {
        var code = ReadRepoFile(
            "src",
            "client-windows",
            "Pim.Client.App",
            "NativeTodayWindow.xaml.cs");
        var tasksBody = Slice(
            code,
            "private async Task<bool> RefreshTasksAsync",
            "private async Task<bool> RefreshEventsAsync");
        var eventsBody = Slice(
            code,
            "private async Task<bool> RefreshEventsAsync",
            "private void OnTaskSelected");
        var retainTasksBody = Slice(
            code,
            "private void RetainTaskRowsAfterFailure",
            "private void RetainEventRowsAfterFailure");
        var retainEventsBody = Slice(
            code,
            "private void RetainEventRowsAfterFailure",
            "private void OnTaskSelected");

        Assert.Contains("ShouldRetainRowsAfterFailure(", tasksBody, StringComparison.Ordinal);
        Assert.Contains("RetainTaskRowsAfterFailure()", tasksBody, StringComparison.Ordinal);
        Assert.Contains("ShouldRetainRowsAfterFailure(", eventsBody, StringComparison.Ordinal);
        Assert.Contains("RetainEventRowsAfterFailure()", eventsBody, StringComparison.Ordinal);

        Assert.DoesNotContain("ItemsSource = null", retainTasksBody, StringComparison.Ordinal);
        Assert.DoesNotContain("SelectedItem = null", retainTasksBody, StringComparison.Ordinal);
        Assert.DoesNotContain("TaskDetailText.Text =", retainTasksBody, StringComparison.Ordinal);
        Assert.DoesNotContain("TaskBookBox.ItemsSource", retainTasksBody, StringComparison.Ordinal);
        Assert.DoesNotContain("ClearTaskUi", retainTasksBody, StringComparison.Ordinal);
        Assert.Contains("CompleteTaskButton.IsEnabled = false", retainTasksBody, StringComparison.Ordinal);
        Assert.Contains("CreateTaskButton.IsEnabled = false", retainTasksBody, StringComparison.Ordinal);
        Assert.Contains("已保留上次读取", retainTasksBody, StringComparison.Ordinal);

        Assert.DoesNotContain("ItemsSource = null", retainEventsBody, StringComparison.Ordinal);
        Assert.DoesNotContain("SelectedItem = null", retainEventsBody, StringComparison.Ordinal);
        Assert.DoesNotContain("EventDetailText.Text =", retainEventsBody, StringComparison.Ordinal);
        Assert.DoesNotContain("ClearEventUi", retainEventsBody, StringComparison.Ordinal);
        Assert.Contains("已保留上次读取", retainEventsBody, StringComparison.Ordinal);
    }

    [Fact]
    public void FirstLoadFailureShowsFailureEmptyStateInsteadOfRetaining()
    {
        var code = ReadRepoFile(
            "src",
            "client-windows",
            "Pim.Client.App",
            "NativeTodayWindow.xaml.cs");
        var tasksBody = Slice(
            code,
            "private async Task<bool> RefreshTasksAsync",
            "private async Task<bool> RefreshEventsAsync");
        var eventsBody = Slice(
            code,
            "private async Task<bool> RefreshEventsAsync",
            "private void OnTaskSelected");
        var clearTasksBody = Slice(
            code,
            "private void ClearTaskUi",
            "private void ClearEventUi");

        Assert.Contains("ShouldRetainRowsAfterFailure(", tasksBody, StringComparison.Ordinal);
        Assert.True(
            tasksBody.IndexOf("RetainTaskRowsAfterFailure()", StringComparison.Ordinal)
                < tasksBody.IndexOf("ClearTaskUi(", StringComparison.Ordinal),
            "无已加载行时必须走清空失败空态，而不是保留态");
        Assert.Contains("读取今日任务失败", clearTasksBody + tasksBody, StringComparison.Ordinal);
        Assert.Contains("ItemsSource = null", clearTasksBody, StringComparison.Ordinal);

        Assert.Contains("ShouldRetainRowsAfterFailure(", eventsBody, StringComparison.Ordinal);
        Assert.True(
            eventsBody.IndexOf("RetainEventRowsAfterFailure()", StringComparison.Ordinal)
                < eventsBody.IndexOf("ClearEventUi(", StringComparison.Ordinal),
            "无已加载日程时必须走清空失败空态，而不是保留态");
    }

    [Fact]
    public void AccountOrServerChangeClearsRetainedStateAndReloads()
    {
        var code = ReadRepoFile(
            "src",
            "client-windows",
            "Pim.Client.App",
            "NativeTodayWindow.xaml.cs");
        var scopeBody = Slice(
            code,
            "private void OnExternalScopeChanged",
            "internal static (DateTimeOffset Start, DateTimeOffset End) GetBusinessDayRange");
        var clearTasksBody = Slice(
            code,
            "private void ClearTaskUi",
            "private void ClearEventUi");
        var clearEventsBody = Slice(
            code,
            "private void ClearEventUi",
            "private PlannerAccountIdentity? CurrentAccount");

        Assert.Contains("_taskUi.Invalidate()", scopeBody, StringComparison.Ordinal);
        Assert.Contains("_eventUi.Invalidate()", scopeBody, StringComparison.Ordinal);
        Assert.Contains("ClearTaskUi(", scopeBody, StringComparison.Ordinal);
        Assert.Contains("ClearEventUi(", scopeBody, StringComparison.Ordinal);
        Assert.Contains("_taskRetainedStale = false", clearTasksBody, StringComparison.Ordinal);
        Assert.Contains("_eventRetainedStale = false", clearEventsBody, StringComparison.Ordinal);
    }

    [Fact]
    public void SuccessfulRefreshRestoresMatchingSelectionOnly()
    {
        var code = ReadRepoFile(
            "src",
            "client-windows",
            "Pim.Client.App",
            "NativeTodayWindow.xaml.cs");
        var tasksBody = Slice(
            code,
            "private async Task<bool> RefreshTasksAsync",
            "private async Task<bool> RefreshEventsAsync");
        var eventsBody = Slice(
            code,
            "private async Task<bool> RefreshEventsAsync",
            "private void OnTaskSelected");

        Assert.Contains("priorSelectedTaskId", tasksBody, StringComparison.Ordinal);
        Assert.True(
            tasksBody.IndexOf("priorSelectedTaskId", StringComparison.Ordinal)
                < tasksBody.IndexOf("_taskUi.BeginLoad()", StringComparison.Ordinal),
            "恢复选中项必须先捕获刷新前的选中任务");
        Assert.Contains("RebuildTaskRows(priorSelectedTaskId)", tasksBody, StringComparison.Ordinal);
        Assert.Contains("FindRestoredSelectionIndex(", code, StringComparison.Ordinal);
        Assert.Contains("row => row.Task.Id, selectedTaskId", code, StringComparison.Ordinal);

        Assert.Contains("priorSelectedEventId", eventsBody, StringComparison.Ordinal);
        Assert.True(
            eventsBody.IndexOf("priorSelectedEventId", StringComparison.Ordinal)
                < eventsBody.IndexOf("_eventUi.BeginLoad()", StringComparison.Ordinal),
            "恢复选中项必须先捕获刷新前的选中日程");
        Assert.Contains("FindRestoredSelectionIndex(rows, row => row.Event.Id", eventsBody, StringComparison.Ordinal);
    }

    [Fact]
    public void RetainedStateRowsAreReadOnlyAndSendNoCreateOrCompleteRequest()
    {
        var account = new PlannerAccountIdentity("account-a", "https://one.example.test/api/v1");
        var state = new NativePlannerUiState();
        var loaded = state.BeginLoad();
        Assert.True(state.CommitLoad(loaded, account));
        var retainedFence = new PlannerDataFence(loaded, account);

        var failedGeneration = state.BeginLoad();
        Assert.Equal(
            PlannerFenceFailure.StaleData,
            state.CheckWrite(retainedFence, account));
        Assert.NotEqual(PlannerFenceFailure.None, state.CheckWrite(retainedFence, account));
        Assert.True(state.CommitLoad(failedGeneration, account));

        var code = ReadRepoFile(
            "src",
            "client-windows",
            "Pim.Client.App",
            "NativeTodayWindow.xaml.cs");
        var createBody = Slice(
            code,
            "private async void OnCreateTask",
            "private async void OnCompleteTask");
        var completeBody = Slice(
            code,
            "private async void OnCompleteTask",
            "private void OnOpenPlanner");
        var selectionBody = Slice(
            code,
            "private void OnTaskSelected",
            "private void OnEventSelected");

        Assert.Contains("IsRetainedReadOnlySelection(", selectionBody, StringComparison.Ordinal);
        Assert.True(
            createBody.IndexOf("_taskRetainedStale", StringComparison.Ordinal) >= 0
                && createBody.IndexOf("_taskRetainedStale", StringComparison.Ordinal)
                    < createBody.IndexOf("CreateTaskAsync(", StringComparison.Ordinal),
            "保留态必须在创建请求发出前拦截");
        Assert.True(
            completeBody.IndexOf("_taskRetainedStale", StringComparison.Ordinal) >= 0
                && completeBody.IndexOf("_taskRetainedStale", StringComparison.Ordinal)
                    < completeBody.IndexOf("SetTaskCompletedWithReadbackAsync(", StringComparison.Ordinal),
            "保留态必须在完成请求发出前拦截");

        var applyRowsBody = Slice(
            code,
            "private void ApplyTaskRows",
            "private static string FormatEventTime");
        Assert.Contains(
            "CompleteTaskButton.IsEnabled = !_taskRetainedStale",
            applyRowsBody,
            StringComparison.Ordinal);
    }

    private static string Slice(string code, string startMarker, string endMarker)
    {
        var start = code.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"未找到起始标记：{startMarker}");
        var end = code.IndexOf(endMarker, start + startMarker.Length, StringComparison.Ordinal);
        Assert.True(end > start, $"未找到结束标记：{endMarker}");
        return code[start..end];
    }

    private static TaskResponse Task(
        string id,
        string status,
        int priority,
        DateTimeOffset? due,
        string? title = null,
        DateTimeOffset? start = null)
        => new()
        {
            Id = id,
            Title = title ?? id,
            Status = status,
            Priority = priority,
            SortOrder = 0,
            Uid = title ?? id,
            IsInbox = false,
            Due = due,
            DtStart = start,
            SubTasks = [],
        };

    private static string ReadRepoFile(params string[] parts)
    {
        var current = AppContext.BaseDirectory;
        while (!string.IsNullOrWhiteSpace(current))
        {
            var candidate = Path.Combine(new[] { current }.Concat(parts).ToArray());
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }

            current = Directory.GetParent(current)?.FullName;
        }

        throw new FileNotFoundException($"Could not find repository file {Path.Combine(parts)}.");
    }
}
