using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using Pim.Client.Core.Services.Notes;

namespace Pim.Client.App;

public partial class StorageCacheWindow : Window
{
    private readonly LocalStorageCacheService _service;
    private bool _loadingSettings;

    public StorageCacheWindow()
        : this(App.Services.GetRequiredService<LocalStorageCacheService>())
    {
    }

    internal StorageCacheWindow(LocalStorageCacheService service)
    {
        InitializeComponent();
        _service = service;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
        => await RefreshAsync();

    private async void OnAutomaticCleanupChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings)
        {
            return;
        }

        try
        {
            await _service.SetAutomaticCleanupAsync(AutomaticCleanupCheck.IsChecked == true);
            StorageStatusPanel.State = PimFeedbackState.Ready;
            StorageStatusPanel.Message = AutomaticCleanupCheck.IsChecked == true
                ? "自动清理已开启 / Automatic cleanup is on."
                : "自动清理已关闭；完整回执到达后仍保留本机原件 / Automatic cleanup is off; originals are retained.";
            StorageStatusPanel.Details = string.Empty;
            StorageStatusPanel.ActionText = string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _loadingSettings = true;
            try
            {
                AutomaticCleanupCheck.IsChecked = !AutomaticCleanupCheck.IsChecked;
            }
            finally
            {
                _loadingSettings = false;
            }

            StorageStatusPanel.State = PimFeedbackState.Error;
            StorageStatusPanel.Message = "自动清理设置未能保存，本机原件保持原状态。";
            StorageStatusPanel.Details = DescribeFailure(ex)
                + " 修复文件访问问题后，再次切换自动清理设置。";
            StorageStatusPanel.ActionText = string.Empty;
        }
    }

    private async void OnRefresh(object sender, RoutedEventArgs e)
        => await RefreshAsync();

    private async Task RefreshAsync()
    {
        SetBusy(true);
        StorageStatusPanel.State = PimFeedbackState.Loading;
        StorageStatusPanel.Message = "正在检查本机存储状态…";
        StorageStatusPanel.Details = string.Empty;
        StorageStatusPanel.ActionText = string.Empty;
        try
        {
            var settings = await _service.Settings.LoadAsync();
            _loadingSettings = true;
            try
            {
                AutomaticCleanupCheck.IsChecked = settings.Settings.AutomaticCleanupEnabled;
            }
            finally
            {
                _loadingSettings = false;
            }

            var snapshot = await _service.InspectAsync();
            TotalSizeText.Text = "当前占用 / Total: " + FormatBytes(snapshot.TotalBytes);
            UploadedSizeText.Text = "已上传 / Uploaded: " + FormatBytes(snapshot.UploadedBytes);
            PendingSizeText.Text = "待上传 / Pending upload: " + FormatBytes(snapshot.PendingUploadBytes);
            ProtectedSizeText.Text = "受保护 / Protected: " + FormatBytes(snapshot.ProtectedBytes);
            TemporarySizeText.Text = "临时缓存 / Temporary cache: " + FormatBytes(snapshot.TemporaryCacheBytes);

            RetainedItemsList.ItemsSource = snapshot.RetainedItems
                .Select(DescribeRetainedItem)
                .ToArray();
            RetainedSummaryText.Text = snapshot.RetainedItems.Count == 0
                ? "当前没有需要保留的本机正文或固定材料。问题项：异常 " + snapshot.Failures.Count + " 条。"
                : "已检查 " + snapshot.RetainedItems.Count + " 项保留内容。问题项：异常 " + snapshot.Failures.Count + " 条。";
            StorageStatusPanel.State = settings.ResetToSafeDefaults || snapshot.Failures.Count > 0
                ? PimFeedbackState.Error
                : PimFeedbackState.Ready;
            StorageStatusPanel.Message = settings.ResetToSafeDefaults
                ? "存储设置不可读，已安全关闭自动清理。原件仍完整保留，请重新开启后再自动清理。 / Settings were unreadable, so automatic cleanup was safely turned off."
                : "已检查本机存储状态。清理只作用于已取得完整回执且没有安全引用的材料。 / Local storage has been inspected.";
            StorageStatusPanel.Details = string.Join(
                Environment.NewLine,
                (settings.ResetToSafeDefaults
                    ? new[] { "请确认设置文件权限后重新开启自动清理。" }
                    : Array.Empty<string>())
                    .Concat(snapshot.Failures.Select(failure => failure.Scope + "：" + failure.Reason)));
            StorageStatusPanel.ActionText = settings.ResetToSafeDefaults || snapshot.Failures.Count > 0
                ? "重新检查"
                : string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            StorageStatusPanel.State = PimFeedbackState.Error;
            StorageStatusPanel.Message = "存储检查未能完成，本机原件保持不变。";
            StorageStatusPanel.Details = DescribeFailure(ex);
            StorageStatusPanel.ActionText = "重试检查";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnClearPlayerCache(object sender, RoutedEventArgs e)
        => await ClearAsync(LocalStorageCacheKind.Player);

    private async void OnClearThumbnailCache(object sender, RoutedEventArgs e)
        => await ClearAsync(LocalStorageCacheKind.Thumbnails);

    private async void OnClearPageRecoveryCache(object sender, RoutedEventArgs e)
        => await ClearAsync(LocalStorageCacheKind.PageRecovery);

    private async Task ClearAsync(LocalStorageCacheKind kind)
    {
        SetBusy(true);
        try
        {
            var result = await _service.ClearCacheAsync(kind);
            CacheResultText.Text = DescribeCacheKind(kind)
                + "已清理 " + FormatBytes(result.ReleasedBytes)
                + "，删除 " + result.DeletedFiles + " 个文件。"
                + (result.Failures.Count == 0
                    ? string.Empty
                    : " 失败 " + result.Failures.Count + " 项，可稍后重试：" + string.Join("；", result.Failures.Select(failure => failure.Reason)));
            await RefreshAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CacheResultText.Text = DescribeCacheKind(kind) + "清理未能完成，本机数据保持不变。" + Environment.NewLine + DescribeFailure(ex);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        StorageStatusPanel.IsActionEnabled = !busy;
        RefreshButton.IsEnabled = !busy;
        AutomaticCleanupCheck.IsEnabled = !busy;
        ClearPlayerCacheButton.IsEnabled = !busy;
        ClearThumbnailCacheButton.IsEnabled = !busy;
        ClearPageRecoveryCacheButton.IsEnabled = !busy;
    }

    private static string DescribeRetainedItem(LocalStorageRetentionItem item)
        => item.Name + " · " + item.Status + " · " + FormatBytes(item.SizeBytes)
            + Environment.NewLine + "版本 / Version: " + item.VersionId.ToString("D")
            + (item.Retryable ? " · 可重试 / Retryable" : " · 不可自动重试")
            + Environment.NewLine + item.Reason
            + (item.RelativePath is null ? string.Empty : Environment.NewLine + item.RelativePath);

    private static string DescribeCacheKind(LocalStorageCacheKind kind)
        => kind switch
        {
            LocalStorageCacheKind.Player => "播放器缓存 / Player cache",
            LocalStorageCacheKind.Thumbnails => "缩略图缓存 / Thumbnail cache",
            LocalStorageCacheKind.PageRecovery => "页面恢复缓存 / Page recovery cache",
            _ => "临时缓存 / Temporary cache",
        };

    private static string DescribeFailure(Exception ex)
        => ex is IOException
            ? "文件访问失败，可能是文件正在使用或权限不足。 / The file may be in use or access was denied."
            : "操作未完成，可能是权限不足。 / The operation did not complete.";

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
        {
            return bytes + " B";
        }

        if (bytes < 1024 * 1024)
        {
            return (bytes / 1024d).ToString("0.0") + " KiB";
        }

        if (bytes < 1024d * 1024 * 1024)
        {
            return (bytes / 1024d / 1024d).ToString("0.0") + " MiB";
        }

        return (bytes / 1024d / 1024d / 1024d).ToString("0.0") + " GiB";
    }
}
