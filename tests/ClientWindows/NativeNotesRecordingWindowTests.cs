using System.ComponentModel;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Pim.Client.App;
using Pim.Client.Core.Models;
using Pim.Client.Core.Services;
using Pim.Client.Core.Services.Notes;
using Xunit;
using Button = System.Windows.Controls.Button;
using Forms = System.Windows.Forms;
using ListBox = System.Windows.Controls.ListBox;
using Panel = System.Windows.Controls.Panel;
using TextBox = System.Windows.Controls.TextBox;
using WpfApplication = System.Windows.Application;

namespace Pim.Client.App.Tests;

[Collection(WpfApplicationCollection.Name)]
public sealed class NativeNotesRecordingWindowTests(WpfApplicationFixture wpf) : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "pim-native-notes-recording-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task RecordingRowShowsTheCumulativeTimeAndFreezesItWhilePaused()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("两次已完成录音");
        var other = await store.CreateAsync("未录音");
        using var first = new MemoryStream([0, 0]);
        using var second = new MemoryStream([0, 1]);
        note = await store.AddMaterialsAsync(note.NoteId,
        [
            new(first, "45 分钟.wav", LocalNoteMaterialKind.Recording, "audio/wav",
                DurationMilliseconds: 45 * 60 * 1000, RecordingId: Guid.NewGuid()),
            new(second, "20 分钟.wav", LocalNoteMaterialKind.Recording, "audio/wav",
                DurationMilliseconds: 20 * 60 * 1000, RecordingId: Guid.NewGuid()),
        ]);
        var capture = new WindowCaptureFactory();
        await using var recording = new WindowsRecordingService(store, capture, Path.Combine(_root, "recordings"));
        var api = new ApiClient(() => new ThrowingHandler());
        await using var provider = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(recording)
            .AddSingleton(new CloudNoteMaterialService(api, store, () => null))
            .AddSingleton(api)
            .BuildServiceProvider();
        var appServices = typeof(App).GetProperty(nameof(App.Services), BindingFlags.Public | BindingFlags.Static)!;
        var previous = (IServiceProvider?)appServices.GetValue(null);
        appServices.SetValue(null, provider);
        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow { Width = 1280 };
                try
                {
                    window.Show();
                    Assert.True(await window.OpenNoteForTestAsync(note.NoteId));
                    var list = Assert.IsType<ListBox>(window.FindName("NotesList"));
                    var row = Assert.Single(list.Items.OfType<NativeNoteListRow>(), item => item.Note.NoteId == note.NoteId);
                    var otherRow = Assert.Single(list.Items.OfType<NativeNoteListRow>(), item => item.Note.NoteId == other.NoteId);
                    Assert.Equal("累计录音 1:05:00 · 2 段", row.RecordingText);
                    Assert.Equal("无录音", otherRow.RecordingText);
                    var created = row.CreatedText;
                    var edited = row.UpdatedText;
                    await window.ToggleRecordingAsync();
                    capture.Last.Emit([0, 0, 0, 32]);
                    Assert.Contains("录音中", row.RecordingText, StringComparison.Ordinal);

                    var pause = Assert.IsType<Button>(window.FindName("PauseRecordingButton"));
                    Assert.Equal(Visibility.Visible, pause.Visibility);
                    pause.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var paused = recording.CurrentState;
                    var pausedText = row.RecordingText;
                    Assert.Equal(WindowsRecordingPhase.Suspended, paused.Phase);
                    await Task.Delay(1100);
                    Assert.Equal(paused.Elapsed, recording.CurrentState.Elapsed);
                    Assert.Equal(pausedText, row.RecordingText);
                    var resume = Assert.IsType<Button>(window.FindName("ContinueRecordingButton"));
                    Assert.Equal(Visibility.Visible, resume.Visibility);
                    resume.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForWindowAsync(
                        window,
                        () => recording.CurrentState.Phase
                            == WindowsRecordingPhase.Recording,
                        "继续按钮应恢复采集");
                    capture.Last!.Emit(PcmSamples(1_600));
                    await WaitForWindowAsync(
                        window,
                        () => recording.CurrentState.Elapsed > paused.Elapsed,
                        "继续后累计时长应随新样本推进");
                    Assert.Equal(paused.RecordingId, recording.CurrentState.RecordingId);
                    Assert.Contains("录音中", row.RecordingText, StringComparison.Ordinal);
                    Assert.Equal(created, row.CreatedText);
                    Assert.Equal(edited, row.UpdatedText);
                    Assert.Equal(note.UpdatedAt, (await store.LoadAsync(note.NoteId)).UpdatedAt);
                    Assert.Equal("无录音", otherRow.RecordingText);
                    Assert.Contains("已暂停", pausedText, StringComparison.Ordinal);
                    IsolatedApiEnvironment.Trace($"[RECORDING-ROW] note={note.NoteId:D} "
                        + $"saved=45m+20m paused={pausedText} resumed={row.RecordingText} "
                        + $"creation={created} edit={edited} other={otherRow.RecordingText}");
                }
                finally
                {
                    typeof(NativeNotesWindow).GetField("_allowClose", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .SetValue(window, true);
                    window.Close();
                }
            });
        }
        finally
        {
            appServices.SetValue(null, previous);
        }
    }

    /// <summary>
    /// A02-03：列表行必须按真实交付的 PCM 样本跨秒更新。0.6 秒样本显示
    /// 00:00；暂停后等待一秒以上仍冻结；继续并交付到累计 1.0 秒后显示 00:01。
    /// </summary>
    [Fact]
    public async Task RecordingRowCrossesSecondBoundaryOnlyAfterDeliveredSamples()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("跨秒录音");
        var other = await store.CreateAsync("未录音");
        var capture = new WindowCaptureFactory();
        await using var recording = new WindowsRecordingService(
            store,
            capture,
            Path.Combine(_root, "recordings"));
        var api = new ApiClient(() => new ThrowingHandler());
        await using var provider = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(recording)
            .AddSingleton(new CloudNoteMaterialService(api, store, () => null))
            .AddSingleton(api)
            .BuildServiceProvider();
        var appServices = typeof(App).GetProperty(
            nameof(App.Services),
            BindingFlags.Public | BindingFlags.Static)!;
        var previous = (IServiceProvider?)appServices.GetValue(null);
        appServices.SetValue(null, provider);
        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow { Width = 1280 };
                try
                {
                    window.Show();
                    Assert.True(await window.OpenNoteForTestAsync(note.NoteId));
                    var list = Assert.IsType<ListBox>(window.FindName("NotesList"));
                    var row = Assert.Single(
                        list.Items.OfType<NativeNoteListRow>(),
                        item => item.Note.NoteId == note.NoteId);
                    var otherRow = Assert.Single(
                        list.Items.OfType<NativeNoteListRow>(),
                        item => item.Note.NoteId == other.NoteId);

                    await window.ToggleRecordingAsync();
                    await Task.Delay(1100);
                    Assert.Equal("累计录音 00:00 · 录音中 00:00", row.RecordingText);
                    capture.Last!.Emit(PcmSamples(9_600));
                    await WaitForWindowAsync(
                        window,
                        () => recording.CurrentState.Elapsed
                            == TimeSpan.FromMilliseconds(600),
                        "交付 0.6 秒样本后累计时长应为 600 毫秒");
                    Assert.Equal("累计录音 00:00 · 录音中 00:00", row.RecordingText);
                    Assert.Equal("无录音", otherRow.RecordingText);

                    var pause = Assert.IsType<Button>(
                        window.FindName("PauseRecordingButton"));
                    pause.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForWindowAsync(
                        window,
                        () => recording.CurrentState.Phase
                            == WindowsRecordingPhase.Suspended,
                        "暂停按钮应冻结当前录音");
                    var paused = recording.CurrentState;
                    var pausedText = row.RecordingText;
                    Assert.Equal(TimeSpan.FromMilliseconds(600), paused.Elapsed);
                    Assert.Equal(
                        "累计录音 00:00 · 录音已暂停 00:00",
                        pausedText);
                    await Task.Delay(1100);
                    Assert.Equal(paused.Elapsed, recording.CurrentState.Elapsed);
                    Assert.Equal(pausedText, row.RecordingText);

                    var resume = Assert.IsType<Button>(
                        window.FindName("ContinueRecordingButton"));
                    resume.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForWindowAsync(
                        window,
                        () => recording.CurrentState.Phase
                            == WindowsRecordingPhase.Recording,
                        "继续按钮应恢复采集");
                    capture.Last!.Emit(PcmSamples(6_400));
                    await WaitForWindowAsync(
                        window,
                        () => recording.CurrentState.Elapsed == TimeSpan.FromSeconds(1),
                        "继续并交付 0.4 秒样本后累计时长应为一秒");
                    Assert.Equal("累计录音 00:01 · 录音中 00:01", row.RecordingText);
                    Assert.Equal("无录音", otherRow.RecordingText);
                }
                finally
                {
                    typeof(NativeNotesWindow).GetField(
                            "_allowClose",
                            BindingFlags.Instance | BindingFlags.NonPublic)!
                        .SetValue(window, true);
                    window.Close();
                }
            });
        }
        finally
        {
            appServices.SetValue(null, previous);
        }
    }

    [Fact]
    public async Task TrayCreationOpensAnEditableNoteAndCanReturnToThePausedRecording()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var existing = await store.CreateAsync("已有笔记");
        var captureFactory = new WindowCaptureFactory();
        var recording = new WindowsRecordingService(
            store,
            captureFactory,
            Path.Combine(_root, "recordings"));
        var api = new ApiClient(() => new ThrowingHandler());
        var cloud = new CloudNoteMaterialService(api, store, () => null);
        await using var provider = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(recording)
            .AddSingleton(cloud)
            .AddSingleton(api)
            .BuildServiceProvider();

        await wpf.RunAsync(async () =>
        {
            var appServices = typeof(App).GetProperty(nameof(App.Services))!;
            var previous = appServices.GetValue(null);
            appServices.SetValue(null, provider);
            try
            {
                using var tray = new TrayIcon();
                using var menu = new Forms.ContextMenuStrip();
                tray.BuildContextMenu(menu);
                var create = MenuItem(menu, "新建笔记");
                var returnToRecording = MenuItem(menu, "返回正在录音的笔记");
                Assert.False(returnToRecording.Enabled);

                create.PerformClick();
                var window = Assert.Single(WpfApplication.Current.Windows.OfType<NativeNotesWindow>());
                var state = Assert.IsType<NativeNoteWindowState>(window.DataContext);
                var title = Assert.IsType<TextBox>(window.FindName("TitleBox"));
                var saveState = Assert.IsType<TextBlock>(window.FindName("SaveStateText"));
                await WaitForAsync(() => state.NoteId is { } id
                    && id != existing.NoteId && saveState.Text == "已加载固定版本");
                var recordingNoteId = state.NoteId!.Value;
                Assert.Equal("未命名笔记", title.Text);
                Assert.True(title.IsEnabled);
                Assert.False(recording.IsRecording);
                Assert.Equal(2, (await store.ListAsync()).Count);

                title.Text = "会议记录";
                Click(window, "RecordButton");
                await WaitForAsync(() => recording.IsRecording);
                captureFactory.Last.Emit([0, 0, 0, 32]);
                Assert.True(recording.Pause());
                var recordingId = recording.CurrentState.RecordingId;
                Assert.NotNull(recordingId);
                tray.ApplyRecordingState(recording.CurrentState);
                Assert.True(create.Enabled);
                Assert.True(returnToRecording.Enabled);

                title.Text = "会议记录已补字";
                var operations = Assert.IsType<NativeNoteOperationCoordinator>(
                    typeof(NativeNotesWindow)
                        .GetField("_operations", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .GetValue(window));
                using (var blocker = operations.TryBeginOperation()!)
                {
                    await blocker.EnterSerializedAsync();
                    try
                    {
                        Click(window, "NewNoteButton");
                        create.PerformClick();
                    }
                    finally
                    {
                        blocker.ExitSerialized();
                    }
                }

                await WaitForAsync(() => state.NoteId is { } id && id != recordingNoteId
                    && id != existing.NoteId && saveState.Text == "已加载固定版本");
                var secondNoteId = state.NoteId;
                Assert.Equal(3, (await store.ListAsync()).Count);
                Assert.Equal(recordingId, recording.CurrentState.RecordingId);
                Assert.Equal(recordingNoteId, recording.CurrentState.NoteId);
                Assert.Equal(WindowsRecordingPhase.Suspended, recording.CurrentState.Phase);

                MenuItem(menu, "打开笔记").PerformClick();
                Assert.Same(window, Assert.Single(WpfApplication.Current.Windows.OfType<NativeNotesWindow>()));
                Assert.Equal(secondNoteId, state.NoteId);

                var returnButton = Assert.IsType<Button>(window.FindName("ReturnToRecordingButton"));
                Assert.True(returnButton.IsVisible);
                Assert.Equal("返回录音：会议记录已补字", returnButton.Content);
                Click(window, "ReturnToRecordingButton");
                await WaitForAsync(() => state.NoteId == recordingNoteId
                    && saveState.Text == "已加载固定版本");
                Assert.Equal("会议记录已补字", title.Text);

                var list = Assert.IsType<ListBox>(window.FindName("NotesList"));
                list.SelectedItem = Assert.Single(
                    list.Items.OfType<NativeNoteListRow>(), row => row.Note.NoteId == secondNoteId);
                await WaitForAsync(() => state.NoteId == secondNoteId
                    && saveState.Text == "已加载固定版本");
                returnToRecording.PerformClick();
                await WaitForAsync(() => state.NoteId == recordingNoteId
                    && saveState.Text == "已加载固定版本");
                Assert.Equal(recordingId, recording.CurrentState.RecordingId);
                Assert.Equal(WindowsRecordingPhase.Suspended, recording.CurrentState.Phase);
                Assert.Empty((await store.LoadAsync(secondNoteId!.Value)).Materials);
                Assert.Equal(3, (await store.ListAsync()).Count);

                using (var blocker = operations.TryBeginOperation()!)
                {
                    await blocker.EnterSerializedAsync();
                    try
                    {
                        create.PerformClick();
                        list.SelectedItem = Assert.Single(
                            list.Items.OfType<NativeNoteListRow>(), row => row.Note.NoteId == existing.NoteId);
                    }
                    finally
                    {
                        blocker.ExitSerialized();
                    }
                }

                await WaitForAsync(() => state.NoteId == existing.NoteId
                    && saveState.Text == "已加载固定版本");
                Assert.Equal(4, (await store.ListAsync()).Count);
                Assert.Equal(recordingNoteId, recording.CurrentNoteId);
            }
            finally
            {
                foreach (var window in WpfApplication.Current.Windows.OfType<NativeNotesWindow>().ToArray())
                {
                    typeof(NativeNotesWindow)
                        .GetField("_allowClose", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .SetValue(window, true);
                    window.Close();
                }

                appServices.SetValue(null, previous);
            }
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EntryPreservesInputTypedAfterTheFirstSaveSnapshot(bool create)
    {
        await WithNoteEntryWindowAsync(async (window, store, _, _) =>
        {
            var original = await store.CreateAsync("原篇");
            original = await store.SaveAsync(original.NoteId, original.Title, "原正文");
            var other = await store.CreateAsync("另一篇");
            Assert.True(await window.OpenNoteAsync(original.NoteId));
            var state = Assert.IsType<NativeNoteWindowState>(window.DataContext);
            var title = Assert.IsType<TextBox>(window.FindName("TitleBox"));
            var editor = BodyEditor(window);
            title.Text = "首批保存标题";
            editor.Text = "首批保存正文";

            var gate = StoreGate(store);
            await gate.WaitAsync();
            Task entry;
            try
            {
                entry = create ? window.CreateNewNoteAsync() : window.OpenNoteAsync(other.NoteId);
                Assert.False(entry.IsCompleted);
                Assert.Equal(original.NoteId, state.NoteId);
                title.Text = "保存等候期间补写标题";
                editor.Text = "保存等候期间补写正文";
            }
            finally
            {
                gate.Release();
            }

            await entry.WaitAsync(TimeSpan.FromSeconds(10));
            var openedId = Assert.IsType<Guid>(state.NoteId);
            Assert.NotEqual(original.NoteId, openedId);
            Assert.Equal(create ? 3 : 2, (await store.ListAsync()).Count);
            if (!create)
            {
                Assert.Equal(other.NoteId, openedId);
            }

            var reopened = new LocalNoteStore(store.Root);
            var saved = await reopened.LoadAsync(original.NoteId);
            Assert.Equal("保存等候期间补写标题", saved.Title);
            Assert.Equal("保存等候期间补写正文", saved.Markdown);
            Assert.Equal(string.Empty, (await reopened.LoadAsync(openedId)).Markdown);
        });
    }

    [Fact]
    public async Task ClosingWithPendingEditsLocksTheEditorUntilTheOriginalNoteIsSaved()
    {
        await WithNoteEntryWindowAsync(async (window, store, _, _) =>
        {
            var note = await store.CreateAsync("原篇");
            Assert.True(await window.OpenNoteAsync(note.NoteId));
            var title = Assert.IsType<TextBox>(window.FindName("TitleBox"));
            var editor = BodyEditor(window);
            Assert.True(title.IsEnabled && !title.IsReadOnly);
            Assert.True(editor.IsEnabled && !editor.IsReadOnly);
            title.Text = "关窗前的标题";
            editor.Text = "关窗前的正文";

            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.SetResult();
            var gate = StoreGate(store);
            await gate.WaitAsync();
            bool titleCanBeEdited;
            bool bodyCanBeEdited;
            try
            {
                window.Close();
                Assert.True(window.IsVisible);
                Assert.False(closed.Task.IsCompleted);
                titleCanBeEdited = title.IsEnabled && !title.IsReadOnly;
                bodyCanBeEdited = editor.IsEnabled && !editor.IsReadOnly;
                window.Close();
                Assert.False(closed.Task.IsCompleted);
            }
            finally
            {
                gate.Release();
            }

            await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var saved = await new LocalNoteStore(store.Root).LoadAsync(note.NoteId);
            Assert.Equal("关窗前的标题", saved.Title);
            Assert.Equal("关窗前的正文", saved.Markdown);
            Assert.False(titleCanBeEdited, "关窗等待落盘时标题仍可编辑。");
            Assert.False(bodyCanBeEdited, "关窗等待落盘时正文仍可编辑。");
        });
    }

    [Fact]
    public async Task ClosingAfterRevertingAnInFlightAutosavePersistsTheRestoredText()
    {
        await WithNoteEntryWindowAsync(async (window, store, _, _) =>
        {
            var note = await store.CreateAsync("原有标题 A");
            note = await store.SaveAsync(note.NoteId, note.Title, "原有正文 A");
            Assert.True(await window.OpenNoteAsync(note.NoteId));
            var title = Assert.IsType<TextBox>(window.FindName("TitleBox"));
            var editor = BodyEditor(window);
            var timer = Assert.IsType<DispatcherTimer>(typeof(NativeNotesWindow)
                .GetField("_saveTimer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window));
            var tick = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.SetResult();
            EventHandler observeTick = (_, _) => tick.TrySetResult();
            var gate = StoreGate(store);
            await gate.WaitAsync();
            bool waitedForSave;
            try
            {
                timer.Tick += observeTick;
                title.Text = "自动保存标题 B";
                editor.Text = "自动保存正文 B";
                // The window's Tick handler has already captured B and reached the store gate.
                await tick.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.False(timer.IsEnabled);

                title.Text = note.Title;
                editor.Text = note.Markdown;
                window.Close();
                waitedForSave = !closed.Task.IsCompleted && window.IsVisible;
            }
            finally
            {
                timer.Tick -= observeTick;
                gate.Release();
            }

            await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // Read through the original gate to let the queued write finish before reopening.
            await store.LoadAsync(note.NoteId);
            var saved = await new LocalNoteStore(store.Root).LoadAsync(note.NoteId);
            Assert.Equal(note.Title, saved.Title);
            Assert.Equal(note.Markdown, saved.Markdown);
            Assert.True(waitedForSave);
        });
    }

    [Fact]
    public async Task FailedCloseSaveLeavesTheOriginalDraftEditableAndCanBeRetried()
    {
        await WithNoteEntryWindowAsync(async (window, store, _, _) =>
        {
            var note = await store.CreateAsync("原篇");
            Assert.True(await window.OpenNoteAsync(note.NoteId));
            var title = Assert.IsType<TextBox>(window.FindName("TitleBox"));
            var editor = BodyEditor(window);
            title.Text = "等待保存的标题";
            editor.Text = "等待保存的正文";

            var saveState = Assert.IsType<TextBlock>(window.FindName("SaveStateText"));
            var notePath = Path.Combine(store.Root, "notes", note.NoteId.ToString("N"), "note.json");
            using (File.Open(notePath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                window.Close();
                await WaitForAsync(() => saveState.Text == "保存失败，窗口保持打开以保护当前正文");
                Assert.True(window.IsVisible);
                Assert.True(title.IsVisible && title.IsEnabled && !title.IsReadOnly);
                Assert.True(editor.IsVisible && editor.IsEnabled && !editor.IsReadOnly);
                Assert.Equal("等待保存的标题", title.Text);
                Assert.Equal("等待保存的正文", editor.Text);
            }

            editor.Text += "及失败后追加的文字";
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.SetResult();
            window.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var saved = await new LocalNoteStore(store.Root).LoadAsync(note.NoteId);
            Assert.Equal("等待保存的标题", saved.Title);
            Assert.Equal("等待保存的正文及失败后追加的文字", saved.Markdown);
        });
    }

    [Fact]
    public async Task FinishQueuedBehindAnOpenCannotFinishTheOtherNotesPausedRecording()
    {
        await WithNoteEntryWindowAsync(async (window, store, recording, capture) =>
        {
            var recorded = await store.CreateAsync("暂停录音的甲篇");
            var other = await store.CreateAsync("要结束的乙篇");
            Assert.True(await window.OpenNoteAsync(recorded.NoteId));
            Click(window, "RecordButton");
            await WaitForAsync(() => recording.CurrentNoteId == recorded.NoteId);
            capture.Last.Emit([0, 0, 0, 32]);
            Assert.True(recording.Pause());
            var paused = recording.CurrentState;
            Assert.True(await window.OpenNoteAsync(other.NoteId));
            recorded = await store.LoadAsync(recorded.NoteId);

            var operations = Assert.IsType<NativeNoteOperationCoordinator>(
                typeof(NativeNotesWindow).GetField("_operations", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(window));
            Assert.True(await WhileNextNoteReadIsBlockedAsync(
                window, store, () => window.OpenNoteAsync(recorded.NoteId), () =>
                {
                    Assert.Equal(other.NoteId, Assert.IsType<NativeNoteWindowState>(window.DataContext).NoteId);
                    Click(window, "FinishButton");
                    Assert.True(operations.IsFinishing);
                    return Task.CompletedTask;
                }));
            await WaitForAsync(() => !operations.IsFinishing);

            Assert.Equal(paused.RecordingId, recording.CurrentState.RecordingId);
            Assert.Equal(recorded.NoteId, recording.CurrentNoteId);
            Assert.Equal(WindowsRecordingPhase.Suspended, recording.CurrentState.Phase);
            var savedRecorded = await store.LoadAsync(recorded.NoteId);
            Assert.Equal(recorded.CurrentVersionId, savedRecorded.CurrentVersionId);
            Assert.Equal(recorded.Materials, savedRecorded.Materials);
            Assert.Equal(other.CurrentVersionId, (await store.LoadAsync(other.NoteId)).CurrentVersionId);
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task FailedCreationOpenReusesTheSavedNoteUntilItIsOpened(bool reopenWindow, bool locateFromList)
    {
        await WithNoteEntryWindowAsync(async (window, store, recording, capture) =>
        {
            var original = await store.CreateAsync("原篇仍有暂停录音");
            Assert.True(await window.OpenNoteAsync(original.NoteId));
            Click(window, "RecordButton");
            await WaitForAsync(() => recording.CurrentNoteId == original.NoteId);
            capture.Last.Emit([0, 0, 0, 32]);
            Assert.True(recording.Pause());
            var recordingId = recording.CurrentState.RecordingId;

            Guid createdId = default;
            FileStream? blockedFile = null;
            var panel = Assert.IsAssignableFrom<Panel>(window.FindName("EditorStatePanel"));
            var visibility = DependencyPropertyDescriptor.FromProperty(UIElement.VisibilityProperty, typeof(Panel));
            EventHandler onLoading = (_, _) =>
            {
                if (panel.Visibility == Visibility.Visible && blockedFile is null)
                {
                    var list = Assert.IsType<ListBox>(window.FindName("NotesList"));
                    createdId = Assert.IsType<NativeNoteListRow>(list.SelectedItem).Note.NoteId;
                    Assert.NotEqual(original.NoteId, createdId);
                    blockedFile = File.Open(Path.Combine(store.Root, "notes", createdId.ToString("N"), "note.json"),
                        FileMode.Open, FileAccess.Read, FileShare.None);
                }
            };
            visibility.AddValueChanged(panel, onLoading);
            try
            {
                await window.CreateNewNoteAsync().WaitAsync(TimeSpan.FromSeconds(10));
                Assert.NotEqual(Guid.Empty, createdId);
                Assert.Equal(original.NoteId, Assert.IsType<NativeNoteWindowState>(window.DataContext).NoteId);
                Assert.True(Assert.IsType<Button>(window.FindName("RetryNoticeButton")).IsVisible);
            }
            finally
            {
                visibility.RemoveValueChanged(panel, onLoading);
                blockedFile?.Dispose();
            }

            Assert.Equal(2, (await store.ListAsync()).Count);
            if (locateFromList)
            {
                var list = Assert.IsType<ListBox>(window.FindName("NotesList"));
                list.SelectedItem = Assert.Single(list.Items.OfType<NativeNoteListRow>(), row => row.Note.NoteId == createdId);
            }
            else if (reopenWindow)
            {
                window.Close();
                Assert.DoesNotContain(window, WpfApplication.Current.Windows.OfType<NativeNotesWindow>());
                await App.CreateNoteAsync().WaitAsync(TimeSpan.FromSeconds(10));
                window = Assert.Single(WpfApplication.Current.Windows.OfType<NativeNotesWindow>());
            }
            else
            {
                Click(window, "RetryNoticeButton");
            }

            var state = Assert.IsType<NativeNoteWindowState>(window.DataContext);
            var saveState = Assert.IsType<TextBlock>(window.FindName("SaveStateText"));
            await WaitForAsync(() => state.NoteId == createdId && saveState.Text == "已加载固定版本");
            Assert.Equal(createdId, state.NoteId);
            Assert.Equal(2, (await store.ListAsync()).Count);

            await window.CreateNewNoteAsync().WaitAsync(TimeSpan.FromSeconds(10));
            var nextNoteId = Assert.IsType<Guid>(state.NoteId);
            Assert.NotEqual(createdId, nextNoteId);
            Assert.Equal(3, (await new LocalNoteStore(store.Root).ListAsync()).Count);

            Assert.Equal(original.NoteId, (await store.LoadAsync(original.NoteId)).NoteId);
            Assert.Equal(original.NoteId, recording.CurrentNoteId);
            Assert.Equal(recordingId, recording.CurrentState.RecordingId);
            Assert.Equal(WindowsRecordingPhase.Suspended, recording.CurrentState.Phase);
        });
    }

    [Fact]
    public async Task TrayNewNoteWinsOverAnEarlierReturnToRecordingDuringInitialLoad()
    {
        await WithNoteEntryWindowAsync(async (window, store, recording, capture) =>
        {
            var recorded = await store.CreateAsync("原录音篇");
            Assert.True(await window.OpenNoteAsync(recorded.NoteId));
            await recording.StartAsync(recorded.NoteId);
            capture.Last.Emit([0, 0, 0, 32]);
            Assert.True(recording.Pause());
            var paused = recording.CurrentState;
            window.Close();
            Assert.Empty(WpfApplication.Current.Windows.OfType<NativeNotesWindow>());

            using var tray = new TrayIcon();
            using var menu = new Forms.ContextMenuStrip();
            tray.BuildContextMenu(menu);
            tray.ApplyRecordingState(paused);
            var returnToRecording = MenuItem(menu, "返回正在录音的笔记");
            var create = MenuItem(menu, "新建笔记");
            Assert.True(returnToRecording.Enabled);
            Assert.True(create.Enabled);

            var gate = StoreGate(store);
            await gate.WaitAsync();
            NativeNotesWindow pendingWindow;
            NativeNoteWindowState state;
            var openedIds = new List<Guid>();
            try
            {
                returnToRecording.PerformClick();
                pendingWindow = Assert.Single(WpfApplication.Current.Windows.OfType<NativeNotesWindow>());
                state = Assert.IsType<NativeNoteWindowState>(pendingWindow.DataContext);
                state.PropertyChanged += (_, _) =>
                {
                    if (state.NoteId is { } noteId)
                    {
                        openedIds.Add(noteId);
                    }
                };
                Assert.Null(state.NoteId);
                create.PerformClick();
                Assert.Same(pendingWindow, Assert.Single(WpfApplication.Current.Windows.OfType<NativeNotesWindow>()));
                Assert.Null(state.NoteId);
            }
            finally
            {
                gate.Release();
            }

            var saveState = Assert.IsType<TextBlock>(pendingWindow.FindName("SaveStateText"));
            await WaitForAsync(() => saveState.Text == "已加载固定版本"
                && !(bool)typeof(NativeNotesWindow).GetField("_creatingNote", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(pendingWindow)!);
            var currentId = Assert.IsType<Guid>(state.NoteId);
            Assert.NotEqual(recorded.NoteId, currentId);
            Assert.DoesNotContain(recorded.NoteId, openedIds);
            Assert.Contains(currentId, openedIds);
            var reopened = new LocalNoteStore(store.Root);
            Assert.Equal(2, (await reopened.ListAsync()).Count);
            Assert.Empty((await reopened.LoadAsync(currentId)).Materials);
            Assert.Equal(paused.RecordingId, recording.CurrentState.RecordingId);
            Assert.Equal(recorded.NoteId, recording.CurrentNoteId);
            Assert.Equal(WindowsRecordingPhase.Suspended, recording.CurrentState.Phase);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpeningNoteDoesNotPublishAReadThatCompletedAfterANewerChoiceOrClose(bool closeWindow)
    {
        await WithNoteEntryWindowAsync(async (window, store, _, _) =>
        {
            var original = await store.CreateAsync("原篇");
            var stale = await store.CreateAsync("旧目标");
            var latest = await store.CreateAsync("较晚目标");
            Assert.True(await window.OpenNoteAsync(original.NoteId));
            var state = Assert.IsType<NativeNoteWindowState>(window.DataContext);
            var shown = new List<Guid?>();
            state.PropertyChanged += (_, _) => shown.Add(state.NoteId);
            Task<bool>? next = null;

            var opened = await WhileNextNoteReadIsBlockedAsync(window, store,
                () => window.OpenNoteAsync(stale.NoteId), () =>
                {
                    Assert.Equal(original.NoteId, state.NoteId);
                    if (closeWindow)
                    {
                        window.Close();
                        Assert.DoesNotContain(window, WpfApplication.Current.Windows.OfType<NativeNotesWindow>());
                    }
                    else
                    {
                        next = window.OpenNoteAsync(latest.NoteId);
                        Assert.False(next.IsCompleted);
                    }
                    return Task.CompletedTask;
                });

            if (next is not null)
            {
                Assert.True(await next.WaitAsync(TimeSpan.FromSeconds(10)));
                Assert.Equal(latest.NoteId, state.NoteId);
            }
            Assert.False(opened);
            Assert.DoesNotContain(stale.NoteId, shown);
        });
    }

    [Fact]
    public async Task StoppingWhileAnotherNoteHasAnUnsavedDraftSavesThatDraftAndKeepsTheRecordingOnItsBoundNote()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var first = await store.CreateAsync("录音绑定的笔记");
        first = await store.SaveAsync(first.NoteId, first.Title, "A 的正文");
        var second = await store.CreateAsync("当前显示的笔记");
        second = await store.SaveAsync(second.NoteId, second.Title, "B 已保存的正文");
        var captureFactory = new WindowCaptureFactory();
        var recording = new WindowsRecordingService(
            store,
            captureFactory,
            Path.Combine(_root, "recordings"));
        var api = new ApiClient(() => new ThrowingHandler());
        var cloud = new CloudNoteMaterialService(
            api,
            store,
            () => null);
        await using var provider = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(recording)
            .AddSingleton(cloud)
            .AddSingleton(api)
            .BuildServiceProvider();
        var appServices = typeof(App).GetProperty(
            nameof(App.Services),
            BindingFlags.Public | BindingFlags.Static)!;
        var previous = (IServiceProvider?)appServices.GetValue(null);
        appServices.SetValue(null, provider);

        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    Assert.True(await window.OpenNoteForTestAsync(first.NoteId));
                    await window.ToggleRecordingAsync();
                    Assert.True(recording.IsRecording);
                    captureFactory.Last.Emit([0, 0, 0, 32]);

                    Assert.True(await window.OpenNoteForTestAsync(second.NoteId));
                    var flow = Assert.IsType<StackPanel>(window.FindName("DocumentFlowPanel"));
                    var editor = Assert.IsType<TextBox>(flow.Children
                        .OfType<TextBox>()
                        .FirstOrDefault(box => box.Text == "B 已保存的正文"));
                    editor.Text = "B 在自动保存窗口内的未保存正文";

                    var timer = (DispatcherTimer)typeof(NativeNotesWindow)
                        .GetField("_saveTimer", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .GetValue(window)!;
                    Assert.True(timer.IsEnabled);

                    await window.ToggleRecordingAsync();

                    Assert.False(recording.IsRecording);
                    Assert.False(timer.IsEnabled);
                    Assert.Equal("B 在自动保存窗口内的未保存正文", editor.Text);
                    var savedSecond = await store.LoadAsync(second.NoteId);
                    Assert.Equal("B 在自动保存窗口内的未保存正文", savedSecond.Markdown);
                    Assert.DoesNotContain(
                        savedSecond.Materials,
                        material => material.Kind is LocalNoteMaterialKind.Recording
                            or LocalNoteMaterialKind.RecordingSegment);

                    var savedFirst = await store.LoadAsync(first.NoteId);
                    Assert.Contains(
                        savedFirst.Materials,
                        material => material.Kind == LocalNoteMaterialKind.Recording);
                    Assert.Contains(
                        "pim-material:",
                        savedFirst.Markdown,
                        StringComparison.Ordinal);
                }
                finally
                {
                    typeof(NativeNotesWindow)
                        .GetField("_allowClose", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .SetValue(window, true);
                    window.Close();
                }
            });
        }
        finally
        {
            appServices.SetValue(null, previous);
        }
    }

    [Fact]
    public async Task StopFailureKeepsStopButtonRetryableAndRetryPersistsOneRecordingWithoutNewVersion()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("录音停止失败重试");
        var captureFactory = new WindowCaptureFactory();
        var recording = new WindowsRecordingService(
            store,
            captureFactory,
            Path.Combine(_root, "recordings"));
        var api = new ApiClient(() => new ThrowingHandler());
        var cloud = new CloudNoteMaterialService(
            api,
            store,
            () => null);
        await using var provider = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(recording)
            .AddSingleton(cloud)
            .AddSingleton(api)
            .BuildServiceProvider();
        var appServices = typeof(App).GetProperty(
            nameof(App.Services),
            BindingFlags.Public | BindingFlags.Static)!;
        var previous = (IServiceProvider?)appServices.GetValue(null);
        appServices.SetValue(null, provider);

        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    Assert.True(await window.OpenNoteForTestAsync(note.NoteId));
                    await window.ToggleRecordingAsync();
                    Assert.True(recording.IsRecording);
                    captureFactory.Last.Emit([0, 0, 0, 32]);
                    var recordingId = recording.CurrentState.RecordingId;
                    var versionCount = (await store.ListVersionsAsync(note.NoteId)).Count;
                    var recordingsRoot = Path.Combine(_root, "recordings");
                    var notePath = Path.Combine(
                        store.Root,
                        "notes",
                        note.NoteId.ToString("N"),
                        "note.json");
                    var noteBackup = notePath + ".stop-failure";

                    File.Move(notePath, noteBackup);
                    try
                    {
                        await window.ToggleRecordingAsync();
                    }
                    finally
                    {
                        if (File.Exists(noteBackup) && !File.Exists(notePath))
                        {
                            File.Move(noteBackup, notePath);
                        }
                    }

                    await window.Dispatcher.InvokeAsync(
                        () => { },
                        DispatcherPriority.ApplicationIdle);

                    Assert.Equal(WindowsRecordingPhase.StopFailed, recording.CurrentState.Phase);
                    Assert.True(recording.IsRecording);
                    var recordButton = Assert.IsType<Button>(window.FindName("RecordButton"));
                    var continueButton = Assert.IsType<Button>(
                        window.FindName("ContinueRecordingButton"));
                    Assert.True(recordButton.IsEnabled);
                    Assert.Contains(
                        "重试保存录音",
                        recordButton.Content?.ToString() ?? string.Empty,
                        StringComparison.Ordinal);
                    Assert.Equal(Visibility.Collapsed, continueButton.Visibility);
                    Assert.Single(Directory.EnumerateFiles(recordingsRoot, "*.wav"));

                    await window.ToggleRecordingAsync();
                    await window.Dispatcher.InvokeAsync(
                        () => { },
                        DispatcherPriority.ApplicationIdle);

                    Assert.False(recording.IsRecording);
                    Assert.Equal(WindowsRecordingPhase.Completed, recording.CurrentState.Phase);
                    var saved = await store.LoadAsync(note.NoteId);
                    var material = Assert.Single(saved.Materials);
                    Assert.Equal(recordingId, material.RecordingId);
                    Assert.Contains("pim-material:", saved.Markdown, StringComparison.Ordinal);
                    Assert.Equal(
                        versionCount,
                        (await store.ListVersionsAsync(note.NoteId)).Count);
                    Assert.Empty(Directory.EnumerateFiles(recordingsRoot, "*.wav"));
                    Assert.Equal("● 开始录音", recordButton.Content?.ToString());
                }
                finally
                {
                    typeof(NativeNotesWindow)
                        .GetField("_allowClose", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .SetValue(window, true);
                    window.Close();
                }
            });
        }
        finally
        {
            appServices.SetValue(null, previous);
        }
    }

    [Fact]
    public async Task WindowButtonsPauseAndContinueTheSameRecordingWithSampleTimedReadBack()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("窗口暂停与继续");
        var captures = new WindowCaptureFactory();
        var recording = new WindowsRecordingService(
            store,
            captures,
            Path.Combine(_root, "recordings"));
        var api = new ApiClient(() => new ThrowingHandler());
        var cloud = new CloudNoteMaterialService(
            api,
            store,
            () => null);
        await using var provider = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(recording)
            .AddSingleton(cloud)
            .AddSingleton(api)
            .BuildServiceProvider();
        var appServices = typeof(App).GetProperty(
            nameof(App.Services),
            BindingFlags.Public | BindingFlags.Static)!;
        var previous = (IServiceProvider?)appServices.GetValue(null);
        appServices.SetValue(null, provider);

        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    Assert.True(await window.OpenNoteForTestAsync(note.NoteId));
                    var recordButton = Assert.IsType<Button>(window.FindName("RecordButton"));
                    var pauseButton = Assert.IsType<Button>(
                        window.FindName("PauseRecordingButton"));
                    var continueButton = Assert.IsType<Button>(
                        window.FindName("ContinueRecordingButton"));
                    var statusText = Assert.IsType<TextBlock>(
                        window.FindName("RecordingStatusText"));
                    Assert.Equal(Visibility.Collapsed, pauseButton.Visibility);
                    Assert.Equal(Visibility.Collapsed, continueButton.Visibility);

                    recordButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForWindowAsync(
                        window,
                        () => recording.IsRecording
                            && recording.CurrentState.Phase == WindowsRecordingPhase.Recording,
                        "开始按钮应启动录音");
                    var recordingId = recording.CurrentState.RecordingId;
                    Assert.NotNull(recordingId);
                    Assert.Equal(note.NoteId, recording.CurrentNoteId);
                    Assert.Equal(Visibility.Visible, pauseButton.Visibility);
                    Assert.Equal(Visibility.Collapsed, continueButton.Visibility);

                    var firstCapture = captures.Last;
                    firstCapture.Emit(PcmSamples(1_600));
                    await WaitForWindowAsync(
                        window,
                        () => recording.CurrentState.Elapsed == TimeSpan.FromMilliseconds(100),
                        "首段样本应形成 100 ms 时长");

                    pauseButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForWindowAsync(
                        window,
                        () => recording.CurrentState.Phase == WindowsRecordingPhase.Suspended,
                        "暂停按钮应进入暂停状态");
                    var frozenElapsed = recording.CurrentState.Elapsed;
                    Assert.Equal(TimeSpan.FromMilliseconds(100), frozenElapsed);
                    Assert.Equal(1, firstCapture.StopCount);
                    Assert.Equal(Visibility.Collapsed, pauseButton.Visibility);
                    Assert.Equal(Visibility.Visible, continueButton.Visibility);
                    Assert.Contains("已暂停", statusText.Text, StringComparison.Ordinal);

                    await Task.Delay(250);
                    firstCapture.Emit(PcmSamples(1_600));

                    Assert.Equal(frozenElapsed, recording.CurrentState.Elapsed);
                    Assert.Equal(recordingId, recording.CurrentState.RecordingId);
                    Assert.Equal(note.NoteId, recording.CurrentNoteId);

                    continueButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForWindowAsync(
                        window,
                        () => recording.CurrentState.Phase == WindowsRecordingPhase.Recording,
                        "继续按钮应恢复同一录音");
                    Assert.Equal(2, captures.CreatedCount);
                    Assert.Equal(recordingId, recording.CurrentState.RecordingId);
                    Assert.Equal(note.NoteId, recording.CurrentNoteId);
                    Assert.Equal(frozenElapsed, recording.CurrentState.Elapsed);
                    Assert.Equal(0, captures.Last.StopCount);
                    Assert.Equal(Visibility.Visible, pauseButton.Visibility);
                    Assert.Equal(Visibility.Collapsed, continueButton.Visibility);

                    await Task.Delay(250);

                    Assert.Equal(frozenElapsed, recording.CurrentState.Elapsed);

                    captures.Last.Emit(PcmSamples(3_200));
                    await WaitForWindowAsync(
                        window,
                        () => recording.CurrentState.Elapsed == TimeSpan.FromMilliseconds(300),
                        "续录只累计新有效样本");

                    recordButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForWindowAsync(
                        window,
                        () => !recording.IsRecording
                            && recording.CurrentState.Phase == WindowsRecordingPhase.Completed
                            && recordButton.Content?.ToString() == "● 开始录音"
                            && statusText.Text.Contains("已保存", StringComparison.Ordinal),
                        "停止按钮应保存并回到空闲状态");

                    Assert.Equal(TimeSpan.FromMilliseconds(300), recording.CurrentState.Elapsed);
                    Assert.Equal(Visibility.Collapsed, pauseButton.Visibility);
                    Assert.Equal(Visibility.Collapsed, continueButton.Visibility);

                    var saved = await store.LoadAsync(note.NoteId);
                    Assert.Equal(2, saved.Materials.Count);
                    Assert.All(
                        saved.Materials,
                        material => Assert.Equal(recordingId, material.RecordingId));
                    Assert.Equal(
                        [1, 2],
                        saved.Materials.Select(material => material.RecordingSegment));

                    var readBackBytes = 0L;
                    var readBackDuration = TimeSpan.Zero;
                    foreach (var material in saved.Materials)
                    {
                        var file = await store.ResolveMaterialFileAsync(
                            note.NoteId,
                            material.MaterialId);
                        var bytes = await File.ReadAllBytesAsync(file.AbsolutePath);
                        var dataBytes = BitConverter.ToInt32(bytes, 40);
                        Assert.Equal(44 + dataBytes, bytes.Length);
                        readBackBytes += dataBytes;
                        readBackDuration += TimeSpan.FromTicks(
                            dataBytes * TimeSpan.TicksPerSecond / (16_000 * 2));
                    }

                    Assert.Equal(9_600, readBackBytes);
                    Assert.Equal(TimeSpan.FromMilliseconds(300), readBackDuration);
                    Assert.Empty(Directory.EnumerateFiles(
                        Path.Combine(_root, "recordings"),
                        "*.wav"));
                }
                finally
                {
                    typeof(NativeNotesWindow)
                        .GetField("_allowClose", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .SetValue(window, true);
                    window.Close();
                }
            });
        }
        finally
        {
            appServices.SetValue(null, previous);
        }
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public async Task TrayExitSealsActiveRecordingAndPreservesTheOriginalWindowInput()
    {
        await RunRecordingExitAsync(async (window, context) =>
        {
            await window.ToggleRecordingAsync();
            Assert.True(context.Recording.IsRecording);
            context.Captures.Last.Emit(PcmSamples(3_200));
            var recordingId = context.Recording.CurrentState.RecordingId!.Value;
            var title = "M04 退出封口";
            var titleBox = Assert.IsType<TextBox>(window.FindName("TitleBox"));
            titleBox.Text = title;

            await context.App.PrepareExplicitExitAsync();

            Assert.False(context.Recording.IsRecording);
            Assert.Equal(WindowsRecordingPhase.Completed, context.Recording.CurrentState.Phase);
            Assert.Null(await context.Recording.StopAsync());
            Assert.Equal(1, context.Captures.Last.StopCount);
            Assert.Equal(title, titleBox.Text);
            Assert.True(window.IsVisible);
            await AssertSealedRecordingAsync(context, recordingId, title, 3_200, 1);
        });
    }

    [Fact]
    public async Task TrayExitRecordingCaptureStopFailureKeepsTheSessionRetryableInPlace()
    {
        await RunRecordingExitAsync(async (window, context) =>
        {
            await window.ToggleRecordingAsync();
            context.Captures.Last.Emit(PcmSamples(3_200));
            var recordingId = context.Recording.CurrentState.RecordingId!.Value;
            var title = "M04 采集停止失败";
            var titleBox = Assert.IsType<TextBox>(window.FindName("TitleBox"));
            titleBox.Text = title;
            context.Captures.Last.FailNextStop = true;

            var firstError = await Assert.ThrowsAsync<InvalidOperationException>(
                () => context.App.PrepareExplicitExitAsync());

            Assert.Contains("录音封口", firstError.Message, StringComparison.Ordinal);
            Assert.Equal(WindowsRecordingPhase.StopFailed, context.Recording.CurrentState.Phase);
            Assert.True(context.Recording.IsRecording);
            Assert.Equal(recordingId, context.Recording.CurrentState.RecordingId);
            Assert.Equal(title, titleBox.Text);
            Assert.True(window.IsVisible);
            Assert.True(window.IsEnabled);
            Assert.Equal(1, context.Captures.Last.StopCount);
            Assert.Empty((await context.Store.LoadAsync(context.NoteId)).Materials);

            await context.App.PrepareExplicitExitAsync();

            Assert.Equal(WindowsRecordingPhase.Completed, context.Recording.CurrentState.Phase);
            Assert.Equal(1, context.Captures.Last.StopCount);
            Assert.Equal(title, titleBox.Text);
            Assert.Null(await context.Recording.StopAsync());
            await AssertSealedRecordingAsync(context, recordingId, title, 3_200, 1);
        });
    }

    [Fact]
    public async Task TrayExitRecordingWriterSealFailureKeepsSamplesRetryableInPlace()
    {
        await RunRecordingExitAsync(async (window, context) =>
        {
            context.Recording.RecordingWriterDecorator = writer =>
                new ExitCompleteFaultWriter(writer, context.CompleteFault);
            await window.ToggleRecordingAsync();
            context.Captures.Last.Emit(PcmSamples(3_200));
            var recordingId = context.Recording.CurrentState.RecordingId!.Value;
            var title = "M04 封口失败";
            var titleBox = Assert.IsType<TextBox>(window.FindName("TitleBox"));
            titleBox.Text = title;

            var firstError = await Assert.ThrowsAsync<InvalidOperationException>(
                () => context.App.PrepareExplicitExitAsync());

            Assert.Contains("录音封口", firstError.Message, StringComparison.Ordinal);
            Assert.Equal(WindowsRecordingPhase.StopFailed, context.Recording.CurrentState.Phase);
            Assert.True(context.Recording.IsRecording);
            Assert.Equal(recordingId, context.Recording.CurrentState.RecordingId);
            Assert.Equal(title, titleBox.Text);
            Assert.True(window.IsVisible);
            Assert.True(window.IsEnabled);
            Assert.Equal(1, context.Captures.Last.StopCount);
            Assert.Empty((await context.Store.LoadAsync(context.NoteId)).Materials);

            await context.App.PrepareExplicitExitAsync();

            Assert.Equal(WindowsRecordingPhase.Completed, context.Recording.CurrentState.Phase);
            Assert.Equal(1, context.Captures.Last.StopCount);
            Assert.Equal(title, titleBox.Text);
            Assert.Null(await context.Recording.StopAsync());
            await AssertSealedRecordingAsync(context, recordingId, title, 3_200, 1);
        });
    }

    [Fact]
    public async Task TrayExitAfterRecordingSealRetriesOnlyTheRemainingSteps()
    {
        await RunRecordingExitAsync(async (window, context) =>
        {
            var previousRegistration = NativeTrackerService.TestHookRegistration;
            var previousUnhook = NativeTrackerService.TestUnhook;
            var firstHook = new IntPtr(101);
            var secondHook = new IntPtr(202);
            var secondAttempts = 0;
            NativeTrackerService.TestHookRegistration = () => (firstHook, secondHook);
            NativeTrackerService.TestUnhook = handle =>
                handle != secondHook || Interlocked.Increment(ref secondAttempts) > 1;
            try
            {
                context.Tracker.UseExitOutbox(Path.Combine(_root, "outbox"), () => null);
                context.Tracker.Start();
                await WaitForAsync(
                    () => context.Tracker.HookActive,
                    "Windows 采集钩子已经登记。");

                await window.ToggleRecordingAsync();
                context.Captures.Last.Emit(PcmSamples(3_200));
                var recordingId = context.Recording.CurrentState.RecordingId!.Value;
                var title = "M04 封口后重试";
                var titleBox = Assert.IsType<TextBox>(window.FindName("TitleBox"));
                titleBox.Text = title;

                var firstError = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => context.App.PrepareExplicitExitAsync());

                Assert.Contains("窗口采集", firstError.Message, StringComparison.Ordinal);
                Assert.Equal(title, titleBox.Text);
                Assert.True(window.IsVisible);
                Assert.True(window.IsEnabled);
                Assert.Equal(1, context.Captures.Last.StopCount);
                await AssertSealedRecordingAsync(context, recordingId, title, 3_200, 1);

                NativeTrackerService.TestUnhook = _ => true;
                await context.App.PrepareExplicitExitAsync();

                Assert.Equal(1, context.Captures.Last.StopCount);
                Assert.Null(await context.Recording.StopAsync());
                await AssertSealedRecordingAsync(context, recordingId, title, 3_200, 1);
            }
            finally
            {
                NativeTrackerService.TestHookRegistration = previousRegistration;
                NativeTrackerService.TestUnhook = previousUnhook;
            }
        });
    }

    private static Forms.ToolStripMenuItem MenuItem(Forms.ContextMenuStrip menu, string text)
        => Assert.Single(menu.Items.OfType<Forms.ToolStripMenuItem>(), item => item.Text == text);

    private static void Click(NativeNotesWindow window, string name)
        => Assert.IsType<Button>(window.FindName(name))
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private async Task WithNoteEntryWindowAsync(
        Func<NativeNotesWindow, LocalNoteStore, WindowsRecordingService, WindowCaptureFactory, Task> test)
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var capture = new WindowCaptureFactory();
        var recording = new WindowsRecordingService(store, capture, Path.Combine(_root, "recordings"));
        var api = new ApiClient(() => new ThrowingHandler());
        var cloud = new CloudNoteMaterialService(api, store, () => null);
        await using var provider = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(recording)
            .AddSingleton(cloud)
            .AddSingleton(api)
            .BuildServiceProvider();

        await wpf.RunAsync(async () =>
        {
            var appServices = typeof(App).GetProperty(nameof(App.Services))!;
            var previous = appServices.GetValue(null);
            appServices.SetValue(null, provider);
            try
            {
                var window = new NativeNotesWindow((_, _, _) => true);
                window.Show();
                await test(window, store, recording, capture);
            }
            finally
            {
                foreach (var window in WpfApplication.Current.Windows.OfType<NativeNotesWindow>().ToArray())
                {
                    typeof(NativeNotesWindow).GetField("_allowClose", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .SetValue(window, true);
                    window.Close();
                }
                appServices.SetValue(null, previous);
            }
        });
    }

    private static TextBox BodyEditor(NativeNotesWindow window)
        => Assert.Single(Assert.IsType<StackPanel>(window.FindName("DocumentFlowPanel")).Children.OfType<TextBox>());

    private static SemaphoreSlim StoreGate(LocalNoteStore store)
        => Assert.IsType<SemaphoreSlim>(typeof(LocalNoteStore)
            .GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(store));

    private static async Task<bool> WhileNextNoteReadIsBlockedAsync(
        NativeNotesWindow window, LocalNoteStore store, Func<Task<bool>> open, Func<Task> whileBlocked)
    {
        var panel = Assert.IsAssignableFrom<Panel>(window.FindName("EditorStatePanel"));
        var visibility = DependencyPropertyDescriptor.FromProperty(UIElement.VisibilityProperty, typeof(Panel));
        var gate = StoreGate(store);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler beginRead = (_, _) =>
        {
            if (panel.Visibility == Visibility.Visible && !entered.Task.IsCompleted)
            {
                Assert.True(gate.Wait(0));
                entered.SetResult();
            }
        };

        visibility.AddValueChanged(panel, beginRead);
        Task<bool> result;
        try
        {
            result = open();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await whileBlocked();
        }
        finally
        {
            visibility.RemoveValueChanged(panel, beginRead);
            if (entered.Task.IsCompletedSuccessfully)
            {
                gate.Release();
            }
        }

        return await result.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
        {
            await Task.Delay(20, timeout.Token);
        }
    }

    private sealed class WindowCaptureFactory : IAudioCaptureBackendFactory
    {
        public WindowCapture Last { get; private set; } = null!;

        public int CreatedCount { get; private set; }

        public IAudioCaptureBackend Create(int sampleRate, short channels, short bitsPerSample)
        {
            CreatedCount++;
            Last = new WindowCapture();
            return Last;
        }
    }

    private async Task RunRecordingExitAsync(
        Func<NativeNotesWindow, RecordingExitContext, Task> scenario)
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("M04 录音退出");
        var captures = new ExitCaptureFactory();
        var recording = new WindowsRecordingService(
            store,
            captures,
            Path.Combine(_root, "recordings"),
            useOpus: true);
        var api = new ApiClient(() => new ThrowingHandler());
        var cloud = new CloudNoteMaterialService(api, store, () => null);
        var tracker = new NativeTrackerService(
            api,
            new TrackerConfig
            {
                BrowserBridgePort = FreePort(),
                PollIntervalSeconds = 60,
                UploadIntervalSeconds = 60,
                HealthReportIntervalSeconds = 60,
            },
            stateManager: new TrackerStateManager(
                Path.Combine(_root, "tracker-state.json")));
        var collector = new KeyStatsCollectorService(api);
        var processManager = new KeyStatsProcessManager();
        await using var provider = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(recording)
            .AddSingleton(cloud)
            .AddSingleton(api)
            .AddSingleton(tracker)
            .AddSingleton(collector)
            .AddSingleton(processManager)
            .BuildServiceProvider();
        var servicesProperty = typeof(App).GetProperty(
            nameof(App.Services),
            BindingFlags.Public | BindingFlags.Static)!;
        var previousServices = (IServiceProvider?)servicesProperty.GetValue(null);
        servicesProperty.SetValue(null, provider);
        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    window.Show();
                    Assert.True(await window.OpenNoteForTestAsync(note.NoteId));
                    var app = CreateExitApp();
                    RegisterExitWindow(app, window);
                    await scenario(
                        window,
                        new RecordingExitContext(
                            app,
                            note.NoteId,
                            store,
                            recording,
                            captures,
                            tracker,
                            new CompleteFaultGate()));
                }
                finally
                {
                    typeof(NativeNotesWindow)
                        .GetField("_allowClose", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .SetValue(window, true);
                    window.Close();
                }
            });
        }
        finally
        {
            servicesProperty.SetValue(null, previousServices);
        }
    }

    private static App CreateExitApp()
    {
        var app = (App)RuntimeHelpers.GetUninitializedObject(typeof(App));
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(App).GetField("_startupComplete", flags)!.SetValue(app, true);
        typeof(App).GetField("_workspaceScopes", flags)!.SetValue(
            app,
            new Dictionary<Window, string>());
        typeof(App).GetField("_lastPages", flags)!.SetValue(
            app,
            new Dictionary<string, string>(StringComparer.Ordinal));
        typeof(App).GetField("_shutdown", flags)!.SetValue(
            app,
            new CancellationTokenSource());
        return app;
    }

    private static void RegisterExitWindow(App app, Window window)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var windows = typeof(WpfApplication)
            .GetProperty("WindowsInternal", flags)!
            .GetValue(app)!;
        windows.GetType().GetMethod("Add", flags)!.Invoke(windows, [window]);
    }

    private static async Task AssertSealedRecordingAsync(
        RecordingExitContext context,
        Guid recordingId,
        string expectedTitle,
        int expectedSamples,
        int expectedMaterials)
    {
        var note = await context.Store.LoadAsync(context.NoteId);
        Assert.Equal(expectedTitle, note.Title);
        var materials = note.Materials
            .Where(material => material.RecordingId == recordingId)
            .OrderBy(material => material.RecordingChunkIndex)
            .ToArray();
        Assert.Equal(expectedMaterials, materials.Length);
        Assert.All(materials, material =>
        {
            Assert.Equal("audio/ogg", material.MediaType);
            Assert.True(material.Length > 0);
        });
        Assert.Equal(expectedSamples, materials.Sum(material => (int)(material.RecordingSamples ?? 0)));
        var decoded = new List<int>();
        foreach (var material in materials)
        {
            var file = await context.Store.ResolveMaterialFileAsync(
                context.NoteId,
                material.MaterialId);
            var bytes = await File.ReadAllBytesAsync(file.AbsolutePath);
            var inspection = OpusOggInspector.Inspect(bytes);
            Assert.True(inspection.HasEos);
            Assert.Single(inspection.Pages, page => page.Eos);
            decoded.Add(OpusRecordingProbe.Decode(bytes).Samples.Length);
        }

        Assert.Equal(expectedSamples, decoded.Sum());
    }

    private static async Task WaitForAsync(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, because);
            await Task.Delay(50);
        }
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private sealed record RecordingExitContext(
        App App,
        Guid NoteId,
        LocalNoteStore Store,
        WindowsRecordingService Recording,
        ExitCaptureFactory Captures,
        NativeTrackerService Tracker,
        CompleteFaultGate CompleteFault);

    private sealed class ExitCaptureFactory : IAudioCaptureBackendFactory
    {
        public ExitCapture Last { get; private set; } = null!;

        public IAudioCaptureBackend Create(int sampleRate, short channels, short bitsPerSample)
        {
            Last = new ExitCapture();
            return Last;
        }
    }

    private sealed class ExitCapture : IAudioCaptureBackend
    {
        public event Action<byte[]>? DataAvailable;

        public int StopCount { get; private set; }

        public bool FailNextStop { get; set; }

        public void Start()
        {
        }

        public void Emit(byte[] pcm) => DataAvailable?.Invoke(pcm);

        public void Stop()
        {
            StopCount++;
            if (!FailNextStop)
            {
                return;
            }

            FailNextStop = false;
            throw new IOException("M04 注入采集停止失败。");
        }

        public void Dispose()
        {
        }
    }

    private sealed class CompleteFaultGate
    {
        private int _remaining = 1;

        public bool FailOnce() => Interlocked.Exchange(ref _remaining, 0) == 1;
    }

    private sealed class ExitCompleteFaultWriter(
        IRecordingWriter inner,
        CompleteFaultGate gate) : IRecordingWriter
    {
        public string Path => inner.Path;

        public long DataBytes => inner.DataBytes;

        public double PeakLevel => inner.PeakLevel;

        public long SourceSamples => inner.SourceSamples;

        public int RecordingSegment => inner.RecordingSegment;

        public int ChunkIndex => inner.ChunkIndex;

        public long StartSourceSample => inner.StartSourceSample;

        public string MediaType => inner.MediaType;

        public bool NeedsRollover => inner.NeedsRollover;

        public void Append(ReadOnlySpan<byte> pcm) => inner.Append(pcm);

        public WavePcmResult Complete() => gate.FailOnce()
            ? throw new IOException("M04 注入 Ogg writer Complete 失败。")
            : inner.Complete();

        public ReadOnlyMemory<byte> TakeOverflow() => inner.TakeOverflow();

        public void Dispose() => inner.Dispose();
    }

    private static async Task WaitForWindowAsync(
        Window window,
        Func<bool> condition,
        string because)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, because);
            await window.Dispatcher.InvokeAsync(
                () => { },
                DispatcherPriority.Background);
            await Task.Delay(20);
        }
    }

    private static byte[] PcmSamples(int sampleCount)
    {
        var pcm = new byte[sampleCount * 2];
        for (var index = 0; index < sampleCount; index++)
        {
            var sample = (short)(index % 200 - 100);
            pcm[index * 2] = (byte)sample;
            pcm[index * 2 + 1] = (byte)(sample >> 8);
        }

        return pcm;
    }

    private sealed class WindowCapture : IAudioCaptureBackend
    {
        public event Action<byte[]>? DataAvailable;

        public int StopCount { get; private set; }

        public void Start()
        {
        }

        public void Emit(byte[] pcm) => DataAvailable?.Invoke(pcm);

        public void Stop()
        {
            StopCount++;
        }

        public void Dispose()
        {
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => throw new InvalidOperationException("本用例不访问网络。");
    }
}
