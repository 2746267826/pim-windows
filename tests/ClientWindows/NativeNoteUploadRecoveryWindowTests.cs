using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Pim.Client.App;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;
using Pim.Client.Core.Services.Notes;
using Xunit;
using Button = System.Windows.Controls.Button;
using ContextMenu = System.Windows.Controls.ContextMenu;
using ListBox = System.Windows.Controls.ListBox;
using MenuItem = System.Windows.Controls.MenuItem;
using Point = System.Windows.Point;

namespace Pim.Client.App.Tests;

/// <summary>
/// A02：从真实笔记列表行触发同一固定版本的上传失败、行内取消与重试，
/// 核对用户可见状态、笔记/版本身份、原浏览位置和重开后的持久化回执。
/// </summary>
[Collection(WpfApplicationCollection.Name)]
public sealed class NativeNoteUploadRecoveryWindowTests(WpfApplicationFixture wpf) : IDisposable
{
    private const string AccountId =
        "11111111-1111-4111-8111-111111111111";
    private const string ServerUrl = "http://127.0.0.1:5858";
    private const string FailedError =
        "网络不可达，请检查服务器地址与网络连接。";

    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "pim-native-note-upload-recovery-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task UploadRecordsStayHiddenUntilOpenedAndSelectTheOriginalFailedVersion()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var target = await store.CreateAsync("需补传的笔记");
        var fixedVersion = target.CurrentVersionId;
        target = await store.SaveAsync(target.NoteId, target.Title, "较新的本机正文");
        var other = await store.CreateAsync("另一个账号的上传记录");
        var completed = await store.CreateAsync("同账号已上传的笔记");
        var pending = new LocalNoteCloudBinding
        {
            NoteId = target.NoteId,
            LastVersionId = fixedVersion,
            ServerUrl = ServerUrl,
            AccountId = AccountId,
            Phase = "Failed",
            UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            UploadError = FailedError,
        };
        await store.SaveCloudBindingAsync(pending);
        await store.SaveCloudBindingAsync(pending with
        {
            NoteId = other.NoteId,
            LastVersionId = other.CurrentVersionId,
            AccountId = "22222222-2222-4222-8222-222222222222",
        });
        await store.SaveCloudBindingAsync(pending with
        {
            NoteId = completed.NoteId,
            LastVersionId = completed.CurrentVersionId,
            Phase = "Uploaded",
            UpdatedAt = DateTimeOffset.UtcNow,
            UploadError = null,
        });
        var bundle = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(target.NoteId, fixedVersion);
        await using var provider = Services(store, new UploadHandler(bundle));
        var previous = SwapServices(provider);
        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    window.Show();
                    await WaitForAsync(window, () => NoteRowCount(window) == 3, "笔记列表加载");
                    Assert.True(await window.OpenNoteForTestAsync(target.NoteId));
                    var list = Assert.IsType<ListBox>(window.FindName("NotesList"));
                    if (!list.IsVisible)
                    {
                        var toggle = Assert.IsType<Button>(window.FindName("LibraryToggleButton"));
                        toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }

                    var more = Assert.IsType<Button>(window.FindName("NoteLibraryMoreButton"));
                    var menu = Assert.IsType<ContextMenu>(more.ContextMenu);
                    var history = Assert.IsType<ListBox>(window.FindName("NoteUploadHistoryList"));
                    Assert.True(more.IsVisible);
                    Assert.False(menu.IsOpen);
                    Assert.False(history.IsVisible);
                    Assert.Empty(history.Items);
                    var row = RowFor(window, target.NoteId)!;
                    Assert.Equal("上传失败", row.StatusSummaryText);

                    more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.True(menu.IsOpen);
                    var item = Assert.IsType<MenuItem>(Assert.Single(menu.Items.Cast<object>()));
                    Assert.Equal("上传记录", item.Header);
                    item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    await WaitForAsync(window, () => history.IsVisible && history.Items.Count == 2,
                        "菜单打开当前账号的上传记录");
                    Assert.Equal(new[] { completed.NoteId, target.NoteId }, history.Items
                        .Cast<object>().Select(record => ReadField<Guid>(record, "NoteId")));
                    Assert.Null(history.SelectedItem);

                    var back = Assert.IsType<Button>(window.FindName("NoteUploadHistoryBackButton"));
                    back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.False(history.IsVisible);
                    Assert.True(list.IsVisible);
                    Assert.Equal(target.NoteId, Assert.IsType<NativeNoteListRow>(list.SelectedItem).Note.NoteId);

                    row = RowFor(window, target.NoteId)!;
                    list.ScrollIntoView(row);
                    list.UpdateLayout();
                    var container = Assert.IsAssignableFrom<DependencyObject>(
                        list.ItemContainerGenerator.ContainerFromItem(row));
                    var details = FindVisualChildren<Button>(container)
                        .Single(button => Equals(button.ToolTip, "展开或收起本篇上传、转写与整理状态"));
                    Assert.True(details.IsVisible);
                    details.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    window.UpdateLayout();
                    var linked = Assert.IsType<Button>(FindRowButton(list, row, "查看上传记录"));
                    Assert.True(linked.IsVisible);
                    linked.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForAsync(window, () => history.IsVisible && history.SelectedItem is not null,
                        "从失败行定位相关上传记录");
                    var selected = Assert.IsAssignableFrom<object>(history.SelectedItem);
                    Assert.Equal(target.NoteId, ReadField<Guid>(selected, "NoteId"));
                    Assert.Equal(fixedVersion, ReadField<Guid>(selected, "VersionId"));
                    Assert.NotEqual(target.CurrentVersionId, ReadField<Guid>(selected, "VersionId"));
                    history.UpdateLayout();
                    var selectedContainer = Assert.IsAssignableFrom<DependencyObject>(
                        history.ItemContainerGenerator.ContainerFromItem(selected));
                    var displayed = FindVisualChildren<TextBlock>(selectedContainer)
                        .Where(text => text.IsVisible).Select(text => text.Text).ToArray();
                    Assert.Contains(target.Title, displayed);
                    Assert.Contains(displayed, text => text.Contains("网络不可达", StringComparison.Ordinal));
                    Assert.Contains(displayed, text => text.Contains(fixedVersion.ToString("N")[..8], StringComparison.Ordinal));
                }
                finally
                {
                    Close(window);
                }
            });
        }
        finally
        {
            SwapServices(previous);
        }

        static T ReadField<T>(object row, string name)
            => Assert.IsType<T>(row.GetType().GetProperty(name)?.GetValue(row));
    }

    [Fact]
    public async Task RowRetryFailsCanBeCancelledInlineAndSurvivesReopen()
    {
        var noteCreatedAt = DateTimeOffset.Parse("2026-10-01T00:00:00Z");
        var noteEditedAt = DateTimeOffset.Parse("2026-11-03T02:00:00Z");
        var clock = noteCreatedAt;
        var storeRoot = Path.Combine(_root, "notes");
        var store = new LocalNoteStore(
            storeRoot,
            clock: () => clock);
        await store.EnsureInitializedAsync();

        // 目标笔记排在一组编辑更早与更晚的填充笔记之间（列表按更新时间倒序），
        // 从而在滚动到目标时有一个真实的非零浏览位置可核对。
        for (var index = 1; index <= 6; index++)
        {
            clock = DateTimeOffset.Parse("2026-10-05T09:00:00Z").AddMinutes(index);
            var filler = await store.CreateAsync($"甲-填充笔记 {index:D2}");
            await store.SaveAsync(filler.NoteId, filler.Title, $"填充正文 {index}");
        }

        clock = noteCreatedAt;
        var target = await store.CreateAsync("甲-同篇上传恢复");
        var fixedVersionId = target.CurrentVersionId;
        clock = noteEditedAt;
        target = await store.SaveAsync(target.NoteId, target.Title, "同篇固定版本正文");
        var currentVersionId = target.CurrentVersionId;
        Assert.NotEqual(fixedVersionId, currentVersionId);
        Assert.Equal(noteCreatedAt, target.CreatedAt);
        Assert.Equal(noteEditedAt, target.UpdatedAt);

        for (var index = 7; index <= 13; index++)
        {
            clock = DateTimeOffset.Parse("2026-11-25T09:00:00Z").AddMinutes(index);
            var filler = await store.CreateAsync($"甲-填充笔记 {index:D2}");
            await store.SaveAsync(filler.NoteId, filler.Title, $"填充正文 {index}");
        }

        var preloadedAttemptId = Guid.NewGuid();
        await store.SaveCloudBindingAsync(new LocalNoteCloudBinding
        {
            NoteId = target.NoteId,
            ServerUrl = ServerUrl,
            AccountId = AccountId,
            BaseVersionId = null,
            CurrentVersionId = null,
            LastVersionId = fixedVersionId,
            Phase = "Failed",
            HasConflict = false,
            UpdatedAt = DateTimeOffset.Parse("2026-11-20T09:00:00Z"),
            UploadAttemptId = preloadedAttemptId,
            UploadError = FailedError,
        });

        var bundle = await new ServerNoteMaterialBundleBuilder(store)
            .BuildAsync(target.NoteId, fixedVersionId);
        var handler = new UploadHandler(bundle);
        handler.EnqueueBegin(() => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        handler.EnqueueBegin(async cancellationToken =>
        {
            handler.SlowBeginStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                handler.SlowBeginCancelled.TrySetResult();
                throw;
            }

            throw new InvalidOperationException("unreachable");
        });

        var notePath = Path.Combine(
            storeRoot,
            "notes",
            target.NoteId.ToString("N"),
            "note.json");
        var fixedVersionPath = Path.Combine(
            storeRoot,
            "notes",
            target.NoteId.ToString("N"),
            "versions",
            fixedVersionId.ToString("N") + ".json");
        var currentVersionPath = Path.Combine(
            storeRoot,
            "notes",
            target.NoteId.ToString("N"),
            "versions",
            currentVersionId.ToString("N") + ".json");

        await using var firstProvider = Services(
            store,
            handler,
            automaticCleanupEnabled: false);
        var reopenedStore = new LocalNoteStore(storeRoot);
        var reopenedHandler = new UploadHandler(bundle);
        reopenedHandler.EnqueueBegin(() => Task.FromResult(
            UploadHandler.Json(new NoteMaterialUploadDtoApiResponse
            {
                Code = 0,
                Data = reopenedHandler.UploadingDto(),
                Message = "ok",
                Timestamp = DateTimeOffset.UtcNow,
            })));
        await using var reopenedProvider = Services(
            reopenedStore,
            reopenedHandler,
            automaticCleanupEnabled: false);

        var noteJsonBefore = await File.ReadAllTextAsync(notePath);
        var fixedVersionJsonBefore = await File.ReadAllTextAsync(fixedVersionPath);
        var currentVersionJsonBefore = await File.ReadAllTextAsync(currentVersionPath);

        var previous = SwapServices(firstProvider);
        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    window.Show();
                    await window.Dispatcher.InvokeAsync(
                        () => { },
                        DispatcherPriority.ApplicationIdle);
                    await WaitForAsync(
                        window,
                        () => NoteRowCount(window) == 14,
                        "窗口初始笔记列表读取完成");
                    Assert.True(await window.OpenNoteForTestAsync(target.NoteId));
                    await WaitForAsync(
                        window,
                        () => RowFor(window, target.NoteId) is { UploadRetryVisibility: Visibility.Visible },
                        "窗口加载失败绑定行");

                    var list = Assert.IsType<ListBox>(window.FindName("NotesList"));
                    var scroll = FindVisualChild<ScrollViewer>(list)
                        ?? throw new Xunit.Sdk.XunitException("笔记列表缺少滚动容器。");
                    var retryButton = FindRowButton(list, RowFor(window, target.NoteId)!, "重试上传");
                    Assert.NotNull(retryButton);

                    // 目标行滚到视口顶部后再触发上传：行自身就是刷新后要恢复的
                    // 视图锚点，失败/取消文案让该行变高也不会把它移出视口。
                    await ScrollTargetToViewportTopAsync(list, scroll, target.NoteId);
                    var visibleBefore = VisibleNoteIds(list, scroll);
                    var anchorTopBefore = RowTop(list, scroll, target.NoteId);
                    Assert.Contains(target.NoteId, visibleBefore);
                    Assert.True(anchorTopBefore.HasValue, "目标行在刷新前应有布局容器。");
                    Assert.InRange(anchorTopBefore!.Value, -5d, 5d);
                    Assert.True(
                        scroll.VerticalOffset > 0,
                        "需要非零浏览位置才能验证上传状态刷新后原位置保留。");
                    Assert.Equal(14, list.Items.Count);

                    // 1) 行内“重试上传”触发 503：可见失败、身份不变、可重试。
                    var rowBeforeFailureRefresh = RowFor(window, target.NoteId)!;
                    retryButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForAsync(
                        window,
                        () => handler.BeginRequests == 1
                              && RowFor(window, target.NoteId) is { } row
                              && row.UploadStatusText == "上传：上传失败",
                        "503 上传失败后的行状态");
                    AssertFailureCauseVisible(window);

                    var failedRow = RowFor(window, target.NoteId)!;
                    Assert.Equal("上传失败", failedRow.StatusSummaryText);
                    Assert.Equal("上传：上传失败", failedRow.UploadStatusText);
                    Assert.Contains("上次上传失败", failedRow.UploadErrorText, StringComparison.Ordinal);
                    Assert.Contains("HTTP 503", failedRow.UploadErrorText, StringComparison.Ordinal);
                    Assert.Equal(Visibility.Visible, failedRow.UploadRetryVisibility);
                    Assert.Equal(Visibility.Collapsed, failedRow.UploadCancelVisibility);
                    Assert.Equal(fixedVersionId, failedRow.RetryUploadVersionId);
                    var failedBinding = await WaitForBindingAsync(
                        store,
                        target.NoteId,
                        binding => binding.Phase == "Failed"
                                   && binding.UploadAttemptId != preloadedAttemptId);
                    Assert.NotEqual(preloadedAttemptId, failedBinding.UploadAttemptId);
                    Assert.Equal(fixedVersionId, failedBinding.LastVersionId);
                    Assert.NotEqual(Guid.Empty, failedBinding.UploadAttemptId ?? Guid.Empty);
                    Assert.Equal(target.NoteId, failedBinding.NoteId);
                    Assert.Contains("HTTP 503", failedBinding.UploadError, StringComparison.Ordinal);
                    var firstBegin = Assert.Single(handler.Begins);
                    Assert.Equal(target.NoteId.ToString("D"), firstBegin.NoteId);
                    Assert.Equal(fixedVersionId.ToString("D"), firstBegin.VersionId);
                    Assert.Null(firstBegin.BaseVersionId);
                    Assert.True(firstBegin.StorageConsent);
                    Assert.Equal(noteJsonBefore, await File.ReadAllTextAsync(notePath));
                    Assert.Equal(fixedVersionJsonBefore, await File.ReadAllTextAsync(fixedVersionPath));
                    Assert.Equal(currentVersionJsonBefore, await File.ReadAllTextAsync(currentVersionPath));
                    await WaitForRowsRebuiltAsync(
                        window,
                        target.NoteId,
                        rowBeforeFailureRefresh,
                        "503 失败后列表按持久化回执重建");
                    await WaitForAnchorAsync(
                        list,
                        scroll,
                        target.NoteId,
                        anchorTopBefore!.Value,
                        "503 失败后目标行仍停在原浏览位置");
                    AssertAnchorKept(
                        list,
                        scroll,
                        visibleBefore,
                        target.NoteId,
                        anchorTopBefore!.Value);

                    // 2) 再次行内重试进入上传中，随后行内取消：分片保留、同一版本可重试。
                    retryButton = FindRowButton(list, RowFor(window, target.NoteId)!, "重试上传");
                    Assert.NotNull(retryButton);
                    var rowBeforeCancelRefresh = RowFor(window, target.NoteId)!;
                    retryButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await handler.SlowBeginStarted.Task.WaitAsync(TimeSpan.FromSeconds(20));
                    await WaitForAsync(
                        window,
                        () => RowFor(window, target.NoteId) is { } row
                              && row.UploadCancelVisibility == Visibility.Visible,
                        "上传中的取消按钮");
                    var uploadingRow = RowFor(window, target.NoteId)!;
                    Assert.Equal("上传中", uploadingRow.StatusSummaryText);
                    Assert.Equal("上传：上传中", uploadingRow.UploadStatusText);
                    Assert.Equal(Visibility.Collapsed, uploadingRow.UploadRetryVisibility);
                    Assert.Contains("已记录本地上传状态", CloudStatus(window), StringComparison.Ordinal);
                    var uploadingBinding = await WaitForBindingAsync(
                        store,
                        target.NoteId,
                        binding => binding.Phase == "Uploading");
                    Assert.Equal(fixedVersionId, uploadingBinding.LastVersionId);
                    Assert.NotEqual(failedBinding.UploadAttemptId, uploadingBinding.UploadAttemptId);

                    var cancelButton = FindRowButton(list, uploadingRow, "取消上传");
                    Assert.NotNull(cancelButton);
                    cancelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var cancelFeedback = CloudStatus(window);
                    Assert.True(
                        cancelFeedback.StartsWith("正在取消上传", StringComparison.Ordinal)
                        || cancelFeedback.StartsWith("上传已取消", StringComparison.Ordinal),
                        $"取消后没有给出取消反馈：{cancelFeedback}");
                    await handler.SlowBeginCancelled.Task.WaitAsync(TimeSpan.FromSeconds(20));
                    await WaitForAsync(
                        window,
                        () => RowFor(window, target.NoteId) is { } row
                              && row.UploadStatusText == "上传：已取消",
                        "取消上传后的行状态");
                    Assert.Contains("上传已取消", CloudStatus(window), StringComparison.Ordinal);
                    var cancelStatus = CloudStatus(window);
                    Assert.True(
                        cancelStatus.Contains("可在同一固定版本上重试", StringComparison.Ordinal)
                        || cancelStatus.Contains("可在本篇重试", StringComparison.Ordinal),
                        $"取消状态没有指明可在原版本重试：{cancelStatus}");

                    var cancelledRow = RowFor(window, target.NoteId)!;
                    Assert.Equal("上传已取消", cancelledRow.StatusSummaryText);
                    Assert.Equal("上传：已取消", cancelledRow.UploadStatusText);
                    Assert.Contains("上次上传已取消", cancelledRow.UploadErrorText, StringComparison.Ordinal);
                    Assert.Equal(Visibility.Visible, cancelledRow.UploadRetryVisibility);
                    Assert.Equal(Visibility.Collapsed, cancelledRow.UploadCancelVisibility);
                    Assert.Equal(fixedVersionId, cancelledRow.RetryUploadVersionId);
                    var cancelledBinding = await WaitForBindingAsync(
                        store,
                        target.NoteId,
                        binding => binding.Phase == "Cancelled");
                    Assert.Equal(fixedVersionId, cancelledBinding.LastVersionId);
                    Assert.Equal(uploadingBinding.UploadAttemptId, cancelledBinding.UploadAttemptId);
                    Assert.Null(cancelledBinding.CurrentVersionId);
                    Assert.NotEqual(Guid.Empty, cancelledBinding.UploadAttemptId ?? Guid.Empty);
                    Assert.Contains("上传已取消", cancelledBinding.UploadError, StringComparison.Ordinal);
                    Assert.Equal(2, handler.Begins.Count);
                    Assert.All(handler.Begins, begin =>
                    {
                        Assert.Equal(target.NoteId.ToString("D"), begin.NoteId);
                        Assert.Equal(fixedVersionId.ToString("D"), begin.VersionId);
                    });
                    Assert.Equal(noteJsonBefore, await File.ReadAllTextAsync(notePath));
                    Assert.Equal(fixedVersionJsonBefore, await File.ReadAllTextAsync(fixedVersionPath));
                    Assert.Equal(currentVersionJsonBefore, await File.ReadAllTextAsync(currentVersionPath));
                    await WaitForRowsRebuiltAsync(
                        window,
                        target.NoteId,
                        rowBeforeCancelRefresh,
                        "取消后列表按持久化回执重建");
                    await WaitForAnchorAsync(
                        list,
                        scroll,
                        target.NoteId,
                        anchorTopBefore!.Value,
                        "取消后目标行仍停在原浏览位置");
                    AssertAnchorKept(
                        list,
                        scroll,
                        visibleBefore,
                        target.NoteId,
                        anchorTopBefore!.Value);
                }
                finally
                {
                    Close(window);
                }

                // 3) 重开：新 store/新窗口从磁盘读回“已取消”回执，同一版本仍可重试。
                SwapServices(reopenedProvider);
                var reopened = new NativeNotesWindow();
                try
                {
                    reopened.Show();
                    await reopened.Dispatcher.InvokeAsync(
                        () => { },
                        DispatcherPriority.ApplicationIdle);
                    await WaitForAsync(
                        reopened,
                        () => NoteRowCount(reopened) == 14,
                        "重开窗口初始笔记列表读取完成");
                    await WaitForAsync(
                        reopened,
                        () => RowFor(reopened, target.NoteId) is { UploadStatusText: "上传：已取消" },
                        "重开后的已取消回执");
                    var reopenedRow = RowFor(reopened, target.NoteId)!;
                    Assert.Equal("上传已取消", reopenedRow.StatusSummaryText);
                    Assert.Equal(Visibility.Visible, reopenedRow.UploadRetryVisibility);
                    Assert.Equal(fixedVersionId, reopenedRow.RetryUploadVersionId);
                    var reopenedBinding = Assert.Single(
                        await reopenedStore.ListCloudBindingsAsync(ServerUrl, AccountId));
                    Assert.Equal("Cancelled", reopenedBinding.Phase);
                    Assert.Equal(target.NoteId, reopenedBinding.NoteId);
                    Assert.Equal(fixedVersionId, reopenedBinding.LastVersionId);

                    var reopenedList = Assert.IsType<ListBox>(reopened.FindName("NotesList"));
                    var reopenedRetry = FindRowButton(
                        reopenedList,
                        RowFor(reopened, target.NoteId)!,
                        "重试上传");
                    Assert.NotNull(reopenedRetry);
                    reopenedRetry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    // 重开窗口未打开笔记，成功文案不会被“读取云端版本”的刷新覆盖。
                    await WaitForAsync(
                        reopened,
                        () => CloudStatus(reopened).Contains(
                            $"已上传并完成固定版本 {fixedVersionId.ToString("D")[..8]}。",
                            StringComparison.Ordinal),
                        "重开后的重试成功提示");
                    await WaitForAsync(
                        reopened,
                        () => reopenedHandler.CompleteRequests == 1
                              && RowFor(reopened, target.NoteId) is { } row
                              && row.UploadStatusText.StartsWith(
                                  "上传：",
                                  StringComparison.Ordinal)
                              && row.UploadRetryVisibility == Visibility.Collapsed,
                        "重开后的重试成功");
                    Assert.Contains(
                        $"已上传并完成固定版本 {fixedVersionId.ToString("D")[..8]}。",
                        CloudStatus(reopened),
                        StringComparison.Ordinal);
                    var begin = Assert.Single(reopenedHandler.Begins);
                    Assert.Equal(target.NoteId.ToString("D"), begin.NoteId);
                    Assert.Equal(fixedVersionId.ToString("D"), begin.VersionId);
                    var uploaded = Assert.Single(
                        await reopenedStore.ListCloudBindingsAsync(ServerUrl, AccountId));
                    Assert.Equal("Uploaded", uploaded.Phase);
                    Assert.Equal(target.NoteId, uploaded.NoteId);
                    Assert.Equal(fixedVersionId, uploaded.LastVersionId);
                    Assert.Equal(fixedVersionId, uploaded.CurrentVersionId);
                    Assert.Null(uploaded.UploadAttemptId);
                    Assert.Null(uploaded.UploadError);

                    var reloaded = await reopenedStore.LoadAsync(target.NoteId);
                    Assert.Equal(target.NoteId, reloaded.NoteId);
                    Assert.Equal(currentVersionId, reloaded.CurrentVersionId);
                    Assert.Equal(noteCreatedAt, reloaded.CreatedAt);
                    Assert.Equal(noteEditedAt, reloaded.UpdatedAt);
                    Assert.Equal(noteJsonBefore, await File.ReadAllTextAsync(notePath));
                    Assert.Equal(fixedVersionJsonBefore, await File.ReadAllTextAsync(fixedVersionPath));
                    Assert.Equal(currentVersionJsonBefore, await File.ReadAllTextAsync(currentVersionPath));
                }
                finally
                {
                    Close(reopened);
                }
            });
        }
        finally
        {
            SwapServices(previous);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExitPausesTheOriginalPhotoUploadAndReopenSendsOnlyTheMissingPart(bool lockReceipt)
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("退出暂停实测");
        note = await store.SaveAsync(note.NoteId, note.Title, "退出暂停正文");
        var priorVersionId = note.CurrentVersionId;
        var bytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        using var photo = new MemoryStream(bytes);
        note = await store.AddMaterialsAsync(note.NoteId,
            [new LocalNoteMaterialInput(photo, "原件.png", LocalNoteMaterialKind.Photo, "image/png")]);
        var versionIdsBeforeUpload = (await store.ListVersionsAsync(note.NoteId))
            .Select(version => version.VersionId)
            .Order()
            .ToArray();
        var manual = await store.CreateAsync("需手动重试");
        var seed = new LocalNoteCloudBinding
        {
            NoteId = note.NoteId, LastVersionId = note.CurrentVersionId, ServerUrl = ServerUrl, AccountId = AccountId,
            Phase = "Failed", UpdatedAt = DateTimeOffset.UtcNow, UploadAttemptId = Guid.NewGuid(),
        };
        await store.SaveCloudBindingAsync(seed);
        await store.SaveCloudBindingAsync(seed with { NoteId = manual.NoteId, LastVersionId = manual.CurrentVersionId,
            UploadAttemptId = Guid.NewGuid(), Phase = "Cancelled" });
        var bundle = await new ServerNoteMaterialBundleBuilder(store).BuildAsync(note.NoteId, note.CurrentVersionId);
        var first = new UploadHandler(bundle);
        var original = first.UploadingDto();
        Assert.Equal(3, original.Files.Count);
        var photoFile = Assert.Single(original.Files, file => file.Kind == "Photo");
        var photoIndex = photoFile.Index;
        foreach (var file in original.Files) file.UploadedParts.Clear();
        first.EnqueueBegin(() => Task.FromResult(UploadHandler.Json(new NoteMaterialUploadDtoApiResponse
        {
            Code = 0, Data = original, Message = "ok", Timestamp = DateTimeOffset.UtcNow,
        })));
        var secondPart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.BeforePart = async (index, token) =>
        {
            if (index == photoIndex)
            {
                secondPart.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            }
        };
        await using var provider = Services(
            store,
            first,
            automaticCleanupEnabled: false);
        var previous = SwapServices(provider);
        LocalNoteCloudBinding? paused = null;
        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    window.Show();
                    await window.AwaitInitializationForTestAsync();
                    Assert.True(await window.OpenNoteForTestAsync(note.NoteId));
                    var list = (ListBox)window.FindName("NotesList");
                    if (!list.IsVisible) ((Button)window.FindName("LibraryToggleButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var row = RowFor(window, note.NoteId)!;
                    list.ScrollIntoView(row);
                    list.UpdateLayout();
                    FindRowButton(list, row, "重试上传")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await secondPart.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    var inFlight = await new LocalNoteStore(_root).LoadCloudBindingAsync(
                        note.NoteId, ServerUrl, AccountId);
                    Assert.NotNull(inFlight);
                    Assert.Equal("Uploading", inFlight!.Phase);
                    var title = window.TitleBox.Text;
                    var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
                    using (var locked = lockReceipt ? File.Open(Path.Combine(_root, "cloud-bindings.json"),
                        FileMode.Open, FileAccess.Read, FileShare.None) : null)
                    {
                        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        var error = await Record.ExceptionAsync(() => window.PrepareUploadsForExitAsync(timeout.Token));
                        Assert.False(error is OperationCanceledException,
                            "退出未暂停正在传输的原件：首个分片已确认，第二个仍在传输。");
                        if (lockReceipt)
                        {
                            Assert.NotNull(error);
                            Assert.True(window.IsVisible);
                            Assert.Equal(handle, new System.Windows.Interop.WindowInteropHelper(window).Handle);
                            Assert.Equal(title, window.TitleBox.Text);
                        }
                        else Assert.Null(error);
                    }
                    if (lockReceipt) await window.PrepareUploadsForExitAsync(CancellationToken.None);
                    var pausedNow = await new LocalNoteStore(_root).LoadCloudBindingAsync(note.NoteId, ServerUrl, AccountId);
                    paused = pausedNow;
                    Assert.Equal("PausedForExit", pausedNow?.Phase);
                    Assert.Equal(note.CurrentVersionId, pausedNow!.LastVersionId);
                    Assert.Equal(inFlight.UploadTaskId, pausedNow.UploadTaskId);
                    Assert.Equal(inFlight.UploadAttemptId, pausedNow.UploadAttemptId);
                    Assert.Equal(inFlight.UploadSourceSha256, pausedNow.UploadSourceSha256);
                    Assert.Equal(SourceDigest(bundle), pausedNow.UploadSourceSha256);
                    Assert.Equal(1_048_576, pausedNow.UploadPartSize);
                    Assert.NotNull(pausedNow.ConfirmedUploadParts);
                    Assert.Equal(original.Files.Count, pausedNow.ConfirmedUploadParts!.Count);
                    foreach (var file in original.Files)
                    {
                        Assert.True(
                            pausedNow.ConfirmedUploadParts.TryGetValue(file.Index, out var parts),
                            $"暂停回执缺少文件 {file.Index} 的已确认分片："
                            + $"{pausedNow.ConfirmedUploadParts.Count} 项");
                        if (file.Index == photoIndex)
                        {
                            Assert.Empty(parts);
                        }
                        else
                        {
                            Assert.Equal(new[] { 0 }, parts);
                        }
                    }
                    Assert.Equal(0, first.CompleteRequests);
                }
                finally { Close(window); }
            });
            var prior = await new LocalNoteStore(_root).LoadVersionAsync(note.NoteId, priorVersionId);
            Assert.Equal("退出暂停正文", prior.Markdown);
            Assert.Empty(prior.Materials);
            Assert.Equal(bytes, await File.ReadAllBytesAsync((await store.ResolveMaterialFileAsync(note.NoteId,
                Assert.Single(note.Materials).MaterialId)).AbsolutePath));
            var reopenedStore = new LocalNoteStore(_root);
            var reopenedHandler = new UploadHandler(bundle);
            var partial = reopenedHandler.UploadingDto();
            foreach (var file in partial.Files)
            {
                file.UploadedParts = paused!.ConfirmedUploadParts!.TryGetValue(file.Index, out var parts)
                    ? parts.ToList()
                    : [];
            }
            reopenedHandler.EnqueueBegin(() => Task.FromResult(UploadHandler.Json(new NoteMaterialUploadDtoApiResponse
            {
                Code = 0, Data = partial, Message = "ok", Timestamp = DateTimeOffset.UtcNow,
            })));
            await using var reopenedProvider = Services(
                reopenedStore,
                reopenedHandler,
                automaticCleanupEnabled: false);
            SwapServices(reopenedProvider);
            await wpf.RunAsync(async () =>
            {
                var reopened = new NativeNotesWindow();
                try
                {
                    reopened.Show();
                    await WaitForAsync(reopened, () => reopenedHandler.CompleteRequests == 1, "重开后自动完成退出暂停的任务");
                    var begin = Assert.Single(reopenedHandler.Begins);
                    Assert.Equal(note.NoteId.ToString("D"), begin.NoteId);
                    Assert.Equal(note.CurrentVersionId.ToString("D"), begin.VersionId);
                    var sent = Assert.Single(reopenedHandler.PartBodies);
                    Assert.Equal(photoIndex, sent.Index);
                    Assert.Equal(bytes, sent.Bytes);
                    Assert.Equal("Cancelled", (await reopenedStore.LoadCloudBindingAsync(manual.NoteId, ServerUrl, AccountId))!.Phase);
                    var uploaded = await reopenedStore.LoadCloudBindingAsync(note.NoteId, ServerUrl, AccountId);
                    Assert.Equal("Uploaded", uploaded?.Phase);
                    Assert.True(await reopened.OpenNoteForTestAsync(note.NoteId));
                    Assert.Equal(note.Title, reopened.CurrentNoteForTest?.Title);
                    Assert.Equal(note.Markdown, reopened.CurrentNoteForTest?.Markdown);
                    Assert.Equal(versionIdsBeforeUpload, (await reopenedStore.ListVersionsAsync(note.NoteId))
                        .Select(version => version.VersionId)
                        .Order()
                        .ToArray());
                    var uploadedVersion = await reopenedStore.LoadVersionAsync(note.NoteId, note.CurrentVersionId);
                    Assert.Equal(LocalNotePayloadState.Cleaned, uploadedVersion.PayloadState);
                    var cleanup = Assert.IsType<LocalNotePayloadCleanupReceipt>(uploadedVersion.LastCleanup);
                    var cleaned = Assert.Single(cleanup.Materials);
                    Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)),
                        cleaned.ContentSha256, ignoreCase: true);
                }
                finally { Close(reopened); }
            });
        }
        finally { SwapServices(previous); }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private ServiceProvider Services(
        LocalNoteStore store,
        UploadHandler handler,
        bool automaticCleanupEnabled = true)
    {
        var api = new ApiClient(() => handler);
        api.SetAccessToken("synthetic-test-token");
        var recording = new WindowsRecordingService(
            store,
            new NoopCaptureFactory(),
            Path.Combine(_root, "recordings"));
        var storageSettings = automaticCleanupEnabled
            ? null
            : CreateDisabledStorageSettings();
        var cloud = new CloudNoteMaterialService(
            api,
            store,
            () => Scope(),
            storageSettings: storageSettings);
        return new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(recording)
            .AddSingleton(cloud)
            .AddSingleton(api)
            .BuildServiceProvider();
    }

    private LocalStorageCacheSettingsStore CreateDisabledStorageSettings()
    {
        var path = Path.Combine(_root, "storage-cache-settings.json");
        File.WriteAllText(
            path,
            JsonSerializer.Serialize(
                new LocalStorageCacheSettings(false, DateTimeOffset.UtcNow)));
        return new LocalStorageCacheSettingsStore(path);
    }

    private static CloudNoteAccountScope Scope()
        => new(ServerUrl, AccountId);

    private static IServiceProvider? SwapServices(IServiceProvider? provider)
    {
        var property = typeof(App).GetProperty(
            nameof(App.Services),
            BindingFlags.Public | BindingFlags.Static)!;
        var previous = (IServiceProvider?)property.GetValue(null);
        property.SetValue(null, provider);
        return previous;
    }

    private static void Close(Window window)
    {
        typeof(NativeNotesWindow)
            .GetField("_allowClose", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(window, true);
        window.Close();
    }

    private static NativeNoteListRow? RowFor(Window window, Guid noteId)
    {
        var list = (ListBox)window.FindName("NotesList");
        return list.Items
            .Cast<NativeNoteListRow>()
            .FirstOrDefault(row => row.Note.NoteId == noteId);
    }

    private static int NoteRowCount(Window window)
        => ((ListBox)window.FindName("NotesList")).Items.Count;

    private static string CloudStatus(Window window)
        => Assert.IsType<TextBlock>(window.FindName("CloudStatusText")).Text;

    private static string SourceDigest(ServerNoteMaterialBundle bundle)
    {
        var input = System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(bundle.InputJson));
        var manifest = System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(bundle.ManifestJson));
        return Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData([.. input, .. manifest]));
    }

    /// <summary>
    /// 失败文案有两条合法落点（窗口 catch 的“云端上传未完成…”与
    /// UploadStateChanged 的“上次上传失败…”）；两者都必须在界面给出具体原因。
    /// </summary>
    private static void AssertFailureCauseVisible(Window window)
    {
        var status = CloudStatus(window);
        Assert.Contains("HTTP 503", status, StringComparison.Ordinal);
        Assert.True(
            status.Contains("云端上传未完成；本机固定版本未修改。", StringComparison.Ordinal)
            || status.Contains("上次上传失败", StringComparison.Ordinal),
            $"失败状态没有给出可核对的文案：{status}");
    }

    private static async Task<LocalNoteCloudBinding> WaitForBindingAsync(
        LocalNoteStore store,
        Guid noteId,
        Func<LocalNoteCloudBinding, bool> predicate)
    {
        LocalNoteCloudBinding? latest = null;
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var bindings = await store.ListCloudBindingsAsync(ServerUrl, AccountId);
            latest = bindings.FirstOrDefault(binding => binding.NoteId == noteId);
            if (latest is not null && predicate(latest))
            {
                return latest;
            }

            await Task.Delay(50);
        }

        throw new Xunit.Sdk.XunitException(
            $"等待云端绑定状态超时；最后状态：{latest?.Phase ?? "<none>"}。");
    }

    private static async Task WaitForAsync(
        Window window,
        Func<bool> condition,
        string description)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            await window.Dispatcher.InvokeAsync(
                () => { },
                DispatcherPriority.ApplicationIdle);
            if (condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        var cloud = window is NativeNotesWindow ? CloudStatus(window) : "<未知>";
        throw new Xunit.Sdk.XunitException($"等待超时：{description}；当前云状态：{cloud}。");
    }

    private static async Task PumpAsync(Window window, int milliseconds)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (DateTime.UtcNow < deadline)
        {
            await window.Dispatcher.InvokeAsync(
                () => { },
                DispatcherPriority.ApplicationIdle);
            await Task.Delay(25);
        }
    }

    /// <summary>
    /// 把目标行滚到滚动容器顶部，使目标行本身成为刷新后要恢复的视图锚点。
    /// 目标行在下半段列表里，所以这同时保证了一个非零的浏览位置。
    /// </summary>
    private static async Task ScrollTargetToViewportTopAsync(
        ListBox list,
        ScrollViewer scroll,
        Guid noteId)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            await list.Dispatcher.InvokeAsync(
                () => { },
                DispatcherPriority.ApplicationIdle);
            list.UpdateLayout();
            if (RowTop(list, scroll, noteId) is not { } top)
            {
                list.ScrollIntoView(
                    list.Items.Cast<NativeNoteListRow>()
                        .First(row => row.Note.NoteId == noteId));
                await Task.Delay(50);
                continue;
            }

            if (Math.Abs(top) <= 4)
            {
                return;
            }

            scroll.ScrollToVerticalOffset(scroll.VerticalOffset + top);
            await Task.Delay(50);
        }

        throw new Xunit.Sdk.XunitException(
            $"无法把目标行滚到视口顶部；当前顶部位置 {RowTop(list, scroll, noteId)?.ToString() ?? "<none>"}。");
    }

    /// <summary>
    /// 列表刷新会重建行对象，所以“行实例换了”是这一轮刷新已落地的可靠信号；
    /// 之后才能断言视口恢复，否则会在刷新前读到尚未变化的位置。
    /// </summary>
    private static async Task WaitForRowsRebuiltAsync(
        Window window,
        Guid noteId,
        NativeNoteListRow previous,
        string description)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            await window.Dispatcher.InvokeAsync(
                () => { },
                DispatcherPriority.ApplicationIdle);
            if (RowFor(window, noteId) is { } current
                && !ReferenceEquals(current, previous))
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new Xunit.Sdk.XunitException($"等待超时：{description}。");
    }

    /// <summary>
    /// 视口恢复在 DispatcherPriority.Loaded 上异步执行，所以先等到锚点行
    /// 的视口顶部位置回到刷新前的值；恢复逻辑失效时这里会超时而明确报错。
    /// </summary>
    private static async Task WaitForAnchorAsync(
        ListBox list,
        ScrollViewer scroll,
        Guid anchorNoteId,
        double anchorTopBefore,
        string description)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            await list.Dispatcher.InvokeAsync(
                () => { },
                DispatcherPriority.ApplicationIdle);
            list.UpdateLayout();
            if (RowTop(list, scroll, anchorNoteId) is { } top
                && Math.Abs(top - anchorTopBefore) <= 40)
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new Xunit.Sdk.XunitException(
            $"等待超时：{description}；锚点行当前顶部位置 {RowTop(list, scroll, anchorNoteId)?.ToString() ?? "<none>"}，"
            + $"刷新前 {anchorTopBefore}。");
    }

    /// <summary>
    /// 行刷新后，目标行仍在视口内，且相对滚动容器顶部的位置基本不变。
    /// 失败/取消文案会让该行自身变高，绝对滚动偏移随之变化并不代表丢位置；
    /// 被保留的是视图锚点，所以按目标行的视口顶部位置比较。
    /// </summary>
    private static void AssertAnchorKept(
        ListBox list,
        ScrollViewer scroll,
        HashSet<Guid> visibleBefore,
        Guid anchorNoteId,
        double anchorTopBefore)
    {
        list.UpdateLayout();
        var visibleAfter = VisibleNoteIds(list, scroll);
        Assert.True(
            visibleAfter.Overlaps(visibleBefore),
            "上传状态刷新后原可见笔记不在浏览位置内。");
        Assert.Contains(anchorNoteId, visibleAfter);
        var anchorTopAfter = RowTop(list, scroll, anchorNoteId);
        Assert.True(anchorTopAfter.HasValue, "原视图锚点行在刷新后不再有布局容器。");
        Assert.InRange(Math.Abs(anchorTopAfter!.Value - anchorTopBefore), 0d, 40d);
    }

    private static double? RowTop(ListBox list, ScrollViewer scrollViewer, Guid noteId)
    {
        var row = list.Items
            .Cast<NativeNoteListRow>()
            .FirstOrDefault(item => item.Note.NoteId == noteId);
        if (row is null
            || list.ItemContainerGenerator.ContainerFromItem(row) is not FrameworkElement container)
        {
            return null;
        }

        return container.TranslatePoint(new Point(0, 0), scrollViewer).Y;
    }

    private static HashSet<Guid> VisibleNoteIds(ListBox list, ScrollViewer scrollViewer)
    {
        var visible = new HashSet<Guid>();
        for (var index = 0; index < list.Items.Count; index++)
        {
            if (list.ItemContainerGenerator.ContainerFromIndex(index)
                    is not FrameworkElement container
                || container.ActualHeight <= 0)
            {
                continue;
            }

            var top = container.TranslatePoint(new Point(0, 0), scrollViewer).Y;
            if (top + container.ActualHeight <= 0 || top >= scrollViewer.ViewportHeight)
            {
                continue;
            }

            visible.Add(((NativeNoteListRow)list.Items[index]).Note.NoteId);
        }

        return visible;
    }

    private static Button? FindRowButton(ListBox list, NativeNoteListRow row, string content)
    {
        list.ScrollIntoView(row);
        list.UpdateLayout();
        if (list.ItemContainerGenerator.ContainerFromItem(row) is not DependencyObject container)
        {
            return null;
        }

        return FindVisualChildren<Button>(container)
            .FirstOrDefault(button =>
                string.Equals(button.Content as string, content, StringComparison.Ordinal));
    }

    private static T? FindVisualChild<T>(DependencyObject parent)
        where T : DependencyObject
        => FindVisualChildren<T>(parent).FirstOrDefault();

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent)
        where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match)
            {
                yield return match;
            }

            foreach (var nested in FindVisualChildren<T>(child))
            {
                yield return nested;
            }
        }
    }

    private sealed record BeginRecord(
        string NoteId,
        string VersionId,
        string? BaseVersionId,
        bool StorageConsent);

    /// <summary>
    /// 只实现固定版本上传协议：GET 版本列表、POST begin、PUT 分片、POST complete。
    /// begin 由队列控制（失败 503 / 挂起等待取消 / 成功），用于可重复的窗口路径。
    /// </summary>
    private sealed class UploadHandler(ServerNoteMaterialBundle bundle) : HttpMessageHandler
    {
        private readonly object _sync = new();
        private readonly Queue<Func<CancellationToken, Task<HttpResponseMessage>>> _beginResponses =
            new();
        private readonly List<BeginRecord> _begins = [];
        private readonly List<NoteMaterialUploadDto> _versions = [];
        private int _completeRequests;

        public TaskCompletionSource SlowBeginStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource SlowBeginCancelled { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int BeginRequests
        {
            get
            {
                lock (_sync)
                {
                    return _begins.Count;
                }
            }
        }

        public int CompleteRequests => Volatile.Read(ref _completeRequests);
        public Func<int, CancellationToken, Task>? BeforePart { get; set; }
        public System.Collections.Concurrent.ConcurrentQueue<(int Index, byte[] Bytes)> PartBodies { get; } = new();

        public IReadOnlyList<BeginRecord> Begins
        {
            get
            {
                lock (_sync)
                {
                    return _begins.ToList();
                }
            }
        }

        public void EnqueueBegin(Func<Task<HttpResponseMessage>> response)
            => EnqueueBegin(_ => response());

        public void EnqueueBegin(Func<CancellationToken, Task<HttpResponseMessage>> response)
        {
            lock (_sync)
            {
                _beginResponses.Enqueue(response);
            }
        }

        public NoteMaterialUploadDto UploadingDto()
            => UploadDto(phase: "Uploading");

        public static HttpResponseMessage Json<T>(T value)
            => new(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(
                        value,
                        new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                    Encoding.UTF8,
                    "application/json"),
            };

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post
                && string.Equals(path, "/api/v1/native-notes/versions", StringComparison.Ordinal))
            {
                using var document = JsonDocument.Parse(
                    await request.Content!.ReadAsStringAsync(cancellationToken));
                var root = document.RootElement;
                lock (_sync)
                {
                    _begins.Add(new BeginRecord(
                        root.GetProperty("noteId").GetString()!,
                        root.GetProperty("versionId").GetString()!,
                        root.TryGetProperty("baseVersionId", out var baseVersion)
                            ? baseVersion.GetString()
                            : null,
                        root.GetProperty("storageConsent").GetBoolean()));
                }

                Func<CancellationToken, Task<HttpResponseMessage>> factory;
                lock (_sync)
                {
                    factory = _beginResponses.Count > 0
                        ? _beginResponses.Dequeue()
                        : _ => Task.FromResult(
                            new HttpResponseMessage(HttpStatusCode.NotImplemented));
                }

                return await factory(cancellationToken);
            }

            if (request.Method == HttpMethod.Get
                && path.StartsWith("/api/v1/native-notes/", StringComparison.Ordinal)
                && path.EndsWith("/versions", StringComparison.Ordinal))
            {
                List<NoteMaterialUploadDto> versions;
                lock (_sync)
                {
                    versions = _versions.ToList();
                }

                return Json(new NoteMaterialUploadDtoIReadOnlyListApiResponse
                {
                    Code = 0,
                    Data = versions,
                    Message = "ok",
                    Timestamp = DateTimeOffset.UtcNow,
                });
            }

            if (request.Method == HttpMethod.Post
                && path.EndsWith("/complete", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _completeRequests);
                var uploaded = UploadDto(phase: "Uploaded");
                lock (_sync)
                {
                    _versions.Add(uploaded);
                }

                return Json(new NoteMaterialUploadDtoApiResponse
                {
                    Code = 0,
                    Data = uploaded,
                    Message = "ok",
                    Timestamp = DateTimeOffset.UtcNow,
                });
            }

            if (request.Method == HttpMethod.Put
                && path.Contains("/parts/", StringComparison.Ordinal))
            {
                var index = int.Parse(path.Split('/')[^3]);
                var body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
                if (BeforePart is not null) await BeforePart(index, cancellationToken);
                PartBodies.Enqueue((index, body));
                return Json(new StringApiResponse
                {
                    Code = 0,
                    Data = "ok",
                    Message = "ok",
                    Timestamp = DateTimeOffset.UtcNow,
                });
            }

            if (request.Method == HttpMethod.Get
                && string.Equals(
                    path,
                    "/api/v1/native-notes/derived-artifacts",
                    StringComparison.Ordinal))
            {
                return Json(new NoteDerivedArtifactDtoIReadOnlyListApiResponse
                {
                    Code = 0,
                    Data = [],
                    Message = "ok",
                    Timestamp = DateTimeOffset.UtcNow,
                });
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private NoteMaterialUploadDto UploadDto(string phase)
        {
            var now = DateTimeOffset.UtcNow;
            var files = bundle.Files.Select((file, index) => new NoteMaterialUploadFileDto
            {
                Index = index,
                Kind = file.Kind,
                PartCount = file.SizeBytes == 0 ? 0 : 1,
                Path = file.Path,
                Sha256 = file.Sha256,
                SizeBytes = file.SizeBytes,
                UploadedParts = file.SizeBytes == 0 ? new List<int>() : [0],
            }).ToList();
            return new NoteMaterialUploadDto
            {
                BaseVersionId = null,
                CreatedAt = now,
                CurrentVersionId = phase == "Uploaded"
                    ? bundle.VersionId.ToString("D")
                    : null,
                ExpiresAt = now.AddHours(1),
                Files = files,
                HasConflict = false,
                IsCurrent = phase == "Uploaded",
                Limits = new NoteMaterialUploadLimitsDto
                {
                    MaxFiles = 100_000,
                    MaxMetadataCharacters = 8_388_608,
                    MaxPendingVersions = 20,
                    MaxUserReservedBytes = 64L * 1024 * 1024 * 1024,
                    MaxVersionBytes = 64L * 1024 * 1024 * 1024,
                    MaxVersionsPerUser = 10_000,
                    PartSizeBytes = 1_048_576,
                    UploadExpiryHours = 24,
                },
                NoteId = bundle.NoteId.ToString("D"),
                Phase = phase,
                VersionId = bundle.VersionId.ToString("D"),
            };
        }
    }

    private sealed class NoopCaptureFactory : IAudioCaptureBackendFactory
    {
        public IAudioCaptureBackend Create(int sampleRate, short channels, short bitsPerSample)
            => new NoopCapture();
    }

    private sealed class NoopCapture : IAudioCaptureBackend
    {
        public event Action<byte[]>? DataAvailable
        {
            add { }
            remove { }
        }

        public void Start()
        {
        }

        public void Stop()
        {
        }

        public void Dispose()
        {
        }
    }
}
