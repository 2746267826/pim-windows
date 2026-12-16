using System.IO;
using Pim.Client.App;
using Pim.Client.Core.Contract;
using Xunit;

namespace Pim.Client.App.Tests;

public sealed class NativeTodayWindowTests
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
    public void SelectOpenTasksDropsCompletedAndCancelledItemsAndSortsByDueThenPriority()
    {
        var tasks = new[]
        {
            Task("later", "NEEDS-ACTION", 5, new DateTimeOffset(2026, 11, 25, 18, 0, 0, TimeSpan.FromHours(8))),
            Task("done", "COMPLETED", 1, new DateTimeOffset(2026, 11, 25, 8, 0, 0, TimeSpan.FromHours(8))),
            Task("earlier", "IN-PROCESS", 3, new DateTimeOffset(2026, 11, 25, 9, 0, 0, TimeSpan.FromHours(8))),
            Task("cancelled", "CANCELLED", 1, new DateTimeOffset(2026, 11, 25, 7, 0, 0, TimeSpan.FromHours(8))),
            Task("tomorrow", "NEEDS-ACTION", 1, new DateTimeOffset(2026, 11, 26, 0, 0, 0, TimeSpan.FromHours(8))),
        };

        var selected = NativeTodayWindow.SelectOpenTasks(
            tasks,
            new DateTimeOffset(2026, 11, 25, 0, 0, 0, TimeSpan.FromHours(8)),
            new DateTimeOffset(2026, 11, 26, 0, 0, 0, TimeSpan.FromHours(8)));

        Assert.Equal(["earlier", "later"], selected.Select(task => task.Title));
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
        Assert.Contains("dueFrom: _dayStart", code, StringComparison.Ordinal);
        Assert.Contains("dueTo: _dayEnd", code, StringComparison.Ordinal);
        Assert.Contains("GetAgendaAsync(_dayStart, _dayEnd)", code, StringComparison.Ordinal);
        Assert.Contains("CreateTaskAsync(", code, StringComparison.Ordinal);
        Assert.Contains("SetTaskCompletedAsync(", code, StringComparison.Ordinal);
        Assert.Contains("ExternalScopeChanged", code, StringComparison.Ordinal);
        Assert.Contains("今天没有待办任务", code, StringComparison.Ordinal);
        Assert.Contains("今天暂无日程", code, StringComparison.Ordinal);
        Assert.Contains("读取今日任务失败", code, StringComparison.Ordinal);
        Assert.Contains("读取今日日程失败", code, StringComparison.Ordinal);
        Assert.DoesNotContain("EmbeddedWebViewHost", code, StringComparison.Ordinal);
        Assert.DoesNotContain("Process.Start", code, StringComparison.Ordinal);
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
        Assert.Contains("Click=\"OnOpenToday\"", workbenchXaml, StringComparison.Ordinal);
        Assert.Contains("今日（Web 兼容）", workbenchXaml, StringComparison.Ordinal);
        Assert.Contains("OnOpenToday", workbenchCode, StringComparison.Ordinal);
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
        Assert.Contains("FindRestoredSelectionIndex(rows, row => row.Task.Id", tasksBody, StringComparison.Ordinal);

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
                    < completeBody.IndexOf("SetTaskCompletedAsync(", StringComparison.Ordinal),
            "保留态必须在完成请求发出前拦截");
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
        string title,
        string status,
        int priority,
        DateTimeOffset due)
        => new()
        {
            Id = Guid.NewGuid().ToString("D"),
            Title = title,
            Status = status,
            Priority = priority,
            SortOrder = priority,
            Uid = title,
            IsInbox = false,
            Due = due,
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
