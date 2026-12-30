using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Pim.Client.App.Services;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;
using WpfBrush = System.Windows.Media.Brush;
using WpfBrushes = System.Windows.Media.Brushes;

namespace Pim.Client.App;

public partial class NativeRecycleBinWindow : Window
{
    private const int PageSize = 50;
    private readonly AuthService _auth;
    private readonly ApiClient _api;
    private readonly ObservableCollection<RecycleBinRow> _rows = [];
    private readonly ICollectionView _rowsView;
    private readonly Dictionary<string, RecycleReceipt> _receipts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _restoreRequestIds = new(StringComparer.Ordinal);
    private PendingPurgeBatch? _pendingPurgeBatch;
    private readonly CancellationTokenSource _windowCancellation = new();
    private CancellationTokenSource? _refreshCancellation;
    private (long Client, long Credential) _scope;
    private int _page = 1;
    private int _totalCount;
    private bool _busy;
    private bool _loaded;
    private bool _closed;
    private bool _changingSelection;
    private bool _changingFilter;

    internal NativeRecycleBinWindow(AuthService auth, ApiClient api)
    {
        _auth = auth ?? throw new ArgumentNullException(nameof(auth));
        _api = api ?? throw new ArgumentNullException(nameof(api));
        InitializeComponent();

        _rowsView = CollectionViewSource.GetDefaultView(_rows);
        _rowsView.GroupDescriptions.Add(
            new PropertyGroupDescription(nameof(RecycleBinRow.DomainLabel)));
        ItemsList.ItemsSource = _rowsView;

        _changingFilter = true;
        DomainBox.SelectedIndex = 0;
        _changingFilter = false;
        _scope = _api.CurrentScopeGeneration;
        _api.ExternalScopeChanged += OnExternalScopeChanged;
        _auth.SessionChanged += OnSessionChanged;
        UpdateActionState();
    }

    private bool HasReadableSession
        => _auth.IsAuthenticated || _auth.IsAccessTokenRenewalDue;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_loaded) return;
        _loaded = true;
        _ = RefreshAsync(resetPage: true);
    }

    private async void OnRefresh(object sender, RoutedEventArgs e)
        => await RefreshAsync(resetPage: true);

    private async void OnSearch(object sender, RoutedEventArgs e)
        => await RefreshAsync(resetPage: true);

    private async void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await RefreshAsync(resetPage: true);
    }

    private async void OnFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_changingFilter || !_loaded) return;
        await RefreshAsync(resetPage: true);
    }

    private async void OnPreviousPage(object sender, RoutedEventArgs e)
    {
        if (_page <= 1) return;
        await LoadPageAsync(_page - 1);
    }

    private async void OnNextPage(object sender, RoutedEventArgs e)
    {
        if (_page * PageSize >= _totalCount) return;
        await LoadPageAsync(_page + 1);
    }

    private void OnSelectAll(object sender, RoutedEventArgs e)
    {
        if (_busy || _changingSelection) return;
        var selected = SelectAllCheckBox.IsChecked == true;
        _changingSelection = true;
        foreach (var row in _rows) row.IsSelected = selected && row.CanSelect;
        _changingSelection = false;
        UpdateActionState();
    }

    private void OnRowSelectionChanged(object sender, RoutedEventArgs e)
    {
        if (!_changingSelection) UpdateActionState();
    }

    private void OnItemSelectionChanged(object sender, SelectionChangedEventArgs e)
        => UpdateActionState();

    private async void OnRestore(object sender, RoutedEventArgs e)
        => await RestoreRowsAsync(SelectedRows());

    private async void OnPurge(object sender, RoutedEventArgs e)
        => await PurgeRowsAsync(SelectedRows(), confirm: true);

    private async void OnRetryUnfinished(object sender, RoutedEventArgs e)
        => await RetryUnfinishedAsync();

    private async void OnRetryRow(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not RecycleBinRow row
            || !row.CanRetry || _busy)
        {
            return;
        }

        if (string.Equals(row.LastAction, "purge", StringComparison.Ordinal))
        {
            if (_pendingPurgeBatch is { } pending)
            {
                await RetryPendingPurgeBatchAsync(pending);
                if (_pendingPurgeBatch is not null || !row.CanRetry) return;
            }

            await PurgeRowsAsync([row], confirm: true);
        }
        else
            await RestoreRowsAsync([row], restoreAsCopy: row.CanRestoreAsCopy);
    }

    private async Task<bool> RefreshAsync(bool resetPage)
    {
        if (_closed) return false;
        if (!HasReadableSession)
        {
            _rows.Clear();
            _receipts.Clear();
            _restoreRequestIds.Clear();
            _pendingPurgeBatch = null;
            _totalCount = 0;
            _rowsView.Refresh();
            GroupSummaryText.Text = "笔记 0 · 文件 0 · 任务 0 · 日历 0 · 当前页 0/0";
            StatusText.Text = "请先登录，再读取回收站。";
            UpdatePageState();
            UpdateActionState();
            return false;
        }

        return await LoadPageAsync(resetPage ? 1 : _page);
    }

    private async Task<bool> LoadPageAsync(int page)
    {
        if (_closed || _busy) return false;
        if (page < 1) return false;

        _refreshCancellation?.Cancel();
        _refreshCancellation?.Dispose();
        var request = CancellationTokenSource.CreateLinkedTokenSource(
            _windowCancellation.Token);
        _refreshCancellation = request;
        var token = request.Token;
        _scope = _api.CurrentScopeGeneration;
        SetBusy(true);
        StatusText.Text = "正在读取回收站…";

        try
        {
            using var operation = _api.BeginOperationScope();
            var response = await _api.GetRecycleBinAsync(
                domain: SelectedDomain(),
                search: SearchBox.Text,
                page: page,
                pageSize: PageSize,
                ct: token);
            if (!CanApply(token)) return false;

            var data = RequireData(response?.Code ?? -1, response?.Message, response?.Data);
            _page = data.Page;
            _totalCount = data.TotalCount;
            _rows.Clear();
            foreach (var item in data.Items ?? [])
            {
                var row = new RecycleBinRow(item);
                if (_receipts.TryGetValue(row.Key, out var receipt))
                    row.ApplyReceipt(receipt.Action, receipt.Status, receipt.Message);
                _rows.Add(row);
            }

            _rowsView.Refresh();
            UpdateGroupSummary();
            UpdatePageState();
            StatusText.Text = _rows.Count == 0
                ? "回收站为空。"
                : $"已读取第 {_page} 页，共 {_totalCount} 项。";
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || _closed)
        {
            return false;
        }
        catch (Exception ex)
        {
            if (CanApply(token))
            {
                StatusText.Text = FailureText(ex, "读取回收站失败");
                Logger.Warn($"[RecycleBin] read failed errorType={ex.GetType().Name}");
            }

            return false;
        }
        finally
        {
            if (ReferenceEquals(_refreshCancellation, request))
            {
                _refreshCancellation = null;
                request.Dispose();
            }

            if (!_closed)
            {
                SetBusy(false);
                UpdateActionState();
            }
        }
    }

    private async Task RestoreRowsAsync(
        IReadOnlyList<RecycleBinRow> rows, bool restoreAsCopy = false)
    {
        if (!IsCurrentScope())
        {
            StatusText.Text = "账户或服务器已变化，请刷新回收站后再操作。";
            return;
        }

        if (_busy || rows.Count == 0)
        {
            if (rows.Count == 0) StatusText.Text = "请先选择要恢复的项目。";
            return;
        }

        SetBusy(true);
        var requestItems = new List<UnifiedRecycleBinRestoreItem>(rows.Count);
        var localFailureCount = 0;
        foreach (var row in rows)
        {
            if (RequiresRevision(row.Item) && string.IsNullOrWhiteSpace(row.Item.Revision))
            {
                ApplyReceipt(row, "restore", "failed", "缺少恢复版本令牌，请刷新回收站后重试。");
                localFailureCount++;
                continue;
            }

            requestItems.Add(new UnifiedRecycleBinRestoreItem
            {
                Domain = row.Item.Domain,
                Type = row.Item.Type,
                Id = row.Item.Id,
                ExpectedDeletedAt = row.Item.ExpectedDeletedAt ?? row.Item.RecycledAt,
                ExpectedRevision = row.Item.Revision,
                RequestId = RequiresRequestId(row.Item)
                    ? GetRestoreRequestId(row, restoreAsCopy)
                    : null,
                RestoreAsCopy = restoreAsCopy,
            });
        }

        var responseReceived = false;
        var summary = $"恢复结果：本地失败 {localFailureCount} 项。";
        try
        {
            if (requestItems.Count > 0)
            {
                using var operation = _api.BeginOperationScope();
                if (!IsCurrentScope())
                {
                    StatusText.Text = "账户或服务器已变化，恢复操作已取消。请刷新列表后重试。";
                    return;
                }

                var response = await _api.RestoreRecycleBinAsync(
                    new UnifiedRecycleBinRestoreRequest { Items = requestItems },
                    _windowCancellation.Token);
                if (!CanApply(_windowCancellation.Token))
                {
                    StatusText.Text = "账户或服务器已变化，恢复结果未应用。请刷新列表核对。";
                    return;
                }

                var data = RequireData(response?.Code ?? -1, response?.Message, response?.Data);
                responseReceived = true;
                var receivedRows = new HashSet<RecycleBinRow>();
                foreach (var result in data.Results ?? [])
                {
                    if (FindRow(result.Domain, result.Type, result.Id) is { } row)
                    {
                        receivedRows.Add(row);
                        ApplyReceipt(row, "restore", result.Status, result.Message);
                        if (IsSuccess(result.Status)
                            || string.Equals(result.Status, "failed", StringComparison.OrdinalIgnoreCase))
                            _restoreRequestIds.Remove(RestoreRequestKey(row, restoreAsCopy));
                    }
                }

                var missingReceipts = 0;
                foreach (var row in rows.Where(row => requestItems.Any(item =>
                             string.Equals(item.Domain, row.Item.Domain, StringComparison.OrdinalIgnoreCase)
                             && string.Equals(item.Type, row.Item.Type, StringComparison.OrdinalIgnoreCase)
                             && string.Equals(item.Id, row.Item.Id, StringComparison.OrdinalIgnoreCase))
                         && !receivedRows.Contains(row)))
                {
                    ApplyReceipt(row, "restore", "unknown", "服务器没有返回该项目的回执，请刷新列表核对后再重试。");
                    missingReceipts++;
                }

                summary = BuildRestoreSummary(data.Results, localFailureCount + missingReceipts);
            }
        }
        catch (OperationCanceledException) when (_closed)
        {
            return;
        }
        catch (Exception ex)
        {
            if (IsCurrentScope())
            {
                foreach (var row in rows.Where(row => requestItems.Any(item =>
                             string.Equals(item.Domain, row.Item.Domain, StringComparison.OrdinalIgnoreCase)
                             && string.Equals(item.Type, row.Item.Type, StringComparison.OrdinalIgnoreCase)
                             && string.Equals(item.Id, row.Item.Id, StringComparison.OrdinalIgnoreCase))))
                {
                    ApplyReceipt(row, "restore", "unknown", "服务器结果未返回。刷新列表核对后可重试。");
                }

                StatusText.Text = "恢复结果未确认，请刷新列表核对后再重试。";
            }
            Logger.Warn($"[RecycleBin] restore failed errorType={ex.GetType().Name}");
            return;
        }
        finally
        {
            foreach (var row in rows) row.IsSelected = false;
            if (!_closed) SetBusy(false);
            UpdateActionState();
        }

        if (!_closed)
        {
            StatusText.Text = responseReceived
                ? summary + " 刷新后可核对当前回收站。"
                : summary;
        }
    }

    private async Task PurgeRowsAsync(IReadOnlyList<RecycleBinRow> rows, bool confirm)
    {
        if (!IsCurrentScope())
        {
            StatusText.Text = "账户或服务器已变化，请刷新回收站后再操作。";
            return;
        }

        if (_pendingPurgeBatch is not null)
        {
            StatusText.Text = "仍有清理回执待确认，请先重试原批次。";
            return;
        }

        if (_busy || rows.Count == 0)
        {
            if (rows.Count == 0) StatusText.Text = "请先选择要彻底清理的项目。";
            return;
        }

        if (confirm && MessageBox.Show(
                this,
                $"将彻底清理 {rows.Count} 个项目，清理后无法从 PIM 回收站恢复。是否继续？",
                "确认彻底清理",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        if (!IsCurrentScope())
        {
            StatusText.Text = "账户或服务器已变化，请刷新回收站后再操作。";
            return;
        }

        SetBusy(true);
        var requestItems = new List<PendingPurgeItem>(rows.Count);
        var localFailureCount = 0;
        foreach (var row in rows)
        {
            var deletedAt = row.Item.ExpectedDeletedAt ?? row.Item.RecycledAt;
            if (deletedAt is null)
            {
                ApplyReceipt(row, "purge", "failed", "缺少删除时间令牌，请刷新回收站后重试。");
                localFailureCount++;
                continue;
            }

            requestItems.Add(new PendingPurgeItem(
                new RecycleBinItemRef
                {
                    Domain = row.Item.Domain,
                    Id = row.Item.Id,
                    ExpectedDeletedAt = deletedAt.Value,
                },
                row.Key));
        }

        var responseReceived = false;
        var operationId = Guid.NewGuid().ToString("D");
        var summary = $"彻底清理结果：本地失败 {localFailureCount} 项。";
        try
        {
            if (requestItems.Count > 0)
            {
                using var operation = _api.BeginOperationScope();
                if (!IsCurrentScope())
                {
                    StatusText.Text = "账户或服务器已变化，清理操作已取消。请刷新列表后重试。";
                    return;
                }

                var response = await _api.PurgeRecycleBinAsync(
                    new RecycleBinPurgeRequest
                    {
                        OperationId = operationId,
                        Items = requestItems.Select(item => item.Reference).ToList(),
                    },
                    _windowCancellation.Token);
                if (!CanApply(_windowCancellation.Token))
                {
                    StatusText.Text = "账户或服务器已变化，清理结果未应用。请刷新列表核对。";
                    return;
                }

                var data = RequireData(response?.Code ?? -1, response?.Message, response?.Data);
                responseReceived = true;
                var receivedRowKeys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var result in data.Items ?? [])
                {
                    if (requestItems.FirstOrDefault(item =>
                            string.Equals(item.Reference.Domain, result.Domain, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(item.Reference.Id, result.Id, StringComparison.OrdinalIgnoreCase))
                        is { } requestedItem)
                    {
                        receivedRowKeys.Add(requestedItem.RowKey);
                        ApplyReceipt(requestedItem.RowKey, "purge", result.Status, result.Message);
                    }
                }

                var missingReceipts = 0;
                foreach (var item in requestItems.Where(item => !receivedRowKeys.Contains(item.RowKey)))
                {
                    ApplyReceipt(item.RowKey, "purge", "unknown", "服务器没有返回该项目的回执，请刷新列表核对后再重试。");
                    missingReceipts++;
                }

                summary = BuildPurgeSummary(data.Items, localFailureCount + missingReceipts);
                _pendingPurgeBatch = missingReceipts > 0
                    ? new PendingPurgeBatch(operationId, requestItems.ToArray())
                    : null;
            }
        }
        catch (OperationCanceledException) when (_closed)
        {
            return;
        }
        catch (Exception ex)
        {
            if (!_closed && IsCurrentScope() && requestItems.Count > 0)
            {
                var pending = new PendingPurgeBatch(operationId, requestItems.ToArray());
                _pendingPurgeBatch = pending;
                foreach (var item in requestItems)
                {
                    ApplyReceipt(item.RowKey, "purge", "unknown", "服务器结果未返回。重试将使用相同操作标识核对本批项目。");
                }

                StatusText.Text = "彻底清理结果未确认，请刷新列表核对后再重试。";
            }
            Logger.Warn($"[RecycleBin] purge failed errorType={ex.GetType().Name}");
            return;
        }
        finally
        {
            foreach (var row in rows) row.IsSelected = false;
            if (!_closed) SetBusy(false);
            UpdateActionState();
        }

        if (!_closed)
        {
            StatusText.Text = responseReceived
                ? summary + " 刷新后可核对当前回收站。"
                : summary;
        }
    }

    private async Task RetryPendingPurgeBatchAsync(PendingPurgeBatch pending)
    {
        if (_busy || !IsCurrentScope())
        {
            StatusText.Text = "账户或服务器已变化，请刷新回收站后再操作。";
            return;
        }

        SetBusy(true);
        try
        {
            using var operation = _api.BeginOperationScope();
            if (!IsCurrentScope())
            {
                StatusText.Text = "账户或服务器已变化，清理核对已取消。请刷新列表后重试。";
                return;
            }

            var response = await _api.PurgeRecycleBinAsync(
                new RecycleBinPurgeRequest
                {
                    OperationId = pending.OperationId,
                    Items = pending.Items.Select(item => item.Reference).ToList(),
                },
                _windowCancellation.Token);
            if (!CanApply(_windowCancellation.Token))
            {
                StatusText.Text = "账户或服务器已变化，清理结果未应用。请刷新列表核对。";
                return;
            }

            var data = RequireData(response?.Code ?? -1, response?.Message, response?.Data);
            var receivedRowKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var result in data.Items ?? [])
            {
                if (pending.Items.FirstOrDefault(item =>
                        string.Equals(item.Reference.Domain, result.Domain, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(item.Reference.Id, result.Id, StringComparison.OrdinalIgnoreCase))
                    is { } requestedItem)
                {
                    receivedRowKeys.Add(requestedItem.RowKey);
                    ApplyReceipt(requestedItem.RowKey, "purge", result.Status, result.Message);
                }
            }

            var missingReceipts = 0;
            foreach (var item in pending.Items.Where(item => !receivedRowKeys.Contains(item.RowKey)))
            {
                ApplyReceipt(item.RowKey, "purge", "unknown", "服务器没有返回该项目的回执，请刷新列表核对后再重试。");
                missingReceipts++;
            }

            _pendingPurgeBatch = missingReceipts > 0 ? pending : null;
            StatusText.Text = BuildPurgeSummary(data.Items, missingReceipts)
                + (missingReceipts > 0
                    ? " 部分回执仍未确认，可再次重试同一批次。"
                    : " 刷新后可核对当前回收站。");
        }
        catch (OperationCanceledException) when (_closed)
        {
        }
        catch (Exception ex)
        {
            if (IsCurrentScope())
                StatusText.Text = "彻底清理结果仍未确认，请刷新列表核对后再重试。";
            Logger.Warn($"[RecycleBin] purge receipt retry failed errorType={ex.GetType().Name}");
        }
        finally
        {
            if (!_closed) SetBusy(false);
        }
    }

    private async Task RetryUnfinishedAsync()
    {
        if (_busy || !IsCurrentScope()) return;

        var retryRows = _rows.Where(row => row.CanRetry).ToArray();
        var pendingBatch = _pendingPurgeBatch;
        if (retryRows.Length == 0 && pendingBatch is null)
        {
            StatusText.Text = "当前页没有待重试项目。";
            return;
        }

        var retryKeys = retryRows.Select(row => row.Key).ToHashSet(StringComparer.Ordinal);
        if (pendingBatch is not null)
            retryKeys.UnionWith(pendingBatch.Items.Select(item => item.RowKey));
        var retryCount = retryKeys.Count;
        if (MessageBox.Show(
                this,
                $"将重新处理或核对 {retryCount} 个未完成项目，并更新逐项回执。是否继续？",
                "确认重试未完成项目",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        if (pendingBatch is not null)
            await RetryPendingPurgeBatchAsync(pendingBatch);
        if (!IsCurrentScope()) return;

        var restoreRows = _rows.Where(row => row.CanRetry
            && string.Equals(row.LastAction, "restore", StringComparison.Ordinal)).ToArray();
        var restoreAsCopyRows = restoreRows.Where(row => row.CanRestoreAsCopy).ToArray();
        var restoreOriginalRows = restoreRows.Where(row => !row.CanRestoreAsCopy).ToArray();
        if (restoreAsCopyRows.Length > 0)
            await RestoreRowsAsync(restoreAsCopyRows, restoreAsCopy: true);
        if (!IsCurrentScope()) return;

        if (restoreOriginalRows.Length > 0)
            await RestoreRowsAsync(restoreOriginalRows);
        if (!IsCurrentScope()) return;

        var pendingUnknownKeys = _pendingPurgeBatch?.Items
            .Where(item => _rows.Any(row => string.Equals(row.Key, item.RowKey, StringComparison.Ordinal)
                && string.Equals(row.ReceiptStatus, "unknown", StringComparison.OrdinalIgnoreCase)))
            .Select(item => item.RowKey)
            .ToHashSet(StringComparer.Ordinal) ?? [];
        var purgeRows = _rows.Where(row => row.CanRetry
            && string.Equals(row.LastAction, "purge", StringComparison.Ordinal)
            && !pendingUnknownKeys.Contains(row.Key)).ToArray();
        if (_pendingPurgeBatch is null && purgeRows.Length > 0)
            await PurgeRowsAsync(purgeRows, confirm: false);

        if (!_closed)
            StatusText.Text = $"已重新处理或核对 {retryCount} 个项目，请查看逐项回执。";
    }

    private string GetRestoreRequestId(RecycleBinRow row, bool restoreAsCopy)
    {
        var key = RestoreRequestKey(row, restoreAsCopy);
        if (_restoreRequestIds.TryGetValue(key, out var requestId)) return requestId;

        requestId = Guid.NewGuid().ToString("D");
        _restoreRequestIds[key] = requestId;
        return requestId;
    }

    private static string RestoreRequestKey(RecycleBinRow row, bool restoreAsCopy)
        => row.Key + (restoreAsCopy ? ":copy" : ":original");

    private void ApplyReceipt(RecycleBinRow row, string action, string status, string? message)
        => ApplyReceipt(row.Key, action, status, message);

    private void ApplyReceipt(string rowKey, string action, string status, string? message)
    {
        var receipt = new RecycleReceipt(action, status, message);
        _receipts[rowKey] = receipt;
        _rows.FirstOrDefault(row => string.Equals(row.Key, rowKey, StringComparison.Ordinal))
            ?.ApplyReceipt(action, status, message);
    }

    private RecycleBinRow? FindRow(string domain, string? type, string id)
        => _rows.FirstOrDefault(row =>
            string.Equals(row.Item.Domain, domain, StringComparison.OrdinalIgnoreCase)
            && (type is null || string.Equals(row.Item.Type, type, StringComparison.OrdinalIgnoreCase))
            && string.Equals(row.Item.Id, id, StringComparison.OrdinalIgnoreCase));

    private IReadOnlyList<RecycleBinRow> SelectedRows()
        => _rows.Where(row => row.IsSelected && row.CanSelect).ToArray();

    private string? SelectedDomain()
    {
        var value = (DomainBox.SelectedItem as ComboBoxItem)?.Tag as string;
        return string.Equals(value, "all", StringComparison.OrdinalIgnoreCase)
            ? null
            : value;
    }

    private bool CanApply(CancellationToken token)
        => !_closed && !token.IsCancellationRequested
            && IsCurrentScope();

    private bool IsCurrentScope()
        => _scope == _api.CurrentScopeGeneration;

    private void SetBusy(bool busy)
    {
        _busy = busy;
        DomainBox.IsEnabled = !busy;
        SearchBox.IsEnabled = !busy;
        SearchButton.IsEnabled = !busy;
        RefreshButton.IsEnabled = !busy;
        ItemsList.IsEnabled = !busy;
        SelectAllCheckBox.IsEnabled = !busy;
        UpdatePageState();
        UpdateActionState();
    }

    private void UpdateActionState()
    {
        var hasSelection = _rows.Any(row => row.IsSelected && row.CanSelect);
        var canOperate = !_busy && HasReadableSession && IsCurrentScope() && hasSelection;
        RestoreButton.IsEnabled = canOperate;
        PurgeButton.IsEnabled = canOperate && _pendingPurgeBatch is null;
        RetryUnfinishedButton.IsEnabled = !_busy && HasReadableSession && IsCurrentScope()
            && (_pendingPurgeBatch is not null || _rows.Any(row => row.CanRetry));
        if (!_changingSelection)
            SelectAllCheckBox.IsChecked = _rows.Any(row => row.CanSelect)
                && _rows.Where(row => row.CanSelect).All(row => row.IsSelected);
    }

    private void UpdatePageState()
    {
        PreviousPageButton.IsEnabled = !_busy && _page > 1;
        NextPageButton.IsEnabled = !_busy && _page * PageSize < _totalCount;
    }

    private void UpdateGroupSummary()
    {
        var groups = new[] { "notes", "files", "tasks", "calendar" }
            .Select(domain => $"{RecycleBinRow.DomainName(domain)} {_rows.Count(row => row.Item.Domain == domain)}");
        GroupSummaryText.Text = string.Join(" · ", groups) + $" · 当前页 {_rows.Count}/{_totalCount}";
    }

    private static bool RequiresRevision(UnifiedRecycleBinItemDto item)
        => string.Equals(item.Domain, "notes", StringComparison.OrdinalIgnoreCase);

    private static bool RequiresRequestId(UnifiedRecycleBinItemDto item)
        => string.Equals(item.Domain, "notes", StringComparison.OrdinalIgnoreCase)
            || string.Equals(item.Domain, "tasks", StringComparison.OrdinalIgnoreCase)
            || string.Equals(item.Domain, "calendar", StringComparison.OrdinalIgnoreCase);

    private static UnifiedRecycleBinPageDto RequireData(
        int code, string? message, UnifiedRecycleBinPageDto? data)
        => code == 0 && data is not null
            ? data
            : throw new InvalidDataException(message ?? "服务器没有返回回收站数据。");

    private static UnifiedRecycleBinRestoreResponse RequireData(
        int code, string? message, UnifiedRecycleBinRestoreResponse? data)
        => code == 0 && data is not null
            ? data
            : throw new InvalidDataException(message ?? "服务器没有返回恢复结果。");

    private static RecycleBinBatchReceiptDto RequireData(
        int code, string? message, RecycleBinBatchReceiptDto? data)
        => code == 0 && data is not null
            ? data
            : throw new InvalidDataException(message ?? "服务器没有返回清理结果。");

    private static string BuildRestoreSummary(
        IEnumerable<UnifiedRecycleBinRestoreResultDto> results, int localFailureCount)
    {
        var list = results.ToArray();
        return $"恢复结果：succeeded {list.Count(result => IsSuccess(result.Status))}，"
            + $"failed {list.Count(result => IsFailed(result.Status)) + localFailureCount}，"
            + $"source_pending {list.Count(result => IsSourcePending(result.Status))}。";
    }

    private static string BuildPurgeSummary(
        IEnumerable<RecycleBinItemResultDto> results, int localFailureCount)
    {
        var list = results.ToArray();
        return $"彻底清理结果：succeeded {list.Count(result => IsSuccess(result.Status))}，"
            + $"failed {list.Count(result => IsFailed(result.Status)) + localFailureCount}，"
            + $"source_pending {list.Count(result => IsSourcePending(result.Status))}。";
    }

    private static bool IsSuccess(string? status)
        => string.Equals(status, "success", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "succeeded", StringComparison.OrdinalIgnoreCase);

    private static bool IsFailed(string? status)
        => !IsSuccess(status) && !IsSourcePending(status);

    private static bool IsSourcePending(string? status)
        => string.Equals(status, "source_pending", StringComparison.OrdinalIgnoreCase);

    private static string FailureText(Exception exception, string action)
        => exception switch
        {
            HttpRequestException { StatusCode: HttpStatusCode.Unauthorized }
                => $"{action}失败：登录已失效，请重新登录。",
            HttpRequestException { StatusCode: HttpStatusCode.Forbidden }
                => $"{action}失败：当前账号没有权限。",
            HttpRequestException { StatusCode: { } code }
                => $"{action}失败：服务器返回 HTTP {(int)code}，请重试。",
            OperationCanceledException => $"{action}超时，请重试。",
            InvalidDataException or JsonException => $"{action}失败：服务器返回的数据无效，请重试。",
            _ => $"{action}失败，请检查网络后重试。",
        };

    private void OnExternalScopeChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke((Action)OnExternalScopeChanged);
            return;
        }

        _refreshCancellation?.Cancel();
        if (_closed) return;

        _rows.Clear();
        _receipts.Clear();
        _restoreRequestIds.Clear();
        _pendingPurgeBatch = null;
        _page = 1;
        _totalCount = 0;
        _rowsView.Refresh();
        UpdateGroupSummary();
        UpdatePageState();
        StatusText.Text = "账户或服务器已变化，请刷新回收站。";
        UpdateActionState();
    }

    private void OnSessionChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke((Action)OnSessionChanged);
            return;
        }

        if (!_closed && _loaded) _ = RefreshAsync(resetPage: true);
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        _refreshCancellation?.Cancel();
        _windowCancellation.Cancel();
        _refreshCancellation?.Dispose();
        _windowCancellation.Dispose();
        _api.ExternalScopeChanged -= OnExternalScopeChanged;
        _auth.SessionChanged -= OnSessionChanged;
    }

    private sealed record RecycleReceipt(string Action, string Status, string? Message);
    private sealed record PendingPurgeItem(RecycleBinItemRef Reference, string RowKey);
    private sealed record PendingPurgeBatch(string OperationId, IReadOnlyList<PendingPurgeItem> Items);

    private sealed class RecycleBinRow : INotifyPropertyChanged
    {
        private bool _isSelected;
        private string? _lastAction;
        private string? _status;
        private string? _message;

        public RecycleBinRow(UnifiedRecycleBinItemDto item)
            => Item = item ?? throw new ArgumentNullException(nameof(item));

        public UnifiedRecycleBinItemDto Item { get; }
        public string Key
            => $"{Item.Domain}:{Item.Type}:{Item.Id}:"
                + ((Item.ExpectedDeletedAt ?? Item.RecycledAt)?.ToUniversalTime().ToString("O")
                    ?? "unknown");
        public string DomainLabel => DomainName(Item.Domain);
        public string TypeLabel => TypeName(Item.Type);
        public string Title => string.IsNullOrWhiteSpace(Item.Title) ? "（无标题）" : Item.Title;
        public string LocationText
            => string.Join(" · ", new[] { Item.Source, Item.SourceAccount, Item.Location }
                .Where(value => !string.IsNullOrWhiteSpace(value)));
        public string RecycledAtText
            => (Item.RecycledAt ?? Item.ExpectedDeletedAt)?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "未知";
        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value) return;
                _isSelected = value;
                OnPropertyChanged();
            }
        }
        public string? LastAction => _lastAction;
        public string? ReceiptStatus => _status;
        public bool CanSelect => !IsSuccess(_status);
        public string ReceiptText
            => string.IsNullOrWhiteSpace(_status) ? "待处理" : ReceiptLabel(_status);
        public string ReceiptDetailText
            => string.IsNullOrWhiteSpace(_status) ? string.Empty : _message ?? string.Empty;
        public string ReceiptMessage => _message ?? "尚未提交恢复或清理操作。";
        public WpfBrush ReceiptBrush => ReceiptColor(_status);
        public bool CanRestoreAsCopy
            => string.Equals(_status, "conflict", StringComparison.OrdinalIgnoreCase)
                && ((string.Equals(Item.Domain, "calendar", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(Item.Type, "event", StringComparison.OrdinalIgnoreCase))
                    || (string.Equals(Item.Domain, "tasks", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(Item.Type, "task", StringComparison.OrdinalIgnoreCase)));
        public bool CanRetry
            => !string.IsNullOrWhiteSpace(_lastAction)
                && !IsSuccess(_status)
                && !string.IsNullOrWhiteSpace(_status);
        public string RetryLabel
            => CanRestoreAsCopy ? "恢复为副本"
                : IsSourcePending(_status) ? "重新核对" : "重试";

        public event PropertyChangedEventHandler? PropertyChanged;

        public void ApplyReceipt(string action, string status, string? message)
        {
            _lastAction = action;
            _status = status;
            _message = message;
            OnPropertyChanged(nameof(LastAction));
            OnPropertyChanged(nameof(ReceiptText));
            OnPropertyChanged(nameof(ReceiptDetailText));
            OnPropertyChanged(nameof(ReceiptMessage));
            OnPropertyChanged(nameof(ReceiptBrush));
            OnPropertyChanged(nameof(CanSelect));
            OnPropertyChanged(nameof(CanRestoreAsCopy));
            OnPropertyChanged(nameof(CanRetry));
            OnPropertyChanged(nameof(RetryLabel));
        }

        public static string DomainName(string domain)
            => domain.ToLowerInvariant() switch
            {
                "notes" => "笔记",
                "files" => "文件",
                "tasks" => "任务",
                "calendar" => "日历",
                _ => domain,
            };

        private static string TypeName(string type)
            => type.ToLowerInvariant() switch
            {
                "note" => "笔记",
                "file" => "文件",
                "folder" => "文件夹",
                "task" => "任务",
                "task-book" => "任务本",
                "event" => "日程",
                "calendar" => "日历",
                _ => type,
            };

        private static string ReceiptLabel(string? status)
            => status?.ToLowerInvariant() switch
            {
                "success" or "succeeded" => "succeeded · 成功",
                "failed" => "failed · 失败",
                "source_pending" => "source_pending · 来源待处理",
                "conflict" => "conflict · 冲突",
                "unknown" => "unknown · 状态待确认",
                "not_verified" => "not_verified · 暂未验证",
                _ => status ?? "未知",
            };

        private static WpfBrush ReceiptColor(string? status)
            => status?.ToLowerInvariant() switch
            {
                "success" or "succeeded" => WpfBrushes.SeaGreen,
                "source_pending" or "conflict" or "unknown" or "not_verified"
                    => WpfBrushes.DarkOrange,
                "failed" => WpfBrushes.Firebrick,
                _ => WpfBrushes.SlateGray,
            };

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
