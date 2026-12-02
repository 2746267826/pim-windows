using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Pim.Client.App;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;
using Pim.Client.Core.Services.Notes;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;
using Button = System.Windows.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;
using ListBox = System.Windows.Controls.ListBox;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace Pim.Client.App.Tests;

/// <summary>
/// e530：已保存录音沿用原 <c>RecordingId</c> 续录，新增实际 PCM 并再次成功保存后，
/// 笔记「最后编辑」取本次保存时刻。最近编辑列表和服务器全文搜索按该时刻排序；
/// 组包、同版补传、转写和整理各用自己的任务时钟，固定内容版本保持不变。
/// </summary>
[Collection(WpfApplicationCollection.Name)]
public sealed class NativeNoteE530ContinuationWindowTests(
    WpfApplicationFixture wpf,
    ITestOutputHelper output) : IAsyncLifetime
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "pim-w70-e530-" + Guid.NewGuid().ToString("N"));

    private IsolatedApiEnvironment _isolated = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _isolated = await IsolatedApiEnvironment.StartAsync();
    }

    public async Task DisposeAsync()
    {
        if (_isolated is not null)
        {
            await _isolated.DisposeAsync();
        }

        if (Directory.Exists(_root))
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (Exception)
            {
            }
        }
    }

    [Fact]
    public async Task IsolatedApiContinuedRecordingSaveAdvancesEditTimeAndOrdersListAndSearch()
    {
        const string query = "续录排序取证词";
        const int sampleRate = 16_000;
        const int firstSamples = sampleRate * 2;
        const int continuedSamples = sampleRate;
        var createdAt = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);
        var bodyEditedAt = new DateTimeOffset(2026, 9, 3, 2, 0, 0, TimeSpan.Zero);
        var firstSavedAt = new DateTimeOffset(2026, 9, 10, 2, 0, 0, TimeSpan.Zero);
        var firstPackagedAt = new DateTimeOffset(2026, 9, 10, 3, 0, 0, TimeSpan.Zero);
        var comparisonCreatedAt = new DateTimeOffset(2026, 9, 5, 0, 0, 0, TimeSpan.Zero);
        var comparisonEditedAt = new DateTimeOffset(2026, 9, 15, 2, 0, 0, TimeSpan.Zero);
        var comparisonPackagedAt = new DateTimeOffset(2026, 9, 15, 3, 0, 0, TimeSpan.Zero);
        var secondSavedAt = new DateTimeOffset(2026, 9, 19, 2, 0, 0, TimeSpan.Zero);
        var secondPackagedAt = new DateTimeOffset(2026, 9, 19, 3, 0, 0, TimeSpan.Zero);
        var reopenedAt = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = createdAt;
        var storeRoot = Path.Combine(_root, "notes");
        var recordingsRoot = Path.Combine(_root, "recordings");
        var store = new LocalNoteStore(storeRoot, clock: () => clock);
        var note = await store.CreateAsync("甲·续录再保存");
        clock = bodyEditedAt;
        note = await store.SaveAsync(
            note.NoteId,
            note.Title,
            query + "\n\n第一段正文在续录前已经保存。");

        var api = new ApiClient();
        var auth = new AuthService(api, Path.Combine(_root, "jia-token-e530.json"))
        {
            ServerUrl = _isolated.ApiBaseUrl,
        };
        var credentials = _isolated.Credentials.Jia!;
        Assert.True(
            await auth.LoginAsync(credentials.Username, credentials.Password),
            "甲无法用当轮凭据登录隔离 API。");
        var accountId = Assert.IsType<string>(auth.CurrentUserId);
        Assert.Equal(_isolated.Manifest.Accounts["jia"].Id, accountId);
        Assert.False(string.IsNullOrWhiteSpace(auth.CurrentAccessToken));

        // #77 的真实恢复入口：未封口 WAV 按原 noteId / recordingId 入库，并留下中断标记。
        var recordingId = Guid.NewGuid();
        var firstPcm = RecordingRecoveryTestArtifacts.PcmSamples(firstSamples);
        var firstWavePath = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            recordingsRoot,
            "e530-first.wav",
            firstPcm);
        RecordingRecoveryTestArtifacts.WriteManifest(firstWavePath, note.NoteId, recordingId);
        var firstCaptures = new RecoveryTestCaptureFactory();
        var firstRecording = new WindowsRecordingService(store, firstCaptures, recordingsRoot);
        clock = firstSavedAt;
        var recovery = await firstRecording.RecoverInterruptedRecordingsAsync();
        Assert.Equal(1, recovery.RecoveredCount);

        var firstNote = await store.LoadAsync(note.NoteId);
        Assert.Equal(createdAt, firstNote.CreatedAt);
        Assert.Equal(firstSavedAt, firstNote.UpdatedAt);
        var firstMaterial = Assert.Single(firstNote.Materials);
        Assert.Equal(LocalNoteMaterialKind.Recording, firstMaterial.Kind);
        Assert.Equal(recordingId, firstMaterial.RecordingId);
        Assert.Equal(1, firstMaterial.RecordingSegment.GetValueOrDefault());
        Assert.Equal((long)firstSamples, firstMaterial.RecordingSamples.GetValueOrDefault());
        var firstMaterialBytes = await ReadMaterialBytesAsync(
            store,
            note.NoteId,
            firstMaterial.MaterialId);
        Assert.Equal((long)(44 + firstPcm.Length), firstMaterialBytes.LongLength);
        Assert.Equal(firstPcm, firstMaterialBytes[44..]);
        Assert.Equal(firstMaterial.ContentSha256, Sha256(firstMaterialBytes));
        var marker = Assert.Single(firstNote.EffectiveInterruptedRecordings);
        Assert.Equal(recordingId, marker.RecordingId);
        Assert.Equal(2, marker.NextRecordingSegment);

        LocalNoteVersion firstVersion = null!;
        ServerNoteMaterialBundle firstBundle = null!;
        CloudNoteMaterialSyncResult firstUpload = null!;
        CloudNoteMaterialSyncResult comparisonUpload = null!;
        LocalNoteDocument comparisonNote = null!;
        LocalNoteVersion continuedVersion = null!;
        ServerNoteMaterialBundle continuedBundle = null!;
        CloudNoteMaterialSyncResult continuedUpload = null!;
        CloudNoteMaterialSyncResult repeatedContinuedUpload = null!;
        NoteProcessingStatusDto processing = null!;
        NoteAsrTaskDto asrTask = null!;
        NoteDerivedTaskDto derivedTask = null!;
        NoteAsrSegmentsDto asrSegments = null!;
        LocalNoteDocument continuedNote = null!;
        IReadOnlyList<string> serverOrderBefore = [];
        IReadOnlyList<string> serverOrderAfter = [];
        string reopenedEditText = string.Empty;

        await using var firstProvider = Services(store, api, accountId, firstCaptures);
        var servicesBefore = SwapServices(firstProvider);
        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    window.Show();
                    Assert.True(await window.OpenNoteForTestAsync(note.NoteId));
                    var status = Assert.IsType<TextBlock>(window.FindName("RecordingStatusText"));
                    var continueButton = Assert.IsType<Button>(
                        window.FindName("ContinueRecordingButton"));
                    Assert.Equal(Visibility.Visible, continueButton.Visibility);
                    Assert.Contains("已中断", status.Text, StringComparison.Ordinal);

                    clock = firstPackagedAt;
                    await window.FinishCurrentNoteForTestAsync();
                    var firstFinished = await store.LoadAsync(note.NoteId);
                    Assert.Equal(firstSavedAt, firstFinished.UpdatedAt);
                    firstVersion = await store.LoadVersionAsync(
                        note.NoteId,
                        firstFinished.CurrentVersionId);
                    Assert.Equal(LocalNoteCheckpointReason.Finished, firstVersion.Reason);
                    Assert.Equal(firstSavedAt, firstVersion.ContentUpdatedAt);
                    Assert.Equal(firstPackagedAt, firstVersion.CreatedAt);
                    firstBundle = await new ServerNoteMaterialBundleBuilder(store)
                        .BuildAsync(note.NoteId, firstVersion.VersionId);
                    AssertBundleContentClock(firstBundle, firstSavedAt, createdAt, firstPackagedAt);
                    AssertBundleRecording(firstBundle, recordingId, firstSamples);

                    var cloud = firstProvider.GetRequiredService<CloudNoteMaterialService>();
                    firstUpload = await cloud.UploadVersionAsync(
                        note.NoteId,
                        firstVersion.VersionId,
                        userConfirmedStorage: true);
                    Assert.Equal("Uploaded", firstUpload.Upload.Phase);
                    Assert.Equal(
                        firstVersion.VersionId.ToString("D"),
                        firstUpload.Upload.VersionId);

                    // 同查询的另一篇在两次保存之间编辑，作为「最近编辑」行序对照。
                    clock = comparisonCreatedAt;
                    comparisonNote = await store.CreateAsync("乙·续录对照");
                    clock = comparisonEditedAt;
                    comparisonNote = await store.SaveAsync(
                        comparisonNote.NoteId,
                        comparisonNote.Title,
                        query + "\n\n对照正文在两次保存之间编辑。");
                    clock = comparisonPackagedAt;
                    comparisonNote = await store.FinalizeAsync(
                        comparisonNote.NoteId,
                        comparisonNote.Title,
                        comparisonNote.Markdown);
                    Assert.Equal(comparisonEditedAt, comparisonNote.UpdatedAt);
                    comparisonUpload = await cloud.UploadVersionAsync(
                        comparisonNote.NoteId,
                        comparisonNote.CurrentVersionId,
                        userConfirmedStorage: true);
                    Assert.Equal("Uploaded", comparisonUpload.Upload.Phase);

                    var localBefore = await store.ListAsync(
                        query,
                        LocalNoteSort.UpdatedAtDescending);
                    Assert.Equal(
                        [comparisonNote.NoteId, note.NoteId],
                        localBefore.Select(row => row.NoteId));

                    var searchBox = Assert.IsType<TextBox>(window.FindName("SearchBox"));
                    var notesSort = Assert.IsType<ComboBox>(window.FindName("NotesSortBox"));
                    searchBox.Text = query;
                    notesSort.SelectedIndex = 0;
                    await WaitForLocalListOrderAsync(
                        window,
                        [comparisonNote.NoteId, note.NoteId]);

                    serverOrderBefore = await RunServerSearchAsync(
                        window,
                        query,
                        [comparisonNote.NoteId.ToString("D"), note.NoteId.ToString("D")]);
                    var beforeItems = window.SearchItemsForTest;
                    Assert.Equal(2, beforeItems.Count);
                    Assert.Equal(comparisonEditedAt, beforeItems[0].UpdatedAt);
                    Assert.Equal(firstSavedAt, beforeItems[1].UpdatedAt);

                    IsolatedApiEnvironment.Trace(
                        "[E530-STAGE] first-save-and-comparison "
                        + JsonSerializer.Serialize(new
                        {
                            noteId = note.NoteId,
                            recordingId,
                            firstVersionId = firstVersion.VersionId,
                            firstSavedAt,
                            firstPackagedAt,
                            firstUploadAt = firstUpload.Upload.CreatedAt,
                            comparisonNoteId = comparisonNote.NoteId,
                            comparisonEditedAt,
                            comparisonPackagedAt,
                            comparisonUploadAt = comparisonUpload.Upload.CreatedAt,
                            localOrder = localBefore.Select(row => row.NoteId).ToArray(),
                            serverOrder = serverOrderBefore,
                        }));
                }
                finally
                {
                    Close(window);
                }
            });
        }
        finally
        {
            SwapServices(servicesBefore);
        }

        var continuedCaptures = new RecoveryTestCaptureFactory();
        var continuedStore = new LocalNoteStore(storeRoot, clock: () => clock);
        await using var continuedProvider = Services(
            continuedStore,
            api,
            accountId,
            continuedCaptures);
        var servicesBeforeContinuation = SwapServices(continuedProvider);
        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    window.Show();
                    Assert.True(await window.OpenNoteForTestAsync(note.NoteId));
                    var recording = continuedProvider
                        .GetRequiredService<WindowsRecordingService>();
                    var status = Assert.IsType<TextBlock>(window.FindName("RecordingStatusText"));
                    var continueButton = Assert.IsType<Button>(
                        window.FindName("ContinueRecordingButton"));
                    Assert.Equal(Visibility.Visible, continueButton.Visibility);

                    clock = secondSavedAt;
                    continueButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForAsync(
                        () => recording.IsRecording
                            && recording.CurrentState.RecordingId == recordingId,
                        "继续按钮应沿用原录音身份重新打开采集");
                    Assert.Equal(1, recording.CurrentState.SegmentNumber);
                    var capture = Assert.IsType<RecoveryTestCapture>(continuedCaptures.Last);
                    var continuedPcm = RecordingRecoveryTestArtifacts.PcmSamples(continuedSamples);
                    capture.Emit(continuedPcm);
                    await WaitForAsync(
                        () => recording.CurrentState.Elapsed
                            >= TimeSpan.FromMilliseconds(3_000),
                        "续录应把旧段与新增 PCM 累计到同一录音");

                    var recordButton = Assert.IsType<Button>(window.FindName("RecordButton"));
                    recordButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForAsync(
                        () => !recording.IsRecording
                            && recording.CurrentState.Phase == WindowsRecordingPhase.Completed
                            && status.Text.Contains("已保存", StringComparison.Ordinal),
                        "停止按钮应把新增 PCM 追加到原录音并再次保存");

                    continuedNote = await continuedStore.LoadAsync(note.NoteId);
                    Assert.Equal(createdAt, continuedNote.CreatedAt);
                    Assert.Equal(secondSavedAt, continuedNote.UpdatedAt);
                    Assert.Null(continuedNote.InterruptedRecording);
                    Assert.Empty(continuedNote.EffectiveInterruptedRecordings);
                    var recordings = continuedNote.Materials
                        .OrderBy(material => material.RecordingSegment ?? 0)
                        .ToArray();
                    Assert.Equal(2, recordings.Length);
                    Assert.All(recordings, item => Assert.Equal(recordingId, item.RecordingId));
                    Assert.Equal(
                        [1, 2],
                        recordings.Select(item => item.RecordingSegment.GetValueOrDefault()));
                    Assert.Equal(
                        [(long)firstSamples, (long)continuedSamples],
                        recordings.Select(item => item.RecordingSamples.GetValueOrDefault()));
                    Assert.Equal(firstMaterial.MaterialId, recordings[0].MaterialId);
                    Assert.Equal(firstMaterial.ContentSha256, recordings[0].ContentSha256);
                    var rereadFirst = await ReadMaterialBytesAsync(
                        continuedStore,
                        note.NoteId,
                        firstMaterial.MaterialId);
                    Assert.Equal(firstPcm, rereadFirst[44..]);
                    Assert.Equal(firstMaterial.ContentSha256, Sha256(rereadFirst));
                    var continuedMaterial = recordings[1];
                    Assert.NotEqual(firstMaterial.MaterialId, continuedMaterial.MaterialId);
                    var continuedBytes = await ReadMaterialBytesAsync(
                        continuedStore,
                        note.NoteId,
                        continuedMaterial.MaterialId);
                    Assert.Equal((long)(44 + continuedPcm.Length), continuedBytes.LongLength);
                    Assert.Equal(continuedPcm, continuedBytes[44..]);
                    Assert.Equal(continuedMaterial.ContentSha256, Sha256(continuedBytes));

                    var searchBox = Assert.IsType<TextBox>(window.FindName("SearchBox"));
                    var notesSort = Assert.IsType<ComboBox>(window.FindName("NotesSortBox"));
                    searchBox.Text = query;
                    notesSort.SelectedIndex = 0;
                    await WaitForLocalListOrderAsync(
                        window,
                        [note.NoteId, comparisonNote.NoteId]);

                    clock = secondPackagedAt;
                    await window.FinishCurrentNoteForTestAsync();
                    var continuedFinished = await continuedStore.LoadAsync(note.NoteId);
                    Assert.Equal(secondSavedAt, continuedFinished.UpdatedAt);
                    continuedVersion = await continuedStore.LoadVersionAsync(
                        note.NoteId,
                        continuedFinished.CurrentVersionId);
                    Assert.Equal(LocalNoteCheckpointReason.Finished, continuedVersion.Reason);
                    Assert.Equal(secondSavedAt, continuedVersion.ContentUpdatedAt);
                    Assert.Equal(secondPackagedAt, continuedVersion.CreatedAt);
                    Assert.NotEqual(firstVersion.VersionId, continuedVersion.VersionId);
                    continuedBundle = await new ServerNoteMaterialBundleBuilder(continuedStore)
                        .BuildAsync(note.NoteId, continuedVersion.VersionId);
                    AssertBundleContentClock(
                        continuedBundle,
                        secondSavedAt,
                        createdAt,
                        secondPackagedAt);
                    AssertBundleRecording(
                        continuedBundle,
                        recordingId,
                        firstSamples,
                        continuedSamples);
                    Assert.Equal(firstMaterial.ContentSha256, AudioSha(continuedBundle, 1));
                    Assert.Equal(continuedMaterial.ContentSha256, AudioSha(continuedBundle, 2));

                    var cloud = continuedProvider.GetRequiredService<CloudNoteMaterialService>();
                    continuedUpload = await cloud.UploadVersionAsync(
                        note.NoteId,
                        continuedVersion.VersionId,
                        userConfirmedStorage: true);
                    Assert.Equal("Uploaded", continuedUpload.Upload.Phase);
                    Assert.Equal(
                        continuedVersion.VersionId.ToString("D"),
                        continuedUpload.Upload.VersionId);
                    repeatedContinuedUpload = await cloud.UploadVersionAsync(
                        note.NoteId,
                        continuedVersion.VersionId,
                        userConfirmedStorage: true);
                    Assert.Equal(
                        continuedUpload.Upload.CreatedAt,
                        repeatedContinuedUpload.Upload.CreatedAt);
                    Assert.Equal(
                        continuedUpload.Upload.VersionId,
                        repeatedContinuedUpload.Upload.VersionId);

                    var current = Assert.IsType<NoteMaterialVersionDto>(
                        (await api.GetNativeNoteCurrentAsync(note.NoteId))?.Data);
                    Assert.Equal(continuedVersion.VersionId.ToString("D"), current.Upload.VersionId);
                    Assert.Equal("Uploaded", current.Upload.Phase);
                    Assert.True(current.Upload.IsCurrent);
                    Assert.Equal(continuedBundle.InputJson, current.InputJson);
                    Assert.Equal(continuedBundle.ManifestJson, current.ManifestJson);

                    serverOrderAfter = await RunServerSearchAsync(
                        window,
                        query,
                        [note.NoteId.ToString("D"), comparisonNote.NoteId.ToString("D")]);
                    var afterItems = window.SearchItemsForTest;
                    Assert.Equal(2, afterItems.Count);
                    Assert.Equal(secondSavedAt, afterItems[0].UpdatedAt);
                    Assert.Equal(comparisonEditedAt, afterItems[1].UpdatedAt);
                    Assert.Equal(createdAt, afterItems[0].CreatedAt);

                    var wanted = new HashSet<Guid> { note.NoteId, comparisonNote.NoteId };
                    var listOrder = await ReadServerListOrderAsync(auth, wanted);
                    Assert.Equal(
                        [note.NoteId.ToString("D"), comparisonNote.NoteId.ToString("D")],
                        listOrder);

                    IsolatedApiEnvironment.Trace(
                        "[E530-STAGE] second-save-and-upload "
                        + JsonSerializer.Serialize(new
                        {
                            noteId = note.NoteId,
                            recordingId,
                            continuedVersionId = continuedVersion.VersionId,
                            secondSavedAt,
                            secondPackagedAt,
                            uploadAt = continuedUpload.Upload.CreatedAt,
                            repeatedUploadAt = repeatedContinuedUpload.Upload.CreatedAt,
                            uploadVersionId = continuedUpload.Upload.VersionId,
                            localOrder = new[] { note.NoteId, comparisonNote.NoteId },
                            serverOrder = serverOrderAfter,
                            serverListOrder = listOrder,
                            currentVersionId = current.Upload.VersionId,
                        }));
                }
                finally
                {
                    Close(window);
                }
            });
        }
        finally
        {
            SwapServices(servicesBeforeContinuation);
        }

        await _isolated.RunProcessingClockProbeAsync(
            note.NoteId,
            continuedVersion.VersionId,
            query,
            recordingId);
        processing = Assert.IsType<NoteProcessingStatusDto>(
            (await api.GetNoteProcessingStatusAsync(
                note.NoteId,
                continuedVersion.VersionId))?.Data);
        Assert.Equal(NoteProcessingState.Completed, processing.State);
        Assert.Equal(NoteProcessingChainState.Succeeded, processing.Asr.State);
        Assert.Equal(NoteProcessingChainState.Succeeded, processing.Derived.State);
        Assert.Equal(continuedVersion.VersionId.ToString("D"), processing.VersionId);
        var asrTaskId = Guid.Parse(Assert.IsType<string>(processing.Asr.TaskId));
        asrTask = Assert.IsType<NoteAsrTaskDto>(
            (await api.GetNoteAsrTaskAsync(asrTaskId))?.Data);
        Assert.Equal(continuedVersion.VersionId.ToString("D"), asrTask.VersionId);
        Assert.Equal((long)(firstSamples + continuedSamples), asrTask.TotalSamples);
        Assert.Equal(asrTask.TotalSamples, asrTask.CompletedSamples);
        Assert.Equal(2, asrTask.TotalSegments);
        asrSegments = Assert.IsType<NoteAsrSegmentsDto>(
            (await api.GetNoteAsrTaskSegmentsAsync(
                asrTaskId,
                offset: 0,
                limit: 50))?.Data);
        Assert.Equal(2, asrSegments.Total);
        Assert.Equal(
            [1, 2],
            asrSegments.Items.Select(segment => segment.RecordingSegment));
        Assert.Equal(
            [(long)firstSamples, (long)continuedSamples],
            asrSegments.Items.Select(segment => segment.Samples));
        Assert.All(asrSegments.Items, segment =>
        {
            Assert.Equal("Succeeded", segment.Status);
            Assert.Contains("真实浏览器核对", segment.Transcript ?? string.Empty,
                StringComparison.Ordinal);
            var attempt = Assert.Single(
                segment.Attempts.Where(candidate => candidate.Status == "Succeeded"));
            Assert.Equal("Succeeded", attempt.Status);
            Assert.False(string.IsNullOrWhiteSpace(attempt.RequestId));
            Assert.False(string.IsNullOrWhiteSpace(attempt.LogId));
            Assert.Null(attempt.ErrorMessage);
        });
        var derivedTaskId = Guid.Parse(Assert.IsType<string>(processing.Derived.TaskId));
        derivedTask = Assert.IsType<NoteDerivedTaskDto>(
            (await api.GetNoteDerivedTaskAsync(derivedTaskId))?.Data);
        Assert.Equal(continuedVersion.VersionId.ToString("D"), derivedTask.SourceVersionId);
        Assert.Equal(note.NoteId.ToString("D"), derivedTask.NoteId);
        Assert.NotEqual(secondSavedAt, processing.UpdatedAt);
        Assert.NotEqual(firstPackagedAt, processing.CreatedAt);
        Assert.NotEqual(secondPackagedAt, processing.CreatedAt);
        Assert.NotEqual(continuedUpload.Upload.CreatedAt, processing.UpdatedAt);
        Assert.NotEqual(asrTask.UpdatedAt, derivedTask.UpdatedAt);

        var searchAfterProcessing = Assert.IsType<GlobalSearchResult>(
            (await api.SearchAsync(query, sort: "recent_edited"))?.Data);
        var wantedAfterProcessing = searchAfterProcessing.Items
            .Where(item => item.Id == note.NoteId.ToString("D")
                || item.Id == comparisonNote.NoteId.ToString("D"))
            .ToArray();
        Assert.Equal(
            [note.NoteId.ToString("D"), comparisonNote.NoteId.ToString("D")],
            wantedAfterProcessing.Select(item => item.Id));
        Assert.Equal(secondSavedAt, wantedAfterProcessing[0].UpdatedAt);
        var currentAfterProcessing = Assert.IsType<NoteMaterialVersionDto>(
            (await api.GetNativeNoteCurrentAsync(note.NoteId))?.Data);
        Assert.Equal(continuedVersion.VersionId.ToString("D"),
            currentAfterProcessing.Upload.VersionId);
        Assert.Equal(continuedBundle.InputJson, currentAfterProcessing.InputJson);
        Assert.Equal(continuedBundle.ManifestJson, currentAfterProcessing.ManifestJson);

        clock = reopenedAt;
        var reopenedStore = new LocalNoteStore(storeRoot, clock: () => clock);
        var reopenedNote = await reopenedStore.LoadAsync(note.NoteId);
        Assert.Equal(createdAt, reopenedNote.CreatedAt);
        Assert.Equal(secondSavedAt, reopenedNote.UpdatedAt);
        Assert.Equal(continuedVersion.VersionId, reopenedNote.CurrentVersionId);
        Assert.Equal(2, reopenedNote.Materials.Count);
        var reopenedLocalOrder = await reopenedStore.ListAsync(
            query,
            LocalNoteSort.UpdatedAtDescending);
        Assert.Equal(
            [note.NoteId, comparisonNote.NoteId],
            reopenedLocalOrder.Select(row => row.NoteId));

        await using var reopenedProvider = Services(
            reopenedStore,
            api,
            accountId,
            new RecoveryTestCaptureFactory());
        var servicesBeforeReopen = SwapServices(reopenedProvider);
        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    window.Show();
                    Assert.True(await window.OpenNoteForTestAsync(note.NoteId));
                    var notesList = Assert.IsType<ListBox>(window.FindName("NotesList"));
                    var row = Assert.Single(
                        notesList.Items.OfType<NativeNoteListRow>(),
                        candidate => candidate.Note.NoteId == note.NoteId);
                    var expectedText = "最后编辑 "
                        + secondSavedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                    reopenedEditText = row.UpdatedText;
                    Assert.Equal(expectedText, row.UpdatedText);
                    Assert.Equal(secondSavedAt, row.Note.UpdatedAt);

                    var searchBox = Assert.IsType<TextBox>(window.FindName("SearchBox"));
                    var notesSort = Assert.IsType<ComboBox>(window.FindName("NotesSortBox"));
                    searchBox.Text = query;
                    notesSort.SelectedIndex = 0;
                    await WaitForLocalListOrderAsync(
                        window,
                        [note.NoteId, comparisonNote.NoteId]);
                    await RunServerSearchAsync(
                        window,
                        query,
                        [note.NoteId.ToString("D"), comparisonNote.NoteId.ToString("D")]);
                    Assert.Equal(secondSavedAt, window.SearchItemsForTest[0].UpdatedAt);
                    Assert.Equal(comparisonEditedAt, window.SearchItemsForTest[1].UpdatedAt);
                }
                finally
                {
                    Close(window);
                }
            });
        }
        finally
        {
            SwapServices(servicesBeforeReopen);
        }

        var evidence = new
        {
            accountId,
            noteId = note.NoteId,
            comparisonNoteId = comparisonNote.NoteId,
            recordingId,
            createdAt,
            bodyEditedAt,
            firstSavedAt,
            firstPackagedAt,
            firstVersionId = firstVersion.VersionId,
            firstUploadAt = firstUpload.Upload.CreatedAt,
            comparisonCreatedAt,
            comparisonEditedAt,
            comparisonPackagedAt,
            comparisonVersionId = comparisonNote.CurrentVersionId,
            comparisonUploadAt = comparisonUpload.Upload.CreatedAt,
            secondSavedAt,
            secondPackagedAt,
            continuedVersionId = continuedVersion.VersionId,
            continuedContentUpdatedAt = continuedVersion.ContentUpdatedAt,
            continuedUploadAt = continuedUpload.Upload.CreatedAt,
            repeatedContinuedUploadAt = repeatedContinuedUpload.Upload.CreatedAt,
            firstSamples,
            continuedSamples,
            firstMaterialSha256 = firstMaterial.ContentSha256,
            continuedMaterialSha256 = continuedNote.Materials
                .Single(material => material.RecordingSegment == 2)
                .ContentSha256,
            asrTaskId = asrTask.TaskId,
            asrCreatedAt = asrTask.CreatedAt,
            asrUpdatedAt = asrTask.UpdatedAt,
            asrTotalSamples = asrTask.TotalSamples,
            asrSegments = asrSegments.Items.Select(segment => new
            {
                segment.Index,
                segment.RecordingSegment,
                segment.Samples,
                segment.Status,
                attempts = segment.Attempts.Select(attempt => new
                {
                    attempt.RequestId,
                    attempt.LogId,
                    attempt.Status,
                    attempt.ErrorMessage,
                }).ToArray(),
            }).ToArray(),
            derivedTaskId = derivedTask.TaskId,
            derivedCreatedAt = derivedTask.CreatedAt,
            derivedUpdatedAt = derivedTask.UpdatedAt,
            processingId = processing.ProcessingId,
            processingCreatedAt = processing.CreatedAt,
            processingUpdatedAt = processing.UpdatedAt,
            serverOrderBefore,
            serverOrderAfter,
            reopenedLocalOrder = reopenedLocalOrder.Select(row => row.NoteId).ToArray(),
            reopenedEditText,
            reopenedUpdatedAt = reopenedNote.UpdatedAt,
        };
        var evidenceLine = "[E530-CONTINUATION] "
            + JsonSerializer.Serialize(evidence);
        output.WriteLine(evidenceLine);
        IsolatedApiEnvironment.Trace(evidenceLine);
    }

    private ServiceProvider Services(
        LocalNoteStore store,
        ApiClient api,
        string accountId,
        IAudioCaptureBackendFactory captureFactory)
    {
        var recording = new WindowsRecordingService(
            store,
            captureFactory,
            Path.Combine(_root, "recordings"));
        var cloud = new CloudNoteMaterialService(
            api,
            store,
            () => new CloudNoteAccountScope(_isolated.ApiBaseUrl, accountId));
        return new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(recording)
            .AddSingleton(cloud)
            .AddSingleton(api)
            .BuildServiceProvider();
    }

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

    private static async Task<byte[]> ReadMaterialBytesAsync(
        LocalNoteStore store,
        Guid noteId,
        Guid materialId)
    {
        var resolved = await store.ResolveMaterialFileAsync(noteId, materialId);
        return await File.ReadAllBytesAsync(resolved.AbsolutePath);
    }

    private static string Sha256(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static void AssertBundleContentClock(
        ServerNoteMaterialBundle bundle,
        DateTimeOffset contentUpdatedAt,
        DateTimeOffset createdAt,
        DateTimeOffset packagedAt)
    {
        using var input = JsonDocument.Parse(bundle.InputJson);
        var note = input.RootElement.GetProperty("note");
        Assert.Equal(
            contentUpdatedAt.ToUnixTimeMilliseconds(),
            note.GetProperty("updatedAtMillis").GetInt64());
        Assert.Equal(
            createdAt.ToUnixTimeMilliseconds(),
            note.GetProperty("createdAtMillis").GetInt64());
        Assert.Equal(
            packagedAt.ToUnixTimeMilliseconds(),
            input.RootElement.GetProperty("createdAtMillis").GetInt64());
    }

    private static void AssertBundleRecording(
        ServerNoteMaterialBundle bundle,
        Guid recordingId,
        params int[] samples)
    {
        using var input = JsonDocument.Parse(bundle.InputJson);
        var recording = Assert.Single(
            input.RootElement.GetProperty("recordings").EnumerateArray());
        Assert.Equal(recordingId.ToString("D"), recording.GetProperty("id").GetString());
        var chunks = recording.GetProperty("chunks").EnumerateArray().ToArray();
        Assert.Equal(
            Enumerable.Range(1, samples.Length),
            chunks.Select(chunk => chunk.GetProperty("segment").GetInt32()));
        Assert.Equal(
            samples.Select(value => (long)value),
            chunks.Select(chunk => chunk.GetProperty("samples").GetInt64()));
        Assert.Equal(samples.Length, bundle.Files.Count(file => file.Kind == "AudioChunk"));
    }

    private static string AudioSha(ServerNoteMaterialBundle bundle, int segment)
        => bundle.Files.Single(file =>
            file.Kind == "AudioChunk" && file.Segment == segment).Sha256;

    private static async Task<IReadOnlyList<string>> RunServerSearchAsync(
        NativeNotesWindow window,
        string query,
        IReadOnlyList<string> expected)
    {
        var box = Assert.IsType<TextBox>(window.FindName("ServerSearchBox"));
        var sort = Assert.IsType<ComboBox>(window.FindName("ServerSearchSortBox"));
        var button = Assert.IsType<Button>(window.FindName("ServerSearchButton"));
        box.Text = query;
        sort.SelectedIndex = 1;
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        for (var attempt = 0; attempt < 400; attempt++)
        {
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            var actual = window.SearchItemsForTest.Select(item => item.Id).ToArray();
            if (actual.SequenceEqual(expected))
            {
                return actual;
            }

            await Task.Delay(50);
        }

        throw new XunitException(
            $"等待服务器搜索顺序 [{string.Join(",", expected)}] 超时；"
            + $"当前 [{string.Join(",", window.SearchItemsForTest.Select(item => item.Id))}]；"
            + $"状态：{window.SearchStatusForTest}");
    }

    private static async Task WaitForLocalListOrderAsync(
        NativeNotesWindow window,
        IReadOnlyList<Guid> expected)
    {
        var list = Assert.IsType<ListBox>(window.FindName("NotesList"));
        for (var attempt = 0; attempt < 400; attempt++)
        {
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            var actual = list.Items.OfType<NativeNoteListRow>()
                .Select(row => row.Note.NoteId)
                .ToArray();
            if (actual.SequenceEqual(expected))
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new XunitException(
            $"等待本机列表顺序 [{string.Join(",", expected)}] 超时；"
            + $"当前 [{string.Join(",", list.Items.OfType<NativeNoteListRow>()
                .Select(row => row.Note.NoteId))}]");
    }

    private static async Task WaitForAsync(Func<bool> ready, string expected)
    {
        for (var attempt = 0; attempt < 600; attempt++)
        {
            if (ready())
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new XunitException($"等待「{expected}」超时。");
    }

    private async Task<IReadOnlyList<string>> ReadServerListOrderAsync(
        AuthService auth,
        IReadOnlySet<Guid> wanted)
    {
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            auth.CurrentAccessToken);
        using var document = JsonDocument.Parse(await client.GetStringAsync(
            $"{_isolated.ApiBaseUrl}/api/v1/native-notes?offset=0&limit=50&sort=recent_edited"));
        return document.RootElement.GetProperty("data").GetProperty("items")
            .EnumerateArray()
            .Select(row => row.GetProperty("noteId").GetString())
            .Where(id => id is not null
                && Guid.TryParse(id, out var parsed)
                && wanted.Contains(parsed))
            .Select(id => id!)
            .ToArray();
    }
}
