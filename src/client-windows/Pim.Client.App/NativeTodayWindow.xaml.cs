using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;
using Pim.Client.Core.Utils;

namespace Pim.Client.App;

public partial class NativeTodayWindow : Window
{
    internal const int TaskPreviewLimit = 6;

    private readonly CalendarTaskService _planner;
    private readonly AuthService _auth;
    private readonly ApiClient _api;
    private readonly DaemonConfig? _taskSortPreferencesOverride;
    private readonly NativePlannerUiState _eventUi = new();
    private readonly NativePlannerUiState _taskUi = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private IReadOnlyList<TaskResponse> _loadedTasks = [];
    private TodayTaskRow[] _taskRows = [];
    private PlannerDataFence _taskFence;
    private TodayTaskSortMode _taskSortMode = TodayTaskSortMode.Due;
    private DateTimeOffset _dayStart;
    private DateTimeOffset _dayEnd;
    private bool _suppressSelection;
    private bool _suppressTaskSortChanged;
    private bool _showAllTasks;
    private bool _taskRetainedStale;
    private bool _eventRetainedStale;
    private bool _closed;

    public NativeTodayWindow()
        : this(
            App.Services.GetRequiredService<CalendarTaskService>(),
            App.Services.GetRequiredService<AuthService>(),
            App.Services.GetRequiredService<ApiClient>())
    {
    }

    internal NativeTodayWindow(
        CalendarTaskService planner,
        AuthService auth,
        ApiClient api,
        DaemonConfig? taskSortPreferencesOverride = null)
    {
        InitializeComponent();
        _planner = planner;
        _auth = auth;
        _api = api;
        _taskSortPreferencesOverride = taskSortPreferencesOverride;
        _api.ExternalScopeChanged += OnExternalScopeChanged;

        var preferences = taskSortPreferencesOverride ?? DaemonConfig.Load();
        _taskSortMode = ParseTaskSortMode(preferences.TodayTaskSortMode);
        _suppressTaskSortChanged = true;
        TaskSortBox.ItemsSource = new[] { "截止时间", "优先级" };
        TaskSortBox.SelectedItem = TaskSortLabel(_taskSortMode);
        _suppressTaskSortChanged = false;

        TaskPriorityBox.ItemsSource = Enumerable.Range(1, 9).ToArray();
        TaskPriorityBox.SelectedItem = 5;
        TaskPriorityBox.ToolTip = "优先级（9 最高，1 最低）";
        TaskBookBox.ItemsSource = new[] { TaskBookChoice.None };
        TaskBookBox.SelectedIndex = 0;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
        => await RefreshTodayAsync();

    private async void OnRefresh(object sender, RoutedEventArgs e)
        => await RefreshTodayAsync();

    private void OnTaskSortChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressTaskSortChanged || TaskSortBox.SelectedItem is not string selectedLabel)
        {
            return;
        }

        var selectedMode = selectedLabel == "优先级"
            ? TodayTaskSortMode.Priority
            : TodayTaskSortMode.Due;
        _taskSortMode = selectedMode;
        SaveTaskSortMode(selectedMode);
        if (_loadedTasks.Count > 0)
        {
            var selectedTaskId = (TaskList.SelectedItem as TodayTaskRow)?.Task.Id;
            RebuildTaskRows(selectedTaskId);
        }
    }

    private void OnToggleTaskExpansion(object sender, RoutedEventArgs e)
    {
        _showAllTasks = !_showAllTasks;
        var selectedTaskId = (TaskList.SelectedItem as TodayTaskRow)?.Task.Id;
        ApplyTaskRows(selectedTaskId);
    }

    internal async Task RefreshTodayAsync()
    {
        if (!await _refreshGate.WaitAsync(0))
        {
            return;
        }

        RefreshTodayButton.IsEnabled = false;
        try
        {
            var now = DateTimeOffset.Now;
            (_dayStart, _dayEnd) = GetBusinessDayRange(now);
            var businessDate = BusinessDayUtils.GetBusinessDate(now);
            TodayDateText.Text = $"{businessDate:yyyy年M月d日} · 日程与任务";

            var account = CurrentAccount();
            if (account is null)
            {
                _taskUi.Invalidate();
                _eventUi.Invalidate();
                ClearTaskUi("请先登录 PIM 账户；今日任务只从当前账户读取。");
                ClearEventUi("请先登录 PIM 账户；今日日程只从当前账户读取。");
                TaskSummaryText.Text = "今日任务：未登录";
                EventSummaryText.Text = "今日日程：未登录";
                TodayStateText.Text = "未登录，无法读取今日数据。";
                return;
            }

            TodayStateText.Text = "正在读取今日数据…";
            var tasksLoaded = await RefreshTasksAsync(account);
            var eventsLoaded = await RefreshEventsAsync(account);
            if (!_closed && account == CurrentAccount())
            {
                TodayStateText.Text = tasksLoaded && eventsLoaded
                    ? "今日数据已刷新。"
                    : "今日数据部分或全部读取失败；可点击“刷新今日”重试。";
            }
        }
        finally
        {
            if (!_closed)
            {
                RefreshTodayButton.IsEnabled = true;
            }

            _refreshGate.Release();
        }
    }

    private async Task<bool> RefreshTasksAsync(PlannerAccountIdentity account)
    {
        var priorSelectedTaskId = (TaskList.SelectedItem as TodayTaskRow)?.Task.Id;
        var generation = _taskUi.BeginLoad();
        CompleteTaskButton.IsEnabled = false;
        CreateTaskButton.IsEnabled = false;
        TaskSummaryText.Text = "今日任务：读取中";

        if (_closed || account != CurrentAccount())
        {
            return false;
        }

        try
        {
            TaskListStateText.Text = "正在读取今日任务…";
            var workspace = await _planner.GetTaskWorkspaceAsync(
                statuses: ["NEEDS-ACTION", "IN-PROCESS"],
                loadAllPages: true);
            if (_closed || !_taskUi.IsLoadCurrent(generation, account)
                || account != CurrentAccount()
                || !_taskUi.CommitLoad(generation, account))
            {
                return false;
            }

            var fence = new PlannerDataFence(generation, account);
            _taskRetainedStale = false;
            ApplyTaskBooks(workspace.TaskBooks, fence);
            _taskFence = fence;
            _loadedTasks = SelectOpenTasks(
                workspace.Tasks.Items, _dayStart, _dayEnd, DateTimeOffset.Now, _taskSortMode);
            RebuildTaskRows(priorSelectedTaskId);
            CreateTaskButton.IsEnabled = true;

            return true;
        }
        catch (Exception ex)
        {
            if (!_closed && _taskUi.IsLoadCurrent(generation, account)
                && account == CurrentAccount())
            {
                if (ShouldRetainRowsAfterFailure(TaskList.ItemsSource)
                    && account == CurrentAccount())
                {
                    RetainTaskRowsAfterFailure();
                    TaskSummaryText.Text = "今日任务：读取失败，已保留上次读取";
                }
                else
                {
                    _taskRetainedStale = false;
                    ClearTaskUi("读取今日任务失败。请检查网络、服务器地址与登录状态后重试。");
                    TaskSummaryText.Text = "今日任务：读取失败";
                }

                ShowFailure("读取今日任务失败", ex);
            }

            return false;
        }
    }

    private async Task<bool> RefreshEventsAsync(PlannerAccountIdentity account)
    {
        var priorSelectedEventId = (EventList.SelectedItem as TodayEventRow)?.Event.Id;
        var generation = _eventUi.BeginLoad();
        EventSummaryText.Text = "今日日程：读取中";

        if (_closed || account != CurrentAccount())
        {
            return false;
        }

        try
        {
            EventListStateText.Text = "正在读取今日日程…";
            var agenda = await _planner.GetAgendaAsync(_dayStart, _dayEnd);
            if (_closed || !_eventUi.IsLoadCurrent(generation, account)
                || account != CurrentAccount()
                || !_eventUi.CommitLoad(generation, account))
            {
                return false;
            }

            var fence = new PlannerDataFence(generation, account);
            _suppressSelection = true;
            try
            {
                _eventRetainedStale = false;
                var rows = agenda.Events.Items
                    .OrderBy(item => item.DtStart)
                    .Select(item => new TodayEventRow(item, fence))
                    .ToArray();
                EventList.ItemsSource = rows;
                var restoredIndex = FindRestoredSelectionIndex(rows, row => row.Event.Id, priorSelectedEventId);
                EventList.SelectedItem = restoredIndex >= 0 ? rows[restoredIndex] : null;
                EventDetailText.Text = restoredIndex >= 0
                    ? BuildEventDetail(rows[restoredIndex].Event)
                    : "选择日程查看详情。";

                EventSummaryText.Text = $"今日日程：{rows.Length} 个";
                EventListStateText.Text = rows.Length == 0
                    ? "今天暂无日程。需要新建时请打开原生日历与任务。"
                    : $"今天有 {rows.Length} 个日程。";
            }
            finally
            {
                _suppressSelection = false;
            }

            return true;
        }
        catch (Exception ex)
        {
            if (!_closed && _eventUi.IsLoadCurrent(generation, account)
                && account == CurrentAccount())
            {
                if (ShouldRetainRowsAfterFailure(EventList.ItemsSource)
                    && account == CurrentAccount())
                {
                    RetainEventRowsAfterFailure();
                    EventSummaryText.Text = "今日日程：读取失败，已保留上次读取";
                }
                else
                {
                    _eventRetainedStale = false;
                    ClearEventUi("读取今日日程失败。请检查网络、服务器地址与登录状态后重试。");
                    EventSummaryText.Text = "今日日程：读取失败";
                }

                ShowFailure("读取今日日程失败", ex);
            }

            return false;
        }
    }

    private static bool ShouldRetainRowsAfterFailure(object? itemsSource)
        => itemsSource is System.Collections.IEnumerable rows
           && rows.Cast<object?>().Any();

    private static int FindRestoredSelectionIndex<TRow>(
        IReadOnlyList<TRow> rows,
        Func<TRow, string> idOf,
        string? priorSelectedId)
    {
        if (string.IsNullOrWhiteSpace(priorSelectedId))
        {
            return -1;
        }

        for (var index = 0; index < rows.Count; index++)
        {
            if (string.Equals(idOf(rows[index]), priorSelectedId, StringComparison.Ordinal))
            {
                return index;
            }
        }

        return -1;
    }

    private void RetainTaskRowsAfterFailure()
    {
        _taskRetainedStale = true;
        CompleteTaskButton.IsEnabled = false;
        CreateTaskButton.IsEnabled = false;
        TaskListStateText.Text =
            "读取今日任务失败；已保留上次读取的任务、详情与任务本选择。可点击“刷新今日”重试，"
            + "重试成功前不可新建或完成任务。";
    }

    private void RetainEventRowsAfterFailure()
    {
        _eventRetainedStale = true;
        EventListStateText.Text =
            "读取今日日程失败；已保留上次读取的日程与详情。可点击“刷新今日”重试。";
    }

    private static string BuildTaskDetail(TaskResponse item)
        => $"标题：{item.Title}\n" +
           $"状态：{StatusLabel(item.Status)} · 优先级：{item.Priority} · 完成度：{item.PercentComplete}%\n" +
           $"到期：{FormatOptional(item.Due)}\n" +
           $"说明：{Fallback(item.Description)}";

    private static string BuildEventDetail(EventResponse item)
        => $"标题：{item.Title}\n" +
           $"时间：{FormatEventTime(item)}\n" +
           $"地点：{Fallback(item.Location)}\n" +
           $"来源：{item.Source} · 状态：{item.Status}\n" +
           $"说明：{Fallback(item.Description)}";

    private bool IsRetainedReadOnlySelection(
        bool retainedStale,
        out string message)
    {
        if (!retainedStale)
        {
            message = string.Empty;
            return false;
        }

        message = "上次读取的列表已过期；本次操作未发送，输入内容仍保留，请点击“刷新今日”重试。";
        return true;
    }

    private void OnTaskSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelection)
        {
            return;
        }

        if (TaskList.SelectedItem is not TodayTaskRow row)
        {
            if (_taskRetainedStale)
            {
                CompleteTaskButton.IsEnabled = false;
            }
            else
            {
                TaskDetailText.Text = "账号或服务器已变更，请重新读取今日任务。";
                CompleteTaskButton.IsEnabled = false;
            }

            return;
        }

        if (IsRetainedReadOnlySelection(_taskRetainedStale, out var retainedMessage))
        {
            TaskDetailText.Text = BuildTaskDetail(row.Task);
            TaskListStateText.Text = retainedMessage;
            CompleteTaskButton.IsEnabled = false;
            return;
        }

        if (_taskUi.CheckWrite(row.Fence, CurrentAccount()) != PlannerFenceFailure.None)
        {
            TaskDetailText.Text = "账号或服务器已变更，请重新读取今日任务。";
            CompleteTaskButton.IsEnabled = false;
            return;
        }

        CompleteTaskButton.IsEnabled = IsOpenTask(row.Task);
        TaskDetailText.Text = BuildTaskDetail(row.Task);
    }

    private void OnEventSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelection)
        {
            return;
        }

        if (EventList.SelectedItem is not TodayEventRow row)
        {
            if (!_eventRetainedStale)
            {
                EventDetailText.Text = "账号或服务器已变更，请重新读取今日日程。";
            }

            return;
        }

        if (IsRetainedReadOnlySelection(_eventRetainedStale, out var retainedMessage))
        {
            EventDetailText.Text = BuildEventDetail(row.Event);
            EventListStateText.Text = retainedMessage;
            return;
        }

        if (_eventUi.CheckWrite(row.Fence, CurrentAccount()) != PlannerFenceFailure.None)
        {
            EventDetailText.Text = "账号或服务器已变更，请重新读取今日日程。";
            return;
        }

        EventDetailText.Text = BuildEventDetail(row.Event);
    }

    private async void OnCreateTask(object sender, RoutedEventArgs e)
    {
        if (TaskPriorityBox.SelectedItem is not int priority)
        {
            TaskCreateStateText.Text = "请选择任务优先级。";
            return;
        }

        if (TaskBookBox.SelectedItem is not TaskBookChoice taskBook)
        {
            TaskCreateStateText.Text = "请先刷新今日任务，再创建任务。";
            return;
        }

        var title = TaskTitleBox.Text;
        if (string.IsNullOrWhiteSpace(title))
        {
            TaskCreateStateText.Text = "任务标题不能为空。";
            return;
        }

        var account = CurrentAccount();
        if (_taskRetainedStale)
        {
            TaskCreateStateText.Text =
                "上次读取的列表已过期；本次操作未发送，输入内容仍保留，请点击“刷新今日”重试。";
            CreateTaskButton.IsEnabled = false;
            return;
        }

        var fenceFailure = _taskUi.CheckWrite(taskBook.Fence, account);
        if (account is null || fenceFailure != PlannerFenceFailure.None)
        {
            TaskCreateStateText.Text = FenceMessage(fenceFailure, "任务");
            CreateTaskButton.IsEnabled = false;
            return;
        }

        var day = _dayStart == default
            ? GetBusinessDayRange(DateTimeOffset.Now).Start
            : _dayStart;
        // day is the Beijing business-day start (04:00 +08:00); 18:00 Beijing on that
        // business day falls 14h later. Convert to the device-local offset for display/API.
        var due = day.AddHours(14).ToOffset(TimeZoneInfo.Local.GetUtcOffset(day.AddHours(14)));
        CreateTaskButton.IsEnabled = false;
        TaskCreateStateText.Text = "正在创建今日任务…";
        try
        {
            var created = await _planner.CreateTaskAsync(
                title,
                priority,
                due,
                calendarId: null,
                taskBook.Id);
            if (_closed || account != CurrentAccount())
            {
                return;
            }

            TaskCreateStateText.Text = $"已创建：{created.Title}";
            TaskTitleBox.Clear();
            await RefreshTasksAsync(account);
        }
        catch (Exception ex)
        {
            if (!_closed && account == CurrentAccount())
            {
                TaskCreateStateText.Text = "创建今日任务失败；标题仍保留。";
                ShowFailure("创建今日任务失败", ex);
            }
        }
        finally
        {
            if (!_closed && account == CurrentAccount()
                && _taskUi.CheckWrite(taskBook.Fence, account) == PlannerFenceFailure.None)
            {
                CreateTaskButton.IsEnabled = true;
            }
        }
    }

    private async void OnCompleteTask(object sender, RoutedEventArgs e)
    {
        if (TaskList.SelectedItem is not TodayTaskRow row
            || !Guid.TryParse(row.Task.Id, out var taskId)
            || !IsOpenTask(row.Task))
        {
            return;
        }

        if (MessageBox.Show(
                this,
                $"把“{row.Task.Title}”标记为已完成？",
                "完成任务",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        var account = CurrentAccount();
        if (_taskRetainedStale)
        {
            TaskListStateText.Text =
                "上次读取的列表已过期；本次操作未发送，输入内容仍保留，请点击“刷新今日”重试。";
            CompleteTaskButton.IsEnabled = false;
            return;
        }

        var fenceFailure = _taskUi.CheckWrite(row.Fence, account);
        if (account is null || fenceFailure != PlannerFenceFailure.None)
        {
            TaskListStateText.Text = FenceMessage(fenceFailure, "任务");
            CompleteTaskButton.IsEnabled = false;
            return;
        }

        CompleteTaskButton.IsEnabled = false;
        TaskListStateText.Text = "正在更新任务…";
        try
        {
            var updated = await _planner.SetTaskCompletedWithReadbackAsync(taskId);
            if (_closed || account != CurrentAccount())
            {
                return;
            }

            if (await RefreshTasksAsync(account))
            {
                TaskListStateText.Text = $"已标记完成：{updated.Title}";
            }
        }
        catch (Exception ex)
        {
            if (!_closed && account == CurrentAccount())
            {
                TaskListStateText.Text = ex is TaskCompletionResultUnknownException
                    ? "完成结果暂时无法确认；请刷新任务列表后核对状态。"
                    : "标记任务完成失败。";
                Services.Logger.Error("今日任务完成操作失败或结果未知。", ex);
                ShowFailure("完成任务失败", ex);
            }
        }
        finally
        {
            if (!_closed && account == CurrentAccount()
                && TaskList.SelectedItem is TodayTaskRow selected
                && _taskUi.CheckWrite(selected.Fence, account) == PlannerFenceFailure.None)
            {
                CompleteTaskButton.IsEnabled = IsOpenTask(selected.Task);
            }
        }
    }

    private void OnOpenPlanner(object sender, RoutedEventArgs e)
        => App.ShowPlannerWindow();

    private void ApplyTaskBooks(IReadOnlyList<TaskBookDto> books, PlannerDataFence fence)
    {
        var prior = (TaskBookBox.SelectedItem as TaskBookChoice)?.Id;
        var choices = new[] { new TaskBookChoice("不指定任务本", null, fence) }
            .Concat(books.Select(book => new TaskBookChoice(
                book.Name,
                Guid.Parse(book.Id),
                fence)))
            .ToArray();
        TaskBookBox.ItemsSource = choices;
        TaskBookBox.SelectedItem = choices.FirstOrDefault(choice => choice.Id == prior)
            ?? choices[0];
    }

    private void ClearTaskUi(string state)
    {
        _taskRetainedStale = false;
        _loadedTasks = [];
        _taskRows = [];
        _showAllTasks = false;
        TaskExpandButton.Visibility = Visibility.Collapsed;
        _suppressSelection = true;
        try
        {
            TaskList.ItemsSource = null;
            TaskList.SelectedItem = null;
            TaskDetailText.Text = "选择任务查看详情。";
            TaskListStateText.Text = state;
            CompleteTaskButton.IsEnabled = false;
            CreateTaskButton.IsEnabled = false;
            TaskBookBox.ItemsSource = new[] { TaskBookChoice.None };
            TaskBookBox.SelectedIndex = 0;
        }
        finally
        {
            _suppressSelection = false;
        }
    }

    private void ClearEventUi(string state)
    {
        _eventRetainedStale = false;
        _suppressSelection = true;
        try
        {
            EventList.ItemsSource = null;
            EventList.SelectedItem = null;
            EventDetailText.Text = "选择日程查看详情。";
            EventListStateText.Text = state;
        }
        finally
        {
            _suppressSelection = false;
        }
    }

    private PlannerAccountIdentity? CurrentAccount()
    {
        if (!_auth.IsAuthenticated || string.IsNullOrWhiteSpace(_auth.CurrentUserId))
        {
            return null;
        }

        return new PlannerAccountIdentity(_auth.CurrentUserId, _api.CurrentBaseUrl);
    }

    private static string FenceMessage(PlannerFenceFailure failure, string resource)
        => failure switch
        {
            PlannerFenceFailure.NoAccount => $"登录状态已失效；本次{resource}操作未发送，输入内容仍保留。",
            PlannerFenceFailure.AccountChanged =>
                $"账号或服务器已切换；本次{resource}操作未发送，输入内容仍保留，请重新读取。",
            _ => $"{resource}列表已过期；本次操作未发送，输入内容仍保留，请重新读取。",
        };

    private void ShowFailure(string title, Exception exception)
    {
        var message = exception is HttpRequestException
            ? "无法连接服务器。请检查网络、服务器地址与登录状态。"
            : exception.Message;
        if (FailureDialog is { } show)
        {
            show(title, message);
            return;
        }

        MessageBox.Show(this, message, title, MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    internal Action<string, string>? FailureDialog { get; set; }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        _api.ExternalScopeChanged -= OnExternalScopeChanged;
        _taskUi.Invalidate();
        _eventUi.Invalidate();
    }

    private void OnExternalScopeChanged()
    {
        _taskUi.Invalidate();
        _eventUi.Invalidate();
        if (_closed)
        {
            return;
        }

        Dispatcher.BeginInvoke(() =>
        {
            if (_closed)
            {
                return;
            }

            ClearTaskUi("账号或服务器已变更，请重新读取今日任务；未发送的输入内容仍保留。");
            ClearEventUi("账号或服务器已变更，请重新读取今日日程。");
            TaskSummaryText.Text = "今日任务：未读取";
            EventSummaryText.Text = "今日日程：未读取";
            TodayStateText.Text = "账号或服务器已变更，请点击“刷新今日”。";
        });
    }

    // WO-M05-WINDOWS-TODAY: Beijing (Asia/Shanghai) business day [04:00, next-day 04:00).
    // Device-local date/offset never changes attribution; displayed item times are untouched.
    internal static (DateTimeOffset Start, DateTimeOffset End) GetBusinessDayRange(DateTimeOffset now)
    {
        var businessDate = BusinessDayUtils.GetBusinessDate(now);
        var start = BusinessDayUtils.GetBusinessDayStart(businessDate);
        var end = BusinessDayUtils.GetBusinessDayStart(businessDate.AddDays(1));
        return (start, end);
    }

    internal static bool IsOpenTask(TaskResponse task)
        => !string.Equals(task.Status, "COMPLETED", StringComparison.Ordinal)
           && !string.Equals(task.Status, "CANCELLED", StringComparison.Ordinal);

    internal static IReadOnlyList<TaskResponse> SelectOpenTasks(
        IEnumerable<TaskResponse> tasks,
        DateTimeOffset dayStart,
        DateTimeOffset dayEnd,
        DateTimeOffset now,
        TodayTaskSortMode sortMode)
    {
        var matchingTasks = tasks
            .Where(IsOpenTask)
            .Where(task => IsInTodayOrOverdue(task, dayStart, dayEnd, now))
            .GroupBy(task => task.Id, StringComparer.Ordinal)
            .Select(group => group.First());

        return sortMode switch
        {
            TodayTaskSortMode.Priority => matchingTasks
                .OrderByDescending(task => task.Priority)
                .ThenBy(task => task.Due ?? DateTimeOffset.MaxValue)
                .ThenBy(task => task.Id, StringComparer.Ordinal)
                .ToArray(),
            _ => matchingTasks
                .OrderBy(task => task.Due ?? DateTimeOffset.MaxValue)
                .ThenByDescending(task => task.Priority)
                .ThenBy(task => task.Id, StringComparer.Ordinal)
                .ToArray(),
        };
    }

    internal static IReadOnlyList<T> SelectTaskPreview<T>(IReadOnlyList<T> sortedTasks, bool showAll)
        => showAll ? sortedTasks : sortedTasks.Take(TaskPreviewLimit).ToArray();

    private static bool IsInTodayOrOverdue(
        TaskResponse task,
        DateTimeOffset dayStart,
        DateTimeOffset dayEnd,
        DateTimeOffset now)
        => (task.DtStart is { } start && start >= dayStart && start < dayEnd)
           || (task.Due is { } due
               && ((due >= dayStart && due < dayEnd) || due < now));

    private static TodayTaskSortMode ParseTaskSortMode(string? value)
        => Enum.TryParse<TodayTaskSortMode>(value, ignoreCase: true, out var mode)
            && mode is TodayTaskSortMode.Due or TodayTaskSortMode.Priority
            ? mode
            : TodayTaskSortMode.Due;

    private static string TaskSortLabel(TodayTaskSortMode mode)
        => mode == TodayTaskSortMode.Priority ? "优先级" : "截止时间";

    private void SaveTaskSortMode(TodayTaskSortMode mode)
    {
        if (_taskSortPreferencesOverride is not null)
        {
            _taskSortPreferencesOverride.TodayTaskSortMode = mode.ToString();
            return;
        }

        var preferences = DaemonConfig.Load();
        preferences.TodayTaskSortMode = mode.ToString();
        if (!preferences.TrySave(out var error))
        {
            Services.Logger.Warn($"保存今日任务排序方式失败：{error}");
        }
    }

    private void RebuildTaskRows(string? selectedTaskId)
    {
        var now = DateTimeOffset.Now;
        _loadedTasks = SelectOpenTasks(
            _loadedTasks, _dayStart, _dayEnd, now, _taskSortMode);
        _taskRows = _loadedTasks
            .Select(item => new TodayTaskRow(item, _taskFence, now))
            .ToArray();
        ApplyTaskRows(selectedTaskId);
    }

    private void ApplyTaskRows(string? selectedTaskId)
    {
        var visibleRows = SelectTaskPreview(_taskRows, _showAllTasks).ToArray();
        _suppressSelection = true;
        try
        {
            TaskList.ItemsSource = visibleRows;
            var restoredIndex = FindRestoredSelectionIndex(
                visibleRows, row => row.Task.Id, selectedTaskId);
            TaskList.SelectedItem = restoredIndex >= 0 ? visibleRows[restoredIndex] : null;
            TaskDetailText.Text = restoredIndex >= 0
                ? BuildTaskDetail(visibleRows[restoredIndex].Task)
                : "选择任务查看详情。";
            CompleteTaskButton.IsEnabled = !_taskRetainedStale
                && restoredIndex >= 0
                && IsOpenTask(visibleRows[restoredIndex].Task);
        }
        finally
        {
            _suppressSelection = false;
        }

        var overdueCount = _taskRows.Count(row => row.IsOverdue);
        TaskSummaryText.Text = overdueCount == 0
            ? $"今日任务：{_taskRows.Length} 个待办"
            : $"今日任务：{_taskRows.Length} 个待办 · {overdueCount} 个逾期";
        TaskExpandButton.Visibility = _taskRows.Length > TaskPreviewLimit
            ? Visibility.Visible
            : Visibility.Collapsed;
        TaskExpandButton.Content = _showAllTasks
            ? "收起"
            : $"展开全部（{_taskRows.Length}）";
        TaskListStateText.Text = _taskRows.Length == 0
            ? "今天没有待办任务。可以在下方快速新建一个今日任务。"
            : _taskRows.Length > TaskPreviewLimit && !_showAllTasks
                ? $"显示前 {TaskPreviewLimit} 项，共 {_taskRows.Length} 项待办。"
                : $"今天有 {_taskRows.Length} 个待办任务。";
    }

    private static string FormatEventTime(EventResponse item)
    {
        if (item.IsAllDay)
        {
            var end = item.DtEnd.ToLocalTime().AddDays(-1);
            return item.DtStart.ToLocalTime().Date == end.Date
                ? $"{item.DtStart.ToLocalTime():yyyy-MM-dd} · 全天"
                : $"{item.DtStart.ToLocalTime():yyyy-MM-dd} 至 {end:yyyy-MM-dd} · 全天";
        }

        return $"{item.DtStart.ToLocalTime():HH:mm} - {item.DtEnd.ToLocalTime():HH:mm}";
    }

    private static string FormatOptional(DateTimeOffset? value)
        => value is null ? "无" : value.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    private static string Fallback(string? value)
        => string.IsNullOrWhiteSpace(value) ? "无" : value;

    private static string StatusLabel(string status) => status switch
    {
        "NEEDS-ACTION" => "待处理",
        "IN-PROCESS" => "进行中",
        "COMPLETED" => "已完成",
        "CANCELLED" => "已取消",
        _ => status,
    };

    internal enum TodayTaskSortMode
    {
        Due,
        Priority,
    }

    private sealed record TaskBookChoice(
        string Label,
        Guid? Id,
        PlannerDataFence Fence)
    {
        public static TaskBookChoice None { get; } = new(
            "不指定任务本",
            null,
            default);
        public override string ToString() => Label;
    }

    private sealed class TodayTaskRow(
        TaskResponse item,
        PlannerDataFence fence,
        DateTimeOffset now)
    {
        public TaskResponse Task { get; } = item;
        public PlannerDataFence Fence { get; } = fence;
        public bool IsOverdue => Task.Due is { } due && due < now;
        public string DisplayTitle => IsOverdue ? $"{Task.Title} · 逾期" : Task.Title;
        public string Subtitle =>
            $"{StatusLabel} · 到期 {FormatOptional(Task.Due)} · 优先级 {Task.Priority}";
        public string StatusLabel => NativeTodayWindow.StatusLabel(Task.Status);
        public System.Windows.Media.Brush StatusBrush => Task.Status switch
        {
            "COMPLETED" => new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(20, 184, 166)),
            "IN-PROCESS" => new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(37, 99, 235)),
            "CANCELLED" => new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(100, 116, 139)),
            _ => new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(245, 158, 11)),
        };
    }

    private sealed class TodayEventRow(EventResponse item, PlannerDataFence fence)
    {
        public EventResponse Event { get; } = item;
        public PlannerDataFence Fence { get; } = fence;
        public string Label => Event.Title;
        public string Subtitle =>
            $"{FormatEventTime(Event)} · {Fallback(Event.Location)}";
    }
}
