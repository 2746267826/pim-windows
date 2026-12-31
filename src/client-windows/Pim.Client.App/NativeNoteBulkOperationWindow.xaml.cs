using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Controls;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;
using Pim.Client.Core.Services.Notes;

namespace Pim.Client.App;

public partial class NativeNoteBulkOperationWindow : Window
{
    private readonly ApiClient _api;
    private readonly IReadOnlyList<NativeNoteFolderDto> _folders;
    private readonly NativeNoteBulkWorkspaceState _workspace;
    private readonly Func<bool> _canUseServer;
    private readonly CancellationToken _scopeCancellationToken;
    private readonly CancellationTokenRegistration _scopeCancellationRegistration;
    private readonly Func<NativeNoteBulkWorkspaceState, Task> _persist;
    private readonly Func<NativeNoteBulkReceiptDto, Task> _receiptApplied;
    private readonly ObservableCollection<NativeNoteBulkTargetOption> _targetOptions = [];
    private readonly ObservableCollection<NativeNoteBulkOperationRow> _rows = [];
    private readonly Dictionary<Guid, NativeNoteFolderDto> _folderById;
    private List<NativeNoteBulkItem> _draftItems;
    private NativeNoteBulkOperationState? _operation;
    private NativeNoteBulkPreviewDto? _preview;
    private string _action;
    private Guid? _targetFolderId;
    private bool _busy;
    private bool _updatingTarget;
    private bool _isEditingDraft;

    internal NativeNoteBulkOperationWindow(
        ApiClient api,
        IReadOnlyList<NativeNoteFolderDto> folders,
        NativeNoteBulkWorkspaceState workspace,
        Func<bool> canUseServer,
        CancellationToken scopeCancellationToken,
        IReadOnlyList<NativeNoteBulkItem> selectedItems,
        string action,
        Func<NativeNoteBulkWorkspaceState, Task> persist,
        Func<NativeNoteBulkReceiptDto, Task> receiptApplied)
    {
        InitializeComponent();
        _api = api;
        _folders = folders;
        _workspace = workspace;
        _canUseServer = canUseServer;
        _scopeCancellationToken = scopeCancellationToken;
        _persist = persist;
        _receiptApplied = receiptApplied;
        _folderById = folders
            .Select(folder => (Folder: folder, Parsed: Guid.TryParse(folder.FolderId, out var id) ? id : Guid.Empty))
            .Where(value => value.Parsed != Guid.Empty)
            .GroupBy(value => value.Parsed)
            .ToDictionary(group => group.Key, group => group.First().Folder);
        _operation = workspace.Operation;
        _action = _operation?.Action ?? action;
        _isEditingDraft = _operation is null;
        _draftItems = (_operation?.Attempts.LastOrDefault()?.Request.Items ?? selectedItems)
            .Select(CloneItem)
            .ToList();
        _targetFolderId = Guid.TryParse(_operation?.TargetFolderId, out var targetId)
            ? targetId
            : null;

        TargetFolderBox.ItemsSource = _targetOptions;
        ItemsList.ItemsSource = _rows;
        Loaded += OnWindowLoaded;
        Closing += OnWindowClosing;
        Closed += OnWindowClosed;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        _scopeCancellationRegistration = scopeCancellationToken.Register(
            () => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (IsVisible) Close();
            })));
        RefreshTargets();
        RefreshControls();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        _scopeCancellationRegistration.Dispose();
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
        => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!IsVisible) return;
            if (!CanUseServer())
            {
                if (_isEditingDraft) _preview = null;
                StatusText.Text = "网络不可用，批量操作已暂停。恢复网络后可重新核对范围或查询回执。";
            }
            RefreshControls();
        }));

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (!_busy || _scopeCancellationToken.IsCancellationRequested) return;
        e.Cancel = true;
        StatusText.Text = "服务器请求正在进行，请等待结果或中断提示后再关闭窗口。";
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnWindowLoaded;
        if (_operation?.Attempts.LastOrDefault() is { } latest)
        {
            if (latest.Receipt is not null) RefreshReceiptRows(latest);
            if (latest.Receipt is null
                || latest.Receipt.Status == NativeNoteBulkReceiptStatus.processing)
            {
                await LookupReceiptAsync();
            }
            return;
        }

        if (_operation is not null)
        {
            _operation = null;
            _workspace.Operation = null;
            _isEditingDraft = true;
        }
        await LoadPreviewAsync();
    }

    private async Task LoadPreviewAsync()
    {
        if (!_isEditingDraft) return;
        if (!CanUseServer())
        {
            _preview = null;
            StatusText.Text = "网络不可用，批量操作已暂停。恢复网络后可重新核对范围。";
            RefreshControls();
            return;
        }
        if (_draftItems.Count == 0)
        {
            StatusText.Text = "当前没有可预览项目。";
            RefreshControls();
            return;
        }

        SetBusy(true, "正在向服务器核对范围、路径和录音状态…");
        try
        {
            var response = await _api.PreviewNativeNoteBulkAsync(
                BuildPreviewRequest(),
                _scopeCancellationToken);
            var preview = RequireData(response?.Code ?? -1, response?.Message, response?.Data);
            if (!CanUseServer())
            {
                _preview = null;
                StatusText.Text = "网络不可用，批量操作已暂停。恢复网络后可重新核对范围。";
                return;
            }
            _preview = preview;
            _rows.Clear();
            foreach (var item in preview.Items) _rows.Add(FromPreview(item));
            StatusText.Text = BuildPreviewStatus(preview);
        }
        catch (Exception exception)
        {
            _preview = null;
            StatusText.Text = "批量范围核对失败：" + CloudNoteErrorMessage.Describe(exception);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private NativeNoteBulkPreviewRequest BuildPreviewRequest()
    {
        var items = _draftItems.Select(CloneItem).ToList();
        foreach (var row in _rows.Where(row => row.Kind == "folder"))
        {
            var item = items.FirstOrDefault(candidate => candidate.Kind == "folder" && candidate.Id == row.Id);
            if (item is not null) item.NewName = string.IsNullOrWhiteSpace(row.NewName) ? null : row.NewName.Trim();
        }

        _draftItems = items;
        return new NativeNoteBulkPreviewRequest
        {
            Action = _action,
            Items = items,
            TargetFolderId = _action == "move" ? _targetFolderId?.ToString("D") : null,
        };
    }

    private async void OnPreviewClick(object sender, RoutedEventArgs e)
        => await LoadPreviewAsync();

    private void OnTargetFolderChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingTarget || TargetFolderBox.SelectedItem is not NativeNoteBulkTargetOption option) return;
        _targetFolderId = option.FolderId;
        _preview = null;
        StatusText.Text = "目标已更改，请重新预览。";
        RefreshControls();
    }

    private async void OnExecuteClick(object sender, RoutedEventArgs e)
    {
        if (!_isEditingDraft || _preview is null || _busy || !CanUseServer()) return;
        var shownToken = _preview.PreviewToken;
        await LoadPreviewAsync();
        if (_preview is null) return;
        if (!string.Equals(shownToken, _preview.PreviewToken, StringComparison.Ordinal))
        {
            StatusText.Text = "服务器范围或目标已变化。请检查最新预览后再次确认。";
            RefreshControls();
            return;
        }
        if (!_preview.CanSubmit) return;

        var actionText = _action == "move" ? "移动" : "回收";
        var confirmation = _action == "move"
            ? $"将按预览移动 { _preview.FolderCount } 个文件夹和 { _preview.NoteCount } 篇笔记。继续吗？"
            : $"将按预览回收 { _preview.FolderCount } 个文件夹和 { _preview.NoteCount } 篇笔记。正在录音的根项目会由服务器拒绝。继续吗？";
        if (MessageBox.Show(this, confirmation, $"批量{actionText}", MessageBoxButton.YesNo, MessageBoxImage.Warning)
            != MessageBoxResult.Yes)
        {
            return;
        }

        await ExecuteAttemptAsync(_preview);
    }

    private async Task ExecuteAttemptAsync(NativeNoteBulkPreviewDto preview)
    {
        var operation = _operation ?? new NativeNoteBulkOperationState
        {
            Action = _action,
            OperationId = Guid.NewGuid().ToString("D"),
            TargetFolderId = _targetFolderId?.ToString("D"),
        };
        var attemptRequest = new NativeNoteBulkExecuteRequest
        {
            Action = _action,
            AttemptId = Guid.NewGuid().ToString("D"),
            Items = _draftItems.Select(CloneItem).ToList(),
            OperationId = operation.OperationId,
            PreviewToken = preview.PreviewToken,
            TargetFolderId = _action == "move" ? _targetFolderId?.ToString("D") : null,
        };
        var hadOperation = _operation is not null;
        var attempt = new NativeNoteBulkAttemptState
        {
            Request = new NativeNoteBulkExecuteRequest
            {
                Action = attemptRequest.Action,
                AttemptId = attemptRequest.AttemptId,
                Items = attemptRequest.Items.Select(CloneItem).ToList(),
                OperationId = attemptRequest.OperationId,
                PreviewToken = string.Empty,
                TargetFolderId = attemptRequest.TargetFolderId,
            },
        };
        operation.Attempts.Add(attempt);
        _operation = operation;
        _workspace.Operation = operation;
        _isEditingDraft = false;
        operation.TargetFolderId = attemptRequest.TargetFolderId;
        SetBusy(true, "正在保存操作编号和尝试编号…");
        try
        {
            await _persist(_workspace);
        }
        catch (Exception exception)
        {
            operation.Attempts.Remove(attempt);
            if (!hadOperation)
            {
                _operation = null;
                _workspace.Operation = null;
            }
            _isEditingDraft = true;
            StatusText.Text = "尝试编号保存失败，服务器未收到该批量请求。" + CloudNoteErrorMessage.Describe(exception);
            SetBusy(false);
            return;
        }

        if (!CanUseServer())
        {
            StatusText.Text = "账号或网络已切换，尝试编号已保存，后续可在原账号下查询回执。";
            SetBusy(false);
            return;
        }

        SetBusy(true, "正在提交批量操作，操作编号和尝试编号已保存…");
        try
        {
            var response = await _api.ExecuteNativeNoteBulkAsync(
                attemptRequest,
                _scopeCancellationToken);
            await SaveReceiptAsync(attempt, RequireData(response?.Code ?? -1, response?.Message, response?.Data));
        }
        catch (Exception exception)
        {
            if (_scopeCancellationToken.IsCancellationRequested)
            {
                StatusText.Text = "账号或服务器范围已切换。原尝试编号已保存，回到原账号后可查询回执。";
                RefreshControls();
                return;
            }

            attempt.LookupState = "pending";
            attempt.LookupMessage = "提交结果尚未核实。请查询服务器回执后再决定下一步。";
            var persistenceError = await TryPersistWorkspaceAsync();
            StatusText.Text = attempt.LookupMessage + " " + CloudNoteErrorMessage.Describe(exception);
            RefreshReceiptRows(attempt);
            if (persistenceError is not null)
                StatusText.Text += " 本地状态保存失败：" + persistenceError;
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnRetryFailedClick(object sender, RoutedEventArgs e)
    {
        var latest = _operation?.Attempts.LastOrDefault();
        if (_operation is null || latest?.Receipt?.Status != NativeNoteBulkReceiptStatus.completed || !CanUseServer()) return;
        var failedIds = latest.Receipt.Items
            .Where(item => item.Status == NativeNoteBulkResultStatus.failed)
            .Select(item => (item.Kind, item.Id))
            .ToHashSet();
        _draftItems = latest.Request.Items
            .Where(item => failedIds.Contains((item.Kind, item.Id)))
            .Select(CloneItem)
            .ToList();
        _action = _operation.Action;
        _isEditingDraft = true;
        _targetFolderId = Guid.TryParse(_operation.TargetFolderId, out var targetId) ? targetId : null;
        _preview = null;
        _rows.Clear();
        RefreshTargets();
        await LoadPreviewAsync();
        if (_preview is not null)
            StatusText.Text = "只保留了上次回执中明确失败的根项目。请核对最新预览后确认重试。";
    }

    private async void OnReviewClick(object sender, RoutedEventArgs e)
    {
        var latest = _operation?.Attempts.LastOrDefault();
        if (latest?.Receipt?.Status != NativeNoteBulkReceiptStatus.stale) return;
        _draftItems = latest.Request.Items.Select(CloneItem).ToList();
        _action = latest.Request.Action;
        _isEditingDraft = true;
        _targetFolderId = Guid.TryParse(latest.Request.TargetFolderId, out var targetId) ? targetId : null;
        _preview = null;
        _rows.Clear();
        RefreshTargets();
        await LoadPreviewAsync();
        if (_preview is not null)
            StatusText.Text = "已载入原尝试的根项目。请核对最新范围后再执行新的尝试。";
    }

    private async void OnLookupClick(object sender, RoutedEventArgs e)
        => await LookupReceiptAsync();

    private async Task LookupReceiptAsync()
    {
        var attempt = _operation?.Attempts.LastOrDefault();
        if (attempt is null
            || _busy
            || attempt.Receipt is { Status: not NativeNoteBulkReceiptStatus.processing }) return;
        if (!CanUseServer())
        {
            StatusText.Text = "网络不可用，暂时无法查询批量回执。";
            RefreshControls();
            return;
        }

        SetBusy(true, "正在查询原尝试的服务器回执…");
        try
        {
            var response = await _api.GetNativeNoteBulkReceiptAsync(
                Guid.Parse(attempt.Request.OperationId),
                Guid.Parse(attempt.Request.AttemptId),
                _scopeCancellationToken);
            await SaveReceiptAsync(attempt, RequireData(response?.Code ?? -1, response?.Message, response?.Data));
        }
        catch (Exception exception)
        {
            if (_scopeCancellationToken.IsCancellationRequested)
            {
                StatusText.Text = "账号或服务器范围已切换。原尝试回执可在原账号下继续查询。";
                RefreshControls();
                return;
            }

            var notFound = exception is HttpRequestException { StatusCode: HttpStatusCode.NotFound };
            attempt.LookupState = notFound ? "not-found" : "error";
            attempt.LookupMessage = notFound
                ? "服务器暂未找到该尝试回执。可再次查询，或关闭未记录尝试以阻止迟到请求执行。"
                : "回执查询失败，原尝试仍待核实。";
            var persistenceError = await TryPersistWorkspaceAsync();
            StatusText.Text = attempt.LookupMessage + " " + CloudNoteErrorMessage.Describe(exception);
            RefreshReceiptRows(attempt);
            if (persistenceError is not null)
                StatusText.Text += " 本地状态保存失败：" + persistenceError;
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnCloseAttemptClick(object sender, RoutedEventArgs e)
    {
        var attempt = _operation?.Attempts.LastOrDefault();
        if (attempt is null
            || attempt.Receipt is not null
            || attempt.LookupState != "not-found"
            || !CanUseServer()) return;
        var result = MessageBox.Show(
            this,
            "服务器将用关闭回执为该尝试设置执行围栏。以后到达的同一尝试请求不会执行。继续吗？",
            "关闭未记录尝试",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (result != MessageBoxResult.Yes) return;

        SetBusy(true, "正在请求服务器关闭未记录尝试…");
        try
        {
            var response = await _api.CloseNativeNoteBulkAttemptAsync(
                Guid.Parse(attempt.Request.OperationId),
                Guid.Parse(attempt.Request.AttemptId),
                _scopeCancellationToken);
            await SaveReceiptAsync(attempt, RequireData(response?.Code ?? -1, response?.Message, response?.Data));
        }
        catch (Exception exception)
        {
            if (_scopeCancellationToken.IsCancellationRequested)
            {
                StatusText.Text = "账号或服务器范围已切换。回到原账号后可查询关闭结果。";
                RefreshControls();
                return;
            }

            attempt.LookupState = "error";
            attempt.LookupMessage = "关闭尝试未得到确认，原尝试仍待核实。";
            StatusText.Text = attempt.LookupMessage + " " + CloudNoteErrorMessage.Describe(exception);
            var persistenceError = await TryPersistWorkspaceAsync();
            if (persistenceError is not null)
                StatusText.Text += " 本地状态保存失败：" + persistenceError;
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task SaveReceiptAsync(NativeNoteBulkAttemptState attempt, NativeNoteBulkReceiptDto receipt)
    {
        attempt.Receipt = receipt;
        attempt.LookupState = null;
        attempt.LookupMessage = null;
        _isEditingDraft = false;
        if (receipt.Status == NativeNoteBulkReceiptStatus.completed)
        {
            var done = receipt.Items
                .Where(item => item.Status is NativeNoteBulkResultStatus.succeeded or NativeNoteBulkResultStatus.unchanged)
                .Select(item => (item.Kind, Guid.TryParse(item.Id, out var id) ? id : Guid.Empty))
                .Where(item => item.Item2 != Guid.Empty);
            var remaining = new NativeNoteBulkSelection();
            remaining.Load(_workspace.Selection, _workspace.SelectionCoverage);
            remaining.Remove(done);
            _workspace.Selection = remaining.Snapshot();
            _workspace.SelectionCoverage = remaining.SnapshotCoverage();
        }

        RefreshReceiptRows(attempt);
        var persistenceError = await TryPersistWorkspaceAsync();
        if (persistenceError is not null)
        {
            StatusText.Text = $"服务器已返回回执（{ReceiptStatus(receipt.Status)}），但本地保存失败：{persistenceError}。当前窗口仍保留回执，可重新查询确认。";
            RefreshControls();
            return;
        }

        var refreshError = await TryApplyReceiptAsync(receipt);
        StatusText.Text = ReceiptStatus(receipt.Status);
        if (refreshError is not null)
            StatusText.Text += " 笔记列表刷新失败：" + refreshError;
    }

    private async Task<string?> TryPersistWorkspaceAsync()
    {
        try
        {
            await _persist(_workspace);
            return null;
        }
        catch (Exception exception)
        {
            return CloudNoteErrorMessage.Describe(exception);
        }
    }

    private async Task<string?> TryApplyReceiptAsync(NativeNoteBulkReceiptDto receipt)
    {
        if (!CanUseServer()) return null;
        try
        {
            await _receiptApplied(receipt);
            return null;
        }
        catch (Exception exception)
        {
            return CloudNoteErrorMessage.Describe(exception);
        }
    }

    private void RefreshReceiptRows(NativeNoteBulkAttemptState attempt)
    {
        _rows.Clear();
        if (attempt.Receipt is { } receipt)
        {
            foreach (var item in receipt.Items)
            {
                var requestItem = attempt.Request.Items.FirstOrDefault(candidate =>
                    candidate.Kind == item.Kind && candidate.Id == item.Id);
                var title = ResolveItemTitle(item.Kind, item.Id, requestItem?.NewName);
                _rows.Add(new NativeNoteBulkOperationRow
                {
                    Id = item.Id,
                    Kind = item.Kind,
                    Title = title,
                    DetailText = item.Id,
                    StatusText = ResultStatus(item.Status),
                    Message = item.Message ?? string.Empty,
                    RenameVisibility = Visibility.Collapsed,
                });
            }

            StatusText.Text = ReceiptStatus(receipt.Status);
        }
        else
        {
            _rows.Clear();
            StatusText.Text = attempt.LookupMessage ?? "原尝试待核实。";
        }

        RefreshControls();
    }

    private void RefreshTargets()
    {
        var selectedFolders = _draftItems
            .Where(item => item.Kind == "folder" && Guid.TryParse(item.Id, out _))
            .Select(item => Guid.Parse(item.Id))
            .ToHashSet();
        _targetOptions.Clear();
        _targetOptions.Add(new NativeNoteBulkTargetOption(null, "根目录"));
        foreach (var folder in _folders.OrderBy(FolderPathLabel, StringComparer.OrdinalIgnoreCase))
        {
            if (!Guid.TryParse(folder.FolderId, out var id)
                || selectedFolders.Any(selected => id == selected || IsDescendant(id, selected)))
            {
                continue;
            }
            _targetOptions.Add(new NativeNoteBulkTargetOption(id, FolderPathLabel(folder)));
        }

        _updatingTarget = true;
        var selectedOption = _targetOptions.FirstOrDefault(option => option.FolderId == _targetFolderId);
        if (selectedOption is null)
        {
            selectedOption = _targetOptions[0];
            _targetFolderId = null;
        }
        TargetFolderBox.SelectedItem = selectedOption;
        _updatingTarget = false;
    }

    private bool IsDescendant(Guid candidateId, Guid parentId)
    {
        var visited = new HashSet<Guid>();
        var current = candidateId;
        while (_folderById.TryGetValue(current, out var folder)
            && Guid.TryParse(folder.ParentFolderId, out var next)
            && visited.Add(current))
        {
            if (next == parentId) return true;
            current = next;
        }
        return false;
    }

    private string FolderPathLabel(NativeNoteFolderDto folder)
    {
        var names = new List<string> { folder.Name };
        var visited = new HashSet<Guid>();
        var current = folder;
        while (Guid.TryParse(current.ParentFolderId, out var parentId)
            && visited.Add(parentId)
            && _folderById.TryGetValue(parentId, out var parent))
        {
            names.Insert(0, parent.Name);
            current = parent;
        }
        return string.Join(" / ", names);
    }

    private string ResolveItemTitle(string kind, string id, string? newName)
    {
        if (kind == "folder" && Guid.TryParse(id, out var folderId) && _folderById.TryGetValue(folderId, out var folder))
            return newName is { Length: > 0 } ? $"文件夹 · {folder.Name} → {newName}" : $"文件夹 · {folder.Name}";
        return kind == "note" ? "笔记" : "文件夹";
    }

    private NativeNoteBulkOperationRow FromPreview(NativeNoteBulkPreviewItemDto item)
    {
        var path = item.Path.Count == 0 ? "根目录" : string.Join(" / ", item.Path.Select(segment => segment.Name));
        var count = item.Kind == "folder"
            ? $"{item.FolderCount} 个文件夹 · {item.NoteCount} 篇笔记"
            : "笔记";
        return new NativeNoteBulkOperationRow
        {
            Id = item.Id,
            Kind = item.Kind,
            Title = item.Name,
            DetailText = $"{path} · {count}",
            StatusText = PreviewStatus(item.Status),
            Message = item.Message ?? string.Empty,
            NewName = item.NewName ?? string.Empty,
            RenameVisibility = _action == "move" && item.Kind == "folder" ? Visibility.Visible : Visibility.Collapsed,
        };
    }

    private static string BuildPreviewStatus(NativeNoteBulkPreviewDto preview)
    {
        var summary = $"服务器确认 {preview.FolderCount} 个文件夹和 {preview.NoteCount} 篇笔记。";
        if (preview.Message is { Length: > 0 }) summary += " " + preview.Message;
        if (preview.Items.Any(item => item.Status == NativeNoteBulkPreviewStatus.recording))
            summary += " 正在录音的根项目将在回执中标记失败。";
        if (preview.Items.Any(item => item.Status is NativeNoteBulkPreviewStatus.rename or NativeNoteBulkPreviewStatus.unavailable))
            summary += " 请处理名称冲突或不可用项目后重新预览。";
        return summary;
    }

    private static string PreviewStatus(NativeNoteBulkPreviewStatus status)
        => status switch
        {
            NativeNoteBulkPreviewStatus.ready => "可执行",
            NativeNoteBulkPreviewStatus.unchanged => "无需移动",
            NativeNoteBulkPreviewStatus.rename => "名称冲突",
            NativeNoteBulkPreviewStatus.unavailable => "不可用",
            NativeNoteBulkPreviewStatus.recording => "正在录音",
            _ => status.ToString(),
        };

    private static string ResultStatus(NativeNoteBulkResultStatus status)
        => status switch
        {
            NativeNoteBulkResultStatus.succeeded => "已完成",
            NativeNoteBulkResultStatus.unchanged => "未更改",
            NativeNoteBulkResultStatus.failed => "失败",
            NativeNoteBulkResultStatus.processing => "处理中",
            _ => status.ToString(),
        };

    private static string ReceiptStatus(NativeNoteBulkReceiptStatus status)
        => status switch
        {
            NativeNoteBulkReceiptStatus.completed => "服务器已返回最终回执。仅失败根项目可重试。",
            NativeNoteBulkReceiptStatus.processing => "服务器仍在处理回收任务。可再次查询回执。",
            NativeNoteBulkReceiptStatus.stale => "提交时范围或目标已变化。请重新核对最新范围。",
            NativeNoteBulkReceiptStatus.closed => "服务器已关闭该尝试，迟到的同一尝试请求会被拦截。",
            _ => status.ToString(),
        };

    private static T RequireData<T>(int code, string? message, T? data)
        where T : class
    {
        if (code != 0) throw new InvalidOperationException(string.IsNullOrWhiteSpace(message) ? "服务器批量操作失败。" : message);
        return data ?? throw new InvalidDataException("服务器没有返回批量操作数据。");
    }

    private static NativeNoteBulkItem CloneItem(NativeNoteBulkItem item)
        => new() { Kind = item.Kind, Id = item.Id, NewName = item.NewName };

    private bool CanUseServer()
    {
        if (_scopeCancellationToken.IsCancellationRequested) return false;
        try { return NetworkInterface.GetIsNetworkAvailable() && _canUseServer(); }
        catch { return false; }
    }

    private void SetBusy(bool busy, string? status = null)
    {
        _busy = busy;
        if (status is not null) StatusText.Text = status;
        RefreshControls();
    }

    private void RefreshControls()
    {
        var online = CanUseServer();
        var latest = _operation?.Attempts.LastOrDefault();
        var receipt = latest?.Receipt;
        var isReceiptView = latest is not null;
        var hasFailed = receipt?.Status == NativeNoteBulkReceiptStatus.completed
            && receipt.Items.Any(item => item.Status == NativeNoteBulkResultStatus.failed);
        TitleText.Text = _action == "move" ? "批量移动" : "批量回收";
        DescriptionText.Text = !_isEditingDraft && isReceiptView
            ? "回执按每个根项目记录服务器结果。未确认的尝试会保留原编号。"
            : "服务器会按完整文件夹子树、当前成员和目标目录生成预览。";
        TargetPanel.Visibility = _action == "move" ? Visibility.Visible : Visibility.Collapsed;
        PreviewButton.Visibility = _isEditingDraft ? Visibility.Visible : Visibility.Collapsed;
        PreviewButton.IsEnabled = _isEditingDraft && online && !_busy && _draftItems.Count > 0;
        ExecuteButton.Visibility = _isEditingDraft ? Visibility.Visible : Visibility.Collapsed;
        ExecuteButton.IsEnabled = _isEditingDraft && online && !_busy && _preview?.CanSubmit == true;
        RetryFailedButton.Visibility = !_isEditingDraft && hasFailed ? Visibility.Visible : Visibility.Collapsed;
        RetryFailedButton.IsEnabled = online && !_busy && hasFailed;
        ReviewButton.Visibility = !_isEditingDraft && receipt?.Status == NativeNoteBulkReceiptStatus.stale
                ? Visibility.Visible
                : Visibility.Collapsed;
        ReviewButton.IsEnabled = !_isEditingDraft
            && online
            && !_busy
            && receipt?.Status == NativeNoteBulkReceiptStatus.stale;
        LookupButton.Visibility = !_isEditingDraft
            && (latest is not null && receipt is null
                || receipt?.Status == NativeNoteBulkReceiptStatus.processing)
                ? Visibility.Visible
                : Visibility.Collapsed;
        LookupButton.IsEnabled = online && !_busy;
        CloseAttemptButton.Visibility = !_isEditingDraft
            && latest?.LookupState == "not-found"
            && receipt is null
            ? Visibility.Visible
            : Visibility.Collapsed;
        CloseAttemptButton.IsEnabled = online && !_busy;
        TargetFolderBox.IsEnabled = _isEditingDraft && online && !_busy && _action == "move";
        CloseButton.IsEnabled = !_busy;
    }
}

internal sealed record NativeNoteBulkTargetOption(Guid? FolderId, string Label);

internal sealed class NativeNoteBulkOperationRow : INotifyPropertyChanged
{
    private string _newName = string.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;
    public required string Id { get; init; }
    public required string Kind { get; init; }
    public required string Title { get; init; }
    public required string DetailText { get; init; }
    public required string StatusText { get; init; }
    public required string Message { get; init; }
    public required Visibility RenameVisibility { get; init; }

    public string NewName
    {
        get => _newName;
        set
        {
            if (_newName == value) return;
            _newName = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(NewName)));
        }
    }
}
