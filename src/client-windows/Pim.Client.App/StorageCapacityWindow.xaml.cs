using System.Globalization;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;

namespace Pim.Client.App;

public partial class StorageCapacityWindow : Window
{
    private static readonly string[] ByteUnits = ["B", "KiB", "MiB", "GiB", "TiB", "PiB"];
    private readonly ApiClient _api;
    private readonly IReadOnlyList<FileProviderDto> _providers;
    private readonly IDictionary<Guid, StorageSnapshotDto> _lastSnapshots;
    private readonly Dictionary<Guid, SourceState> _states = new();
    private readonly Dictionary<Guid, long> _requestVersions = new();
    private readonly CancellationTokenSource _closed = new();
    private bool _updatingSelection;
    private bool _loaded;

    internal StorageCapacityWindow(
        ApiClient api,
        IReadOnlyList<FileProviderDto> providers,
        IDictionary<Guid, StorageSnapshotDto>? lastSnapshots = null)
    {
        _api = api;
        _lastSnapshots = lastSnapshots ?? new Dictionary<Guid, StorageSnapshotDto>();
        _providers = providers
            .Where(provider => Guid.TryParse(provider.Id, out _))
            .GroupBy(provider => Guid.Parse(provider.Id))
            .Select(group => group.First())
            .ToArray();
        InitializeComponent();
        foreach (var provider in _providers)
        {
            var providerId = Guid.Parse(provider.Id);
            _states[providerId] = new SourceState(
                provider,
                _lastSnapshots.TryGetValue(providerId, out var snapshot) ? snapshot : null);
        }
        UpdateSources();
        _api.ExternalScopeChanged += OnExternalScopeChanged;
    }

    private sealed record SourceState(
        FileProviderDto Provider,
        StorageSnapshotDto? Snapshot = null,
        string? Error = null,
        bool Loading = false);

    private sealed record SourceRow(string ProviderId, string Label, string Summary, string Status);

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_loaded) return;
        _loaded = true;
        if (SourcesList.SelectedIndex < 0 && SourcesList.Items.Count > 0)
            SourcesList.SelectedIndex = 0;
        await RefreshAllAsync();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _api.ExternalScopeChanged -= OnExternalScopeChanged;
        _closed.Cancel();
        _closed.Dispose();
    }

    private void OnExternalScopeChanged()
    {
        if (!_closed.IsCancellationRequested)
            Dispatcher.BeginInvoke(new Action(Close));
    }

    private async void OnRefreshAll(object sender, RoutedEventArgs e) => await RefreshAllAsync();

    private async void OnRefreshSelected(object sender, RoutedEventArgs e)
    {
        if (SourcesList.SelectedItem is SourceRow row && Guid.TryParse(row.ProviderId, out var providerId))
            await RefreshProviderAsync(providerId);
    }

    private void OnSourceSelected(object sender, SelectionChangedEventArgs e)
    {
        if (!_updatingSelection) RenderDetails();
    }

    private async Task RefreshAllAsync()
    {
        RefreshAllButton.IsEnabled = false;
        try
        {
            await Task.WhenAll(_states.Keys.Select(RefreshProviderAsync));
        }
        finally
        {
            if (!_closed.IsCancellationRequested) RefreshAllButton.IsEnabled = true;
        }
    }

    private async Task RefreshProviderAsync(Guid providerId)
    {
        if (!_states.TryGetValue(providerId, out var current) || _closed.IsCancellationRequested) return;
        if (!string.Equals(current.Provider.Status, "connected", StringComparison.OrdinalIgnoreCase))
        {
            _states[providerId] = current with { Error = "来源授权不可用，暂时无法读取容量。", Loading = false };
            UpdateSources();
            RenderDetails();
            return;
        }

        var requestVersion = _requestVersions.GetValueOrDefault(providerId) + 1;
        _requestVersions[providerId] = requestVersion;
        _states[providerId] = current with { Error = null, Loading = true };
        UpdateSources();
        RenderDetails();
        try
        {
            using var operation = _api.BeginOperationScope();
            var response = await _api.GetFileProviderStorageAsync(providerId, _closed.Token);
            if (!IsCurrentRequest(providerId, requestVersion)) return;
            if (response is null || response.Code != 0 || response.Data is null)
                throw new InvalidOperationException(response?.Code is > 0
                    ? $"文件服务返回错误码 {response.Code}。"
                    : "文件服务没有返回容量数据。");
            if (!Guid.TryParse(response.Data.ProviderId, out var returnedProviderId)
                || returnedProviderId != providerId
                || !string.Equals(response.Data.Provider, current.Provider.Provider, StringComparison.Ordinal))
                throw new InvalidOperationException("文件服务返回的容量来源与所选来源不一致。");

            if (string.Equals(response.Data.State, "error", StringComparison.OrdinalIgnoreCase))
            {
                _states[providerId] = current with
                {
                    Error = response.Data.VerificationIssue ?? "容量读取失败，保留上次成功数据。",
                    Loading = false,
                };
            }
            else
            {
                _states[providerId] = current with { Snapshot = response.Data, Error = null, Loading = false };
                _lastSnapshots[providerId] = response.Data;
            }
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error)
        {
            if (!IsCurrentRequest(providerId, requestVersion)) return;
            _states[providerId] = current with { Error = DescribeFailure(error), Loading = false };
        }
        finally
        {
            if (IsCurrentRequest(providerId, requestVersion))
            {
                UpdateSources();
                RenderDetails();
            }
        }
    }

    private bool IsCurrentRequest(Guid providerId, long requestVersion) =>
        !_closed.IsCancellationRequested && _requestVersions.GetValueOrDefault(providerId) == requestVersion;

    private void UpdateSources()
    {
        var selectedId = (SourcesList.SelectedItem as SourceRow)?.ProviderId;
        var rows = _states.Select(pair =>
        {
            var state = pair.Value;
            var snapshot = state.Snapshot;
            var summary = snapshot is null
                ? state.Loading ? "正在读取…" : "暂无已确认数据"
                : FormatBytes(snapshot.UsedBytes) + " / " + FormatQuota(snapshot);
            var status = state.Loading
                ? "正在刷新"
                : state.Error ?? snapshot?.VerificationIssue ?? StorageStateLabel(snapshot?.State) ?? "尚未读取";
            return new SourceRow(pair.Key.ToString("D"), ProviderLabel(state.Provider), summary, status);
        }).ToArray();

        _updatingSelection = true;
        SourcesList.ItemsSource = rows;
        if (selectedId is not null) SourcesList.SelectedValue = selectedId;
        if (SourcesList.SelectedIndex < 0 && rows.Length > 0) SourcesList.SelectedIndex = 0;
        _updatingSelection = false;
    }

    private void RenderDetails()
    {
        if (SourcesList.SelectedItem is not SourceRow row || !Guid.TryParse(row.ProviderId, out var providerId)
            || !_states.TryGetValue(providerId, out var state))
        {
            DetailTitle.Text = "请选择存储来源";
            DetailStatus.Text = "";
            SnapshotDetails.Visibility = Visibility.Collapsed;
            UsageProgress.Visibility = Visibility.Collapsed;
            RefreshSelectedButton.IsEnabled = false;
            return;
        }

        DetailTitle.Text = ProviderLabel(state.Provider);
        RefreshSelectedButton.IsEnabled = string.Equals(
            state.Provider.Status, "connected", StringComparison.OrdinalIgnoreCase);
        if (state.Snapshot is not { } snapshot)
        {
            DetailStatus.Text = state.Loading
                ? "正在读取容量…"
                : state.Error is null ? "暂无已确认数据。" : "暂无已确认数据。" + Environment.NewLine + state.Error;
            SnapshotDetails.Visibility = Visibility.Collapsed;
            UsageProgress.Visibility = Visibility.Collapsed;
            return;
        }

        SnapshotDetails.Visibility = Visibility.Visible;
        DetailStatus.Text = state.Loading ? "正在刷新，保留上次成功数据。" : "";
        UsageText.Text = $"已用 {FormatBytes(snapshot.UsedBytes)} / {FormatQuota(snapshot)}";
        ScopeText.Text = "计量范围：" + ScopeLabel(snapshot.MeasurementScope);
        RemainingText.Text = "剩余：" + FormatBalance(snapshot, snapshot.RemainingBytes);
        ReservedText.Visibility = snapshot.Provider == "local" ? Visibility.Visible : Visibility.Collapsed;
        ReservedText.Text = "有效预留：" + FormatBytes(snapshot.ReservedBytes);
        AllocatableText.Visibility = snapshot.Provider == "local" ? Visibility.Visible : Visibility.Collapsed;
        AllocatableText.Text = "可分配：" + FormatBalance(snapshot, snapshot.AllocatableBytes);
        ObjectCountText.Visibility = snapshot.Provider == "local" ? Visibility.Visible : Visibility.Collapsed;
        ObjectCountText.Text = $"对象数：{FormatCount(snapshot.ObjectCount)} / {FormatCount(snapshot.ObjectQuota)}";
        RefreshedText.Text = "最后成功刷新：" + (snapshot.RefreshedAt?.ToLocalTime()
            .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture) ?? "未知");

        var percent = UsagePercent(snapshot);
        UsageProgress.Visibility = percent is null ? Visibility.Collapsed : Visibility.Visible;
        if (percent is not null) UsageProgress.Value = percent.Value;

        OverLimitText.Visibility = snapshot.OverLimitBytes is > 0 ? Visibility.Visible : Visibility.Collapsed;
        OverLimitText.Text = snapshot.OverLimitBytes is > 0
            ? "已超出 " + FormatBytes(snapshot.OverLimitBytes)
            : "";
        var warnings = new[] { snapshot.VerificationIssue, state.Error }
            .Where(message => !string.IsNullOrWhiteSpace(message))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        WarningText.Visibility = warnings.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        WarningText.Text = string.Join(Environment.NewLine, warnings);

        BreakdownGroup.Visibility = snapshot.Provider == "local" && snapshot.Breakdown is not null
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (snapshot.Breakdown is { } breakdown)
        {
            BreakdownText.Text = string.Join(Environment.NewLine,
            [
                $"普通文件：{FormatBytes(breakdown.FileBytes)}",
                $"笔记材料：{FormatBytes(breakdown.NoteBytes)}",
                $"回收内容：{FormatBytes(breakdown.RecycledBytes)}",
                $"分享副本：{FormatBytes(breakdown.ShareBytes)}",
                $"共用对象：{FormatBytes(breakdown.SharedBytes)}",
                $"传输暂存：{FormatBytes(breakdown.TransferBytes)}",
                $"旧笔记材料：{FormatBytes(breakdown.LegacyNoteBytes)}",
                $"其他材料：{FormatBytes(breakdown.OtherBytes)}",
            ]);
        }
    }

    internal static string DescribeFailure(Exception error) => error switch
    {
        HttpRequestException { StatusCode: { } status } => $"容量读取失败（HTTP {(int)status}）。",
        HttpRequestException => "容量读取失败，请检查网络后重试。",
        TaskCanceledException => "容量读取超时，请重试。",
        InvalidOperationException => error.Message,
        _ => $"容量读取失败（{error.GetType().Name}），请重试。",
    };

    private static string ProviderLabel(FileProviderDto provider)
    {
        var name = provider.Provider switch
        {
            "local" => provider.AccountName ?? "内置存储（服务器）",
            "onedrive" => "OneDrive · " + (provider.AccountName ?? "来源"),
            "google" => "Google Drive · " + (provider.AccountName ?? "来源"),
            _ => provider.Provider + " · " + (provider.AccountName ?? "来源"),
        };
        return string.Equals(provider.Status, "connected", StringComparison.OrdinalIgnoreCase)
            ? name
            : name + "（授权不可用）";
    }

    private static string FormatBytes(long? bytes)
    {
        if (bytes is null) return "未知";
        var value = (double)bytes.Value;
        var unitIndex = 0;
        while (value >= 1024d && unitIndex < ByteUnits.Length - 1)
        {
            value /= 1024d;
            unitIndex++;
        }
        return value.ToString("0.00", CultureInfo.InvariantCulture) + " " + ByteUnits[unitIndex];
    }

    private static string FormatQuota(StorageSnapshotDto snapshot) =>
        snapshot.QuotaBytes is null && snapshot.Provider == "local" ? "不限制" : FormatBytes(snapshot.QuotaBytes);

    internal static string FormatStorageSummary(StorageSnapshotDto snapshot) =>
        FormatBytes(snapshot.UsedBytes) + " / " + FormatQuota(snapshot);

    private static string FormatBalance(StorageSnapshotDto snapshot, long? bytes)
    {
        if (!string.IsNullOrWhiteSpace(snapshot.VerificationIssue)
            || string.Equals(snapshot.State, "stale", StringComparison.OrdinalIgnoreCase)
            || string.Equals(snapshot.State, "incomplete", StringComparison.OrdinalIgnoreCase)
            || string.Equals(snapshot.State, "error", StringComparison.OrdinalIgnoreCase)) return "待核对";
        return snapshot.Provider == "local" && snapshot.QuotaBytes is null
            ? "不限制"
            : FormatBytes(bytes);
    }

    private static string FormatCount(int? count) =>
        count?.ToString("N0", CultureInfo.GetCultureInfo("zh-CN")) ?? "未知";

    private static double? UsagePercent(StorageSnapshotDto snapshot)
    {
        if (snapshot.UsedBytes is not { } used || snapshot.QuotaBytes is not { } quota || quota <= 0) return null;
        if (!string.IsNullOrWhiteSpace(snapshot.VerificationIssue)
            || !string.Equals(snapshot.State, "connected", StringComparison.OrdinalIgnoreCase)) return null;
        return Math.Clamp((double)used / quota * 100d, 0d, 100d);
    }

    private static string ScopeLabel(string scope) => scope switch
    {
        "pim-server-account" => "PIM 服务器账号",
        "google-account" => "Google 账号",
        "onedrive-drive-personal" => "OneDrive 个人盘",
        "onedrive-drive-business" => "OneDrive 工作盘",
        "onedrive-drive-documentLibrary" => "SharePoint 文档库",
        _ when scope.StartsWith("onedrive-drive-", StringComparison.Ordinal) =>
            "OneDrive 盘（类型未知：" + scope["onedrive-drive-".Length..] + "）",
        _ => string.IsNullOrWhiteSpace(scope) ? "未知" : scope,
    };

    private static string? StorageStateLabel(string? state) => state switch
    {
        "connected" => "已连接",
        "stale" => "数据待核对",
        "incomplete" => "数据不完整",
        "error" => "容量读取失败",
        null or "" => null,
        _ => "状态：" + state,
    };
}
