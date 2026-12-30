using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using Pim.Client.Core.Services;
using Pim.Client.Core.Services.Notes;

namespace Pim.Client.App;

public partial class StorageCacheWindow : Window
{
    private readonly LocalStorageCacheService _service;
    private readonly AuthService? _auth;
    private bool _loadingSettings;
    private bool _closed;

    public StorageCacheWindow()
        : this(
            App.Services.GetRequiredService<LocalStorageCacheService>(),
            App.Services?.GetService<AuthService>())
    {
    }

    internal StorageCacheWindow(LocalStorageCacheService service)
        : this(service, auth: null)
    {
    }

    internal StorageCacheWindow(LocalStorageCacheService service, AuthService? auth)
    {
        InitializeComponent();
        _service = service;
        _auth = auth;
        if (_auth is not null)
        {
            _auth.SessionChanged += OnAuthSessionChanged;
        }

        Closed += OnClosed;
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
            StatusText.Text = AutomaticCleanupCheck.IsChecked == true
                ? "自动清理已开启 / Automatic cleanup is on."
                : "自动清理已关闭；本机原件会继续保留 / Automatic cleanup is off; originals are retained.";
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

            StatusText.Text = "自动清理设置未能保存，本机原件保持原状态。" + Environment.NewLine + DescribeFailure(ex);
        }
    }

    private async void OnRefresh(object sender, RoutedEventArgs e)
        => await RefreshAsync();

    private async Task RefreshAsync()
    {
        SetBusy(true);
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
                .Select(item => DescribeRetainedItem(
                    item,
                    canViewDiagnostics: _auth?.IsAdministrator == true))
                .ToArray();
            RetainedSummaryText.Text = snapshot.RetainedItems.Count == 0
                ? "当前没有需要保留的本机正文或固定材料。问题项：异常 " + snapshot.Failures.Count + " 条。"
                : "已检查 " + snapshot.RetainedItems.Count + " 项保留内容。问题项：异常 " + snapshot.Failures.Count + " 条。";
            StatusText.Text = settings.ResetToSafeDefaults
                ? "存储设置不可读，已安全关闭自动清理。原件仍完整保留，请重新开启后再自动清理。 / Settings were unreadable, so automatic cleanup was safely turned off."
                : "已检查本机存储状态。清理仅作用于同步已确认且不再被使用的材料。 / Local storage has been inspected.";
            if (snapshot.Failures.Count > 0)
            {
                StatusText.Text += Environment.NewLine
                    + (_auth?.IsAdministrator == true
                        ? string.Join(
                            Environment.NewLine,
                            snapshot.Failures.Select(failure =>
                                failure.Scope + "：" + failure.Path + "：" + failure.Reason))
                        : $"有 {snapshot.Failures.Count} 项存储检查未完成，可稍后重试。");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            StatusText.Text = "存储检查未能完成，本机原件保持不变。" + Environment.NewLine + DescribeFailure(ex);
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
                    : _auth?.IsAdministrator == true
                        ? " 失败 " + result.Failures.Count + " 项，可稍后重试："
                            + string.Join("；", result.Failures.Select(failure =>
                                failure.Scope + "：" + failure.Path + "：" + failure.Reason))
                        : $" {result.Failures.Count} 项未能清理，可稍后重试。");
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
        RefreshButton.IsEnabled = !busy;
        AutomaticCleanupCheck.IsEnabled = !busy;
        ClearPlayerCacheButton.IsEnabled = !busy;
        ClearThumbnailCacheButton.IsEnabled = !busy;
        ClearPageRecoveryCacheButton.IsEnabled = !busy;
    }

    internal static StorageRetentionRow DescribeRetainedItemForTest(LocalStorageRetentionItem item)
        => DescribeRetainedItem(item, canViewDiagnostics: false);

    internal static StorageRetentionRow DescribeRetainedItemForTest(
        LocalStorageRetentionItem item,
        bool canViewDiagnostics)
        => DescribeRetainedItem(item, canViewDiagnostics);

    private static StorageRetentionRow DescribeRetainedItem(
        LocalStorageRetentionItem item,
        bool canViewDiagnostics)
    {
        var retry = item.Retryable ? "可重试 / Retryable" : "当前不能自动重试";
        var diagnostic = canViewDiagnostics
            ? "VersionId: " + item.VersionId.ToString("D")
                + Environment.NewLine + "RelativePath: " + (item.RelativePath ?? "<none>")
                + Environment.NewLine + "Reason: " + item.Reason
            : string.Empty;
        return new StorageRetentionRow(
            item.Name + " · " + item.Status + " · " + FormatBytes(item.SizeBytes)
                + Environment.NewLine + retry
                + Environment.NewLine + DescribeUserReason(item.Reason),
            diagnostic,
            canViewDiagnostics ? Visibility.Visible : Visibility.Collapsed);
    }

    private static string DescribeUserReason(string reason)
        => reason switch
        {
            "录音仍在进行，原件保留。" => "录音仍在进行，原件暂时保留。",
            "尚未收到 Uploaded 或 Conflict 完整回执，原件保留。" => "同步仍在核对，原件暂时保留。",
            "完整回执已确认，但本机材料仍待清理。" => "同步确认已完成，本机原件暂时保留，可稍后重试。",
            "本机材料受保护。" => "本机材料仍在使用或被引用，暂时保留。",
            "录音仍在进行，正文和材料继续保留。" => "录音仍在进行，正文和材料暂时保留。",
            "正文对应版本尚未收到完整回执，正文保留。" => "正文同步仍在核对，原稿暂时保留。",
            "正文仍在本机索引中，清理状态待核对。" => "本机原稿状态正在核对，暂时保留。",
            "正文清理受保护。" => "本机原稿仍在使用或被引用，暂时保留。",
            _ => "本机材料暂时保留，可稍后重新检查。",
        };

    internal sealed record StorageRetentionRow(
        string UserText,
        string DiagnosticText,
        Visibility DiagnosticVisibility);

    private void OnAuthSessionChanged()
    {
        if (_closed || Dispatcher.HasShutdownStarted)
        {
            return;
        }

        if (Dispatcher.CheckAccess())
        {
            RefreshForCurrentRole();
            return;
        }

        Dispatcher.BeginInvoke(new Action(RefreshForCurrentRole));
    }

    private void RefreshForCurrentRole()
    {
        if (_closed || Dispatcher.HasShutdownStarted)
        {
            return;
        }

        // Remove previously rendered administrator details before the new session is read.
        RetainedItemsList.ItemsSource = Array.Empty<StorageRetentionRow>();
        StatusText.Text = string.Empty;
        CacheResultText.Text = string.Empty;
        _ = RefreshAsync();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        if (_auth is not null)
        {
            _auth.SessionChanged -= OnAuthSessionChanged;
        }
    }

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
