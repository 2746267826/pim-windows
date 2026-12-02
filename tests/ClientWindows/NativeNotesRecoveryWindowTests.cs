using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Pim.Client.App;
using Pim.Client.Core.Services;
using Pim.Client.Core.Services.Notes;
using Xunit;
using Button = System.Windows.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;
using ListBox = System.Windows.Controls.ListBox;
using TextBlock = System.Windows.Controls.TextBlock;

namespace Pim.Client.App.Tests;

[Collection(WpfApplicationCollection.Name)]
public sealed class NativeNotesRecoveryWindowTests(WpfApplicationFixture wpf) : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "pim-native-notes-recovery-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task RecoveredNoteShowsListMarkerAndContinuesSameRecordingFromWindow()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("重启后的窗口继续");
        var recordingId = Guid.NewGuid();
        var recordings = Path.Combine(_root, "recordings");
        var wavPath = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            recordings,
            "window-recovery.wav",
            RecordingRecoveryTestArtifacts.PcmSamples(3_200));
        RecordingRecoveryTestArtifacts.WriteManifest(
            wavPath,
            note.NoteId,
            recordingId);
        var captures = new WindowCaptureFactory();
        var recording = new WindowsRecordingService(store, captures, recordings);
        var cloud = new CloudNoteMaterialService(
            new ApiClient(() => new ThrowingHandler()),
            store,
            () => null);
        await using var provider = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(recording)
            .AddSingleton(cloud)
            .AddSingleton(new ApiClient(() => new ThrowingHandler()))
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
                    var notesList = Assert.IsType<ListBox>(window.FindName("NotesList"));
                    var summary = Assert.IsType<NativeNoteListRow>(
                        notesList.Items[0]).Note;
                    Assert.Contains(
                        "录音已中断",
                        summary.ListDisplayTitle,
                        StringComparison.Ordinal);
                    var statusText = Assert.IsType<TextBlock>(
                        window.FindName("RecordingStatusText"));
                    var continueButton = Assert.IsType<Button>(
                        window.FindName("ContinueRecordingButton"));
                    var recordButton = Assert.IsType<Button>(
                        window.FindName("RecordButton"));
                    Assert.Equal(Visibility.Visible, continueButton.Visibility);
                    Assert.Contains("已中断", statusText.Text, StringComparison.Ordinal);

                    continueButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForWindowAsync(
                        window,
                        () => recording.IsRecording
                            && recording.CurrentState.Phase
                                == WindowsRecordingPhase.Recording,
                        "重启恢复后的继续按钮应重新打开采集");
                    Assert.Equal(recordingId, recording.CurrentState.RecordingId);
                    Assert.Equal(1, recording.CurrentState.SegmentNumber);
                    Assert.NotNull(captures.Last);

                    captures.Last!.Emit(
                        RecordingRecoveryTestArtifacts.PcmSamples(1_600));
                    await WaitForWindowAsync(
                        window,
                        () => recording.CurrentState.Elapsed
                            == TimeSpan.FromMilliseconds(300),
                        "恢复材料与新样本应按 PCM 样本累计时长");

                    recordButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForWindowAsync(
                        window,
                        () => !recording.IsRecording
                            && recording.CurrentState.Phase
                                == WindowsRecordingPhase.Completed
                            && statusText.Text.Contains(
                                "已保存",
                                StringComparison.Ordinal),
                        "停止按钮应把续录追加到原录音并清除中断状态");

                    var saved = await store.LoadAsync(note.NoteId);
                    Assert.Null(saved.InterruptedRecording);
                    Assert.Equal(2, saved.Materials.Count);
                    Assert.All(
                        saved.Materials,
                        material => Assert.Equal(recordingId, material.RecordingId));
                    Assert.Equal(
                        [1, 2],
                        saved.Materials.Select(material => material.RecordingSegment));
                    Assert.Equal(
                        9_600L,
                        saved.Materials.Sum(material => material.Length - 44));
                    var refreshed = Assert.Single(await store.ListAsync());
                    Assert.DoesNotContain(
                        "录音已中断",
                        refreshed.ListDisplayTitle,
                        StringComparison.Ordinal);
                    Assert.Equal(Visibility.Collapsed, continueButton.Visibility);
                    Assert.Equal("● 开始录音", recordButton.Content?.ToString());
                }
                finally
                {
                    typeof(NativeNotesWindow)
                        .GetField(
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
    public async Task OtherRecordingSaveKeepsRecoveredRecordingContinuableFromWindow()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("同篇另一条录音保存后继续原录音");
        var recordingId = Guid.NewGuid();
        var recordings = Path.Combine(_root, "recordings");
        var recoveredWave = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            recordings,
            "coexisting-recovery.wav",
            RecordingRecoveryTestArtifacts.PcmSamples(200));
        RecordingRecoveryTestArtifacts.WriteManifest(
            recoveredWave,
            note.NoteId,
            recordingId);
        var recoveryCaptures = new WindowCaptureFactory();
        Guid? otherRecordingId;
        await using (var recovery = new WindowsRecordingService(
            store,
            recoveryCaptures,
            recordings))
        {
            Assert.Equal(
                1,
                (await recovery.RecoverInterruptedRecordingsAsync()).RecoveredCount);
            await recovery.StartAsync(note.NoteId);
            otherRecordingId = recovery.CurrentState.RecordingId;
            recoveryCaptures.Last!.Emit(
                RecordingRecoveryTestArtifacts.PcmSamples(300));
            var savedOther = await recovery.StopAsync();
            Assert.NotNull(savedOther);
            Assert.NotNull(otherRecordingId);
            Assert.NotEqual(recordingId, otherRecordingId.Value);
        }

        var readStore = new LocalNoteStore(store.Root);
        var readBack = await readStore.LoadAsync(note.NoteId);
        Assert.Equal(2, readBack.Materials.Count(IsRecordingMaterial));
        Assert.Equal(
            recordingId,
            Assert.IsType<LocalNoteInterruptedRecording>(
                readBack.InterruptedRecording).RecordingId);
        Assert.Contains(
            readBack.Materials,
            material => material.RecordingId == recordingId);
        Assert.Contains(
            readBack.Materials,
            material => material.RecordingId == otherRecordingId);

        var captures = new WindowCaptureFactory();
        var recording = new WindowsRecordingService(readStore, captures, recordings);
        var cloud = new CloudNoteMaterialService(
            new ApiClient(() => new ThrowingHandler()),
            readStore,
            () => null);
        await using var provider = new ServiceCollection()
            .AddSingleton(readStore)
            .AddSingleton(recording)
            .AddSingleton(cloud)
            .AddSingleton(new ApiClient(() => new ThrowingHandler()))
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
                    var continueButton = Assert.IsType<Button>(
                        window.FindName("ContinueRecordingButton"));
                    var recordButton = Assert.IsType<Button>(
                        window.FindName("RecordButton"));
                    var statusText = Assert.IsType<TextBlock>(
                        window.FindName("RecordingStatusText"));
                    Assert.Equal(Visibility.Visible, continueButton.Visibility);

                    continueButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForWindowAsync(
                        window,
                        () => recording.IsRecording
                            && recording.CurrentState.Phase
                                == WindowsRecordingPhase.Recording,
                        "保存同篇另一条录音后，仍应通过窗口继续原录音");
                    Assert.Equal(recordingId, recording.CurrentState.RecordingId);
                    Assert.Equal(1, recording.CurrentState.SegmentNumber);
                    Assert.Contains("录音 1", statusText.Text, StringComparison.Ordinal);

                    captures.Last!.Emit(
                        RecordingRecoveryTestArtifacts.PcmSamples(100));
                    recordButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForWindowAsync(
                        window,
                        () => !recording.IsRecording
                            && recording.CurrentState.Phase
                                == WindowsRecordingPhase.Completed,
                        "继续后的停止按钮应保存原录音的新内部段");

                    var saved = await readStore.LoadAsync(note.NoteId);
                    var originalMaterials = saved.Materials
                        .Where(material => material.RecordingId == recordingId)
                        .OrderBy(material => material.RecordingSegment)
                        .ToArray();
                    Assert.Equal(
                        [1, 2],
                        originalMaterials.Select(
                            material => material.RecordingSegment.GetValueOrDefault()));
                    Assert.Null(saved.InterruptedRecording);
                }
                finally
                {
                    CloseWindow(window);
                }
            });
        }
        finally
        {
            appServices.SetValue(null, previous);
        }
    }

    [Fact]
    public async Task UnrecoveredOriginalArtifactsShowPendingRecoveryInsteadOfRecoveredAudio()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("损坏录音尚未恢复");
        var recordings = Path.Combine(_root, "recordings");
        var corruptWave = RecordingRecoveryTestArtifacts.WriteCorruptWave(
            recordings,
            "unrecovered-corrupt.wav");
        RecordingRecoveryTestArtifacts.WriteManifest(
            corruptWave,
            note.NoteId,
            Guid.NewGuid());
        var captures = new WindowCaptureFactory();
        var recording = new WindowsRecordingService(store, captures, recordings);
        var cloud = new CloudNoteMaterialService(
            new ApiClient(() => new ThrowingHandler()),
            store,
            () => null);
        await using var provider = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(recording)
            .AddSingleton(cloud)
            .AddSingleton(new ApiClient(() => new ThrowingHandler()))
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
                    var statusText = Assert.IsType<TextBlock>(
                        window.FindName("RecordingStatusText"));
                    var continueButton = Assert.IsType<Button>(
                        window.FindName("ContinueRecordingButton"));
                    Assert.Empty((await store.LoadAsync(note.NoteId)).Materials);
                    Assert.Equal(Visibility.Visible, continueButton.Visibility);
                    Assert.Contains("尚未恢复", statusText.Text, StringComparison.Ordinal);
                    Assert.Contains("保留原件", statusText.Text, StringComparison.Ordinal);
                    Assert.DoesNotContain(
                        "已恢复本机材料",
                        statusText.Text,
                        StringComparison.Ordinal);
                }
                finally
                {
                    CloseWindow(window);
                }
            });
        }
        finally
        {
            appServices.SetValue(null, previous);
        }
    }

    [Fact]
    public async Task PartialRecoveryWindowShowsRecoveredAndPendingSegmentCounts()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("部分恢复段数提示");
        var recordingId = Guid.NewGuid();
        var recordings = Path.Combine(_root, "recordings");
        var first = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            recordings,
            "partial-counts-01.wav",
            RecordingRecoveryTestArtifacts.PcmSamples(200));
        RecordingRecoveryTestArtifacts.WriteManifest(
            first,
            note.NoteId,
            recordingId,
            recordingSegment: 1);
        var delayed = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            recordings,
            "partial-counts-02.wav",
            RecordingRecoveryTestArtifacts.PcmSamples(300));
        RecordingRecoveryTestArtifacts.WriteManifest(
            delayed,
            note.NoteId,
            recordingId,
            recordingSegment: 2);
        var heldPath = delayed + ".held";
        File.Move(delayed, heldPath);

        var captures = new WindowCaptureFactory();
        var recording = new WindowsRecordingService(store, captures, recordings);
        var cloud = new CloudNoteMaterialService(
            new ApiClient(() => new ThrowingHandler()),
            store,
            () => null);
        await using var provider = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(recording)
            .AddSingleton(cloud)
            .AddSingleton(new ApiClient(() => new ThrowingHandler()))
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
                    var statusText = Assert.IsType<TextBlock>(
                        window.FindName("RecordingStatusText"));
                    var continueButton = Assert.IsType<Button>(
                        window.FindName("ContinueRecordingButton"));
                    var saved = await store.LoadAsync(note.NoteId);
                    var marker = Assert.Single(saved.EffectiveInterruptedRecordings);
                    Assert.Equal(recordingId, marker.RecordingId);
                    Assert.Equal(1, marker.RecoveredSegmentCount);
                    Assert.Equal(1, marker.PendingSegmentCount);
                    Assert.Equal(Visibility.Visible, continueButton.Visibility);
                    Assert.Contains("已恢复 1 段", statusText.Text, StringComparison.Ordinal);
                    Assert.Contains(
                        "1 段待恢复",
                        statusText.Text,
                        StringComparison.Ordinal);
                }
                finally
                {
                    CloseWindow(window);
                }
            });
        }
        finally
        {
            appServices.SetValue(null, previous);
        }
    }

    [Fact]
    public async Task StartupScanThenWindowRefreshKeepsPartialRecoveryCounts()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("启动预扫描后保持部分恢复段数");
        var recordingId = Guid.NewGuid();
        var recordings = Path.Combine(_root, "recordings");
        var first = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            recordings,
            "startup-counts-01.wav",
            RecordingRecoveryTestArtifacts.PcmSamples(200));
        RecordingRecoveryTestArtifacts.WriteManifest(
            first,
            note.NoteId,
            recordingId,
            recordingSegment: 1);
        var delayed = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            recordings,
            "startup-counts-02.wav",
            RecordingRecoveryTestArtifacts.PcmSamples(300));
        RecordingRecoveryTestArtifacts.WriteManifest(
            delayed,
            note.NoteId,
            recordingId,
            recordingSegment: 2);
        var heldPath = delayed + ".held";
        File.Move(delayed, heldPath);

        var captures = new WindowCaptureFactory();
        var recording = new WindowsRecordingService(store, captures, recordings);
        Assert.Equal(
            1,
            (await recording.RecoverInterruptedRecordingsAsync()).RecoveredCount);
        var afterStartupScan = Assert.Single(
            (await store.LoadAsync(note.NoteId)).EffectiveInterruptedRecordings);
        Assert.Equal(1, afterStartupScan.RecoveredSegmentCount);
        Assert.Equal(1, afterStartupScan.PendingSegmentCount);

        var cloud = new CloudNoteMaterialService(
            new ApiClient(() => new ThrowingHandler()),
            store,
            () => null);
        await using var provider = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(recording)
            .AddSingleton(cloud)
            .AddSingleton(new ApiClient(() => new ThrowingHandler()))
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
                    var statusText = Assert.IsType<TextBlock>(
                        window.FindName("RecordingStatusText"));
                    var saved = await store.LoadAsync(note.NoteId);
                    var marker = Assert.Single(saved.EffectiveInterruptedRecordings);
                    Assert.Equal(1, marker.RecoveredSegmentCount);
                    Assert.Equal(1, marker.PendingSegmentCount);
                    Assert.Contains(
                        "已恢复 1 段",
                        statusText.Text,
                        StringComparison.Ordinal);
                    Assert.Contains(
                        "1 段待恢复",
                        statusText.Text,
                        StringComparison.Ordinal);
                }
                finally
                {
                    CloseWindow(window);
                }
            });
        }
        finally
        {
            appServices.SetValue(null, previous);
        }
    }

    [Fact]
    public async Task RecoveryScanOverflowWindowRefreshAdvancesToReadableSecondSegment()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("窗口刷新推进扫描上限外段");
        var recordings = Path.Combine(_root, "recordings");
        var recordingId = Guid.NewGuid();
        var firstPcm = RecordingRecoveryTestArtifacts.PcmSamples(200);
        var secondPcm = RecordingRecoveryTestArtifacts.PcmSamples(300);
        var firstWave = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            recordings,
            "000-window-overflow-first.wav",
            firstPcm);
        RecordingRecoveryTestArtifacts.WriteManifest(
            firstWave,
            note.NoteId,
            recordingId,
            recordingNumber: 1,
            recordingSegment: 1);
        var fillerWaves = new List<string>();
        for (var index = 0; index < 65; index++)
        {
            var filler = RecordingRecoveryTestArtifacts.WriteSealedWave(
                recordings,
                $"100-window-unreadable-{index:D2}.wav",
                RecordingRecoveryTestArtifacts.PcmSamples(2));
            RecordingRecoveryTestArtifacts.WriteManifest(
                filler,
                Guid.NewGuid(),
                Guid.NewGuid());
            fillerWaves.Add(filler);
        }

        var secondWave = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            recordings,
            "zzz-window-overflow-second.wav",
            secondPcm);
        RecordingRecoveryTestArtifacts.WriteManifest(
            secondWave,
            note.NoteId,
            recordingId,
            recordingNumber: 1,
            recordingSegment: 2);

        var captures = new WindowCaptureFactory();
        var recording = new WindowsRecordingService(store, captures, recordings);
        Assert.Equal(
            1,
            (await recording.RecoverInterruptedRecordingsAsync()).RecoveredCount);
        var startupMarker = Assert.Single(
            (await store.LoadAsync(note.NoteId)).EffectiveInterruptedRecordings);
        Assert.Equal(1, startupMarker.RecoveredSegmentCount);
        Assert.Equal(1, startupMarker.PendingSegmentCount);

        var cloud = new CloudNoteMaterialService(
            new ApiClient(() => new ThrowingHandler()),
            store,
            () => null);
        await using var provider = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(recording)
            .AddSingleton(cloud)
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
                    var refreshed = await store.LoadAsync(note.NoteId);
                    var marker = Assert.Single(
                        refreshed.EffectiveInterruptedRecordings);
                    Assert.Equal(2, marker.RecoveredSegmentCount);
                    Assert.Equal(0, marker.PendingSegmentCount);
                    var materials = refreshed.Materials
                        .Where(material => material.RecordingId == recordingId)
                        .OrderBy(material => material.RecordingSegment)
                        .ToArray();
                    Assert.Equal(
                        [1, 2],
                        materials.Select(
                            material => material.RecordingSegment.GetValueOrDefault()));
                    await RecordingRecoveryTestArtifacts.AssertMaterialBytesAsync(
                        store,
                        note.NoteId,
                        materials[0],
                        firstPcm);
                    await RecordingRecoveryTestArtifacts.AssertMaterialBytesAsync(
                        store,
                        note.NoteId,
                        materials[1],
                        secondPcm);
                    var statusText = Assert.IsType<TextBlock>(
                        window.FindName("RecordingStatusText"));
                    Assert.Contains(
                        "已中断",
                        statusText.Text,
                        StringComparison.Ordinal);
                    var notesList = Assert.IsType<ListBox>(
                        window.FindName("NotesList"));
                    var summary = Assert.IsType<NativeNoteListRow>(
                        notesList.Items[0]).Note;
                    Assert.Contains(
                        "录音已中断",
                        summary.ListDisplayTitle,
                        StringComparison.Ordinal);
                }
                finally
                {
                    CloseWindow(window);
                }
            });
        }
        finally
        {
            appServices.SetValue(null, previous);
        }

        Assert.False(File.Exists(secondWave));
        Assert.All(fillerWaves, filler => Assert.True(File.Exists(filler)));
        Assert.All(
            fillerWaves,
            filler => Assert.True(
                File.Exists(RecordingRecoveryFiles.ManifestPath(filler))));

        var reopenedStore = new LocalNoteStore(store.Root);
        var reopenedRecording = new WindowsRecordingService(
            reopenedStore,
            new WindowCaptureFactory(),
            recordings);
        var reopenedCloud = new CloudNoteMaterialService(
            new ApiClient(() => new ThrowingHandler()),
            reopenedStore,
            () => null);
        await using var reopenedProvider = new ServiceCollection()
            .AddSingleton(reopenedStore)
            .AddSingleton(reopenedRecording)
            .AddSingleton(reopenedCloud)
            .BuildServiceProvider();
        var previousReopened = (IServiceProvider?)appServices.GetValue(null);
        appServices.SetValue(null, reopenedProvider);
        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    Assert.True(await window.OpenNoteForTestAsync(note.NoteId));
                    var reopenedNote = await reopenedStore.LoadAsync(note.NoteId);
                    var marker = Assert.Single(
                        reopenedNote.EffectiveInterruptedRecordings);
                    Assert.Equal(recordingId, marker.RecordingId);
                    Assert.Equal(1, marker.RecordingNumber);
                    Assert.Equal(2, marker.RecoveredSegmentCount);
                    Assert.Equal(0, marker.PendingSegmentCount);
                    var materials = reopenedNote.Materials
                        .Where(material => material.RecordingId == recordingId)
                        .OrderBy(material => material.RecordingSegment)
                        .ToArray();
                    Assert.Equal(
                        [1, 2],
                        materials.Select(
                            material => material.RecordingSegment.GetValueOrDefault()));
                    Assert.Equal(
                        [200L, 300L],
                        materials.Select(
                            material => material.RecordingSamples.GetValueOrDefault()));
                }
                finally
                {
                    CloseWindow(window);
                }
            });
        }
        finally
        {
            appServices.SetValue(null, previousReopened);
        }
    }

    [Fact]
    public async Task SavedRecordingNumberStaysReservedAcrossWindowReopenAndThirdRecording()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("窗口重开后的录音编号");
        var recordings = Path.Combine(_root, "recordings");
        var pendingRecordingId = Guid.NewGuid();
        var pendingPcm = RecordingRecoveryTestArtifacts.PcmSamples(200);
        var pendingWave = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            recordings,
            "window-numbering-pending.wav",
            pendingPcm);
        RecordingRecoveryTestArtifacts.WriteManifest(
            pendingWave,
            note.NoteId,
            pendingRecordingId,
            recordingNumber: 1,
            recordingSegment: 1);
        var heldPath = pendingWave + ".held";
        File.Move(pendingWave, heldPath);

        var captures = new WindowCaptureFactory();
        var recording = new WindowsRecordingService(store, captures, recordings);
        Assert.Equal(
            1,
            (await recording.RecoverInterruptedRecordingsAsync()).CorruptedCount);
        var pendingMarker = Assert.Single(
            (await store.LoadAsync(note.NoteId)).EffectiveInterruptedRecordings);
        Assert.Equal(pendingRecordingId, pendingMarker.RecordingId);
        Assert.Equal(1, pendingMarker.RecordingNumber);
        Assert.Empty((await store.LoadAsync(note.NoteId)).Materials);

        var cloud = new CloudNoteMaterialService(
            new ApiClient(() => new ThrowingHandler()),
            store,
            () => null);
        await using var provider = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(recording)
            .AddSingleton(cloud)
            .BuildServiceProvider();
        var appServices = typeof(App).GetProperty(
            nameof(App.Services),
            BindingFlags.Public | BindingFlags.Static)!;
        var previous = (IServiceProvider?)appServices.GetValue(null);
        appServices.SetValue(null, provider);
        var secondPcm = RecordingRecoveryTestArtifacts.PcmSamples(120);
        var secondRecordingId = Guid.Empty;
        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    Assert.True(await window.OpenNoteForTestAsync(note.NoteId));
                    var recordButton = Assert.IsType<Button>(
                        window.FindName("RecordButton"));
                    recordButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForWindowAsync(
                        window,
                        () => recording.IsRecording
                            && recording.CurrentState.Phase
                                == WindowsRecordingPhase.Recording,
                        "窗口应按已保存会话之后的编号开始录音 B");
                    Assert.Equal(2, recording.CurrentState.SegmentNumber);
                    secondRecordingId = Assert.IsType<Guid>(
                        recording.CurrentState.RecordingId);
                    Assert.NotEqual(pendingRecordingId, secondRecordingId);
                    captures.Last!.Emit(secondPcm);
                    recordButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForWindowAsync(
                        window,
                        () => !recording.IsRecording
                            && recording.CurrentState.Phase
                                == WindowsRecordingPhase.Completed,
                        "窗口应正常停止并保存录音 B");
                    var afterSecond = await store.LoadAsync(note.NoteId);
                    var secondMaterial = Assert.Single(
                        afterSecond.Materials,
                        material => material.RecordingId == secondRecordingId);
                    Assert.Contains(
                        "-s0002-",
                        secondMaterial.DisplayName,
                        StringComparison.Ordinal);
                    Assert.Equal(
                        pendingRecordingId,
                        Assert.Single(
                            afterSecond.EffectiveInterruptedRecordings)
                            .RecordingId);
                }
                finally
                {
                    CloseWindow(window);
                }
            });
        }
        finally
        {
            appServices.SetValue(null, previous);
        }

        var reopenedStore = new LocalNoteStore(store.Root);
        var reopenedCaptures = new WindowCaptureFactory();
        var reopenedRecording = new WindowsRecordingService(
            reopenedStore,
            reopenedCaptures,
            recordings);
        var reopenedCloud = new CloudNoteMaterialService(
            new ApiClient(() => new ThrowingHandler()),
            reopenedStore,
            () => null);
        await using var reopenedProvider = new ServiceCollection()
            .AddSingleton(reopenedStore)
            .AddSingleton(reopenedRecording)
            .AddSingleton(reopenedCloud)
            .BuildServiceProvider();
        var previousReopened = (IServiceProvider?)appServices.GetValue(null);
        appServices.SetValue(null, reopenedProvider);
        var thirdPcm = RecordingRecoveryTestArtifacts.PcmSamples(80);
        var thirdRecordingId = Guid.Empty;
        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    Assert.True(await window.OpenNoteForTestAsync(note.NoteId));
                    var recordButton = Assert.IsType<Button>(
                        window.FindName("RecordButton"));
                    recordButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForWindowAsync(
                        window,
                        () => reopenedRecording.IsRecording
                            && reopenedRecording.CurrentState.Phase
                                == WindowsRecordingPhase.Recording,
                        "重开窗口后应开始录音 C");
                    Assert.Equal(
                        3,
                        reopenedRecording.CurrentState.SegmentNumber);
                    thirdRecordingId = Assert.IsType<Guid>(
                        reopenedRecording.CurrentState.RecordingId);
                    Assert.NotEqual(pendingRecordingId, thirdRecordingId);
                    Assert.NotEqual(secondRecordingId, thirdRecordingId);
                    reopenedCaptures.Last!.Emit(thirdPcm);
                    recordButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForWindowAsync(
                        window,
                        () => !reopenedRecording.IsRecording
                            && reopenedRecording.CurrentState.Phase
                                == WindowsRecordingPhase.Completed,
                        "窗口应正常停止并保存录音 C");

                    var afterThird = await reopenedStore.LoadAsync(note.NoteId);
                    var thirdMaterial = Assert.Single(
                        afterThird.Materials,
                        material => material.RecordingId == thirdRecordingId);
                    Assert.Contains(
                        "-s0003-",
                        thirdMaterial.DisplayName,
                        StringComparison.Ordinal);
                    var secondMaterial = Assert.Single(
                        afterThird.Materials,
                        material => material.RecordingId == secondRecordingId);
                    Assert.Contains(
                        "-s0002-",
                        secondMaterial.DisplayName,
                        StringComparison.Ordinal);
                    await RecordingRecoveryTestArtifacts.AssertMaterialBytesAsync(
                        reopenedStore,
                        note.NoteId,
                        secondMaterial,
                        secondPcm);
                    await RecordingRecoveryTestArtifacts.AssertMaterialBytesAsync(
                        reopenedStore,
                        note.NoteId,
                        thirdMaterial,
                        thirdPcm);
                    var marker = Assert.Single(
                        afterThird.EffectiveInterruptedRecordings);
                    Assert.Equal(pendingRecordingId, marker.RecordingId);
                    Assert.Equal(1, marker.RecordingNumber);
                }
                finally
                {
                    CloseWindow(window);
                }
            });

            File.Move(heldPath, pendingWave);
            Assert.Equal(
                1,
                (await reopenedRecording.RecoverInterruptedRecordingsAsync())
                    .RecoveredCount);
            var continuedPcm = RecordingRecoveryTestArtifacts.PcmSamples(60);
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    Assert.True(await window.OpenNoteForTestAsync(note.NoteId));
                    var continueButton = Assert.IsType<Button>(
                        window.FindName("ContinueRecordingButton"));
                    var recordButton = Assert.IsType<Button>(
                        window.FindName("RecordButton"));
                    Assert.Equal(Visibility.Visible, continueButton.Visibility);
                    continueButton.RaiseEvent(
                        new RoutedEventArgs(Button.ClickEvent));
                    await WaitForWindowAsync(
                        window,
                        () => reopenedRecording.IsRecording
                            && reopenedRecording.CurrentState.RecordingId
                                == pendingRecordingId,
                        "窗口应按原录音身份继续录音 A");
                    Assert.Equal(
                        1,
                        reopenedRecording.CurrentState.SegmentNumber);
                    reopenedCaptures.Last!.Emit(continuedPcm);
                    recordButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForWindowAsync(
                        window,
                        () => !reopenedRecording.IsRecording
                            && reopenedRecording.CurrentState.Phase
                                == WindowsRecordingPhase.Completed,
                        "窗口应保存录音 A 的续录段");

                    var continued = await reopenedStore.LoadAsync(note.NoteId);
                    var pendingMaterials = continued.Materials
                        .Where(material =>
                            material.RecordingId == pendingRecordingId)
                        .OrderBy(material => material.RecordingSegment)
                        .ToArray();
                    Assert.Equal(
                        [1, 2],
                        pendingMaterials.Select(
                            material => material.RecordingSegment.GetValueOrDefault()));
                    Assert.Contains(
                        "录音 1-",
                        pendingMaterials[0].DisplayName,
                        StringComparison.Ordinal);
                    await RecordingRecoveryTestArtifacts.AssertMaterialBytesAsync(
                        reopenedStore,
                        note.NoteId,
                        pendingMaterials[0],
                        pendingPcm);
                    await RecordingRecoveryTestArtifacts.AssertMaterialBytesAsync(
                        reopenedStore,
                        note.NoteId,
                        pendingMaterials[1],
                        continuedPcm);
                    Assert.Empty(continued.EffectiveInterruptedRecordings);
                    Assert.Equal(4, continued.Materials.Count);
                }
                finally
                {
                    CloseWindow(window);
                }
            });
        }
        finally
        {
            appServices.SetValue(null, previousReopened);
        }
    }

    [Fact]
    public async Task ContinuationSaveFromWindowAdvancesEditTimeAndReopensRecentOrder()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("窗口续录保存时间");
        var recordings = Path.Combine(_root, "recordings");
        var recordingId = Guid.NewGuid();
        var firstPcm = RecordingRecoveryTestArtifacts.PcmSamples(200);
        var continuedPcm = RecordingRecoveryTestArtifacts.PcmSamples(240);
        var firstWave = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            recordings,
            "window-edit-time-01.wav",
            firstPcm);
        RecordingRecoveryTestArtifacts.WriteManifest(
            firstWave,
            note.NoteId,
            recordingId,
            recordingNumber: 1,
            recordingSegment: 1);
        var captures = new WindowCaptureFactory();
        var recording = new WindowsRecordingService(store, captures, recordings);
        Assert.Equal(
            1,
            (await recording.RecoverInterruptedRecordingsAsync()).RecoveredCount);
        var afterFirstSave = await store.LoadAsync(note.NoteId);
        var createdAt = afterFirstSave.CreatedAt;
        var firstUpdatedAt = afterFirstSave.UpdatedAt;
        var versionId = afterFirstSave.CurrentVersionId;
        var firstMaterial = Assert.Single(
            afterFirstSave.Materials,
            material => material.RecordingId == recordingId);
        var firstResolved = await store.ResolveMaterialFileAsync(
            note.NoteId,
            firstMaterial.MaterialId);
        var firstBytes = await File.ReadAllBytesAsync(firstResolved.AbsolutePath);
        var marker = Assert.Single(
            afterFirstSave.EffectiveInterruptedRecordings);
        Assert.Equal(recordingId, marker.RecordingId);
        Assert.Equal(1, marker.RecoveredSegmentCount);
        Assert.Equal(0, marker.PendingSegmentCount);

        await Task.Delay(100);
        var other = await store.CreateAsync("窗口另篇编辑");
        var editedOther = await store.SaveDraftAsync(
            other.NoteId,
            "窗口另篇已编辑",
            "另篇正文在续录保存之前发生变化。");
        Assert.True(editedOther.UpdatedAt > firstUpdatedAt);
        var beforeContinue = (await store.ListAsync())
            .Select(summary => summary.NoteId)
            .ToArray();
        Assert.Equal([other.NoteId, note.NoteId], beforeContinue);

        var cloud = new CloudNoteMaterialService(
            new ApiClient(() => new ThrowingHandler()),
            store,
            () => null);
        await using var provider = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(recording)
            .AddSingleton(cloud)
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
                    var continueButton = Assert.IsType<Button>(
                        window.FindName("ContinueRecordingButton"));
                    var recordButton = Assert.IsType<Button>(
                        window.FindName("RecordButton"));
                    var notesList = Assert.IsType<ListBox>(
                        window.FindName("NotesList"));
                    Assert.Equal(Visibility.Visible, continueButton.Visibility);
                    Assert.Equal(
                        other.NoteId,
                        Assert.IsType<NativeNoteListRow>(
                            notesList.Items[0]).Note.NoteId);
                    continueButton.RaiseEvent(
                        new RoutedEventArgs(Button.ClickEvent));
                    await WaitForWindowAsync(
                        window,
                        () => recording.IsRecording
                            && recording.CurrentState.RecordingId == recordingId
                            && recording.CurrentState.Phase
                                == WindowsRecordingPhase.Recording,
                        "窗口应按原录音身份继续采集");
                    Assert.Equal(1, recording.CurrentState.SegmentNumber);
                    captures.Last!.Emit(continuedPcm);
                    recordButton.RaiseEvent(
                        new RoutedEventArgs(Button.ClickEvent));
                    var statusText = Assert.IsType<TextBlock>(
                        window.FindName("RecordingStatusText"));
                    await WaitForWindowAsync(
                        window,
                        () => !recording.IsRecording
                            && recording.CurrentState.Phase
                                == WindowsRecordingPhase.Completed
                            && statusText.Text.Contains(
                                "已保存",
                                StringComparison.Ordinal),
                        "窗口应保存续录并刷新最近编辑行序");
                    await WaitForWindowAsync(
                        window,
                        () => notesList.Items.Count >= 2
                            && Assert.IsType<NativeNoteListRow>(
                                notesList.Items[0]).Note.NoteId == note.NoteId,
                        "续录保存后原笔记应排到最近编辑首位");

                    var saved = await store.LoadAsync(note.NoteId);
                    Assert.True(saved.UpdatedAt > editedOther.UpdatedAt);
                    Assert.Equal(createdAt, saved.CreatedAt);
                    Assert.Equal(versionId, saved.CurrentVersionId);
                    var materials = saved.Materials
                        .Where(material => material.RecordingId == recordingId)
                        .OrderBy(material => material.RecordingSegment)
                        .ToArray();
                    Assert.Equal(
                        [1, 2],
                        materials.Select(
                            material => material.RecordingSegment.GetValueOrDefault()));
                    Assert.Equal(
                        [200L, 240L],
                        materials.Select(
                            material => material.RecordingSamples.GetValueOrDefault()));
                    Assert.Equal(firstMaterial.MaterialId, materials[0].MaterialId);
                    Assert.Equal(
                        firstBytes,
                        await File.ReadAllBytesAsync(
                            (await store.ResolveMaterialFileAsync(
                                note.NoteId,
                                materials[0].MaterialId)).AbsolutePath));
                    await RecordingRecoveryTestArtifacts.AssertMaterialBytesAsync(
                        store,
                        note.NoteId,
                        materials[1],
                        continuedPcm);
                    Assert.Empty(saved.EffectiveInterruptedRecordings);
                }
                finally
                {
                    CloseWindow(window);
                }
            });
        }
        finally
        {
            appServices.SetValue(null, previous);
        }

        var reopenedStore = new LocalNoteStore(store.Root);
        var reopenedRecording = new WindowsRecordingService(
            reopenedStore,
            new WindowCaptureFactory(),
            recordings);
        var reopenedCloud = new CloudNoteMaterialService(
            new ApiClient(() => new ThrowingHandler()),
            reopenedStore,
            () => null);
        await using var reopenedProvider = new ServiceCollection()
            .AddSingleton(reopenedStore)
            .AddSingleton(reopenedRecording)
            .AddSingleton(reopenedCloud)
            .BuildServiceProvider();
        var previousReopened = (IServiceProvider?)appServices.GetValue(null);
        appServices.SetValue(null, reopenedProvider);
        try
        {
            await wpf.RunAsync(async () =>
            {
                var window = new NativeNotesWindow();
                try
                {
                    Assert.True(await window.OpenNoteForTestAsync(note.NoteId));
                    var reopened = await reopenedStore.LoadAsync(note.NoteId);
                    Assert.Equal(createdAt, reopened.CreatedAt);
                    Assert.Equal(versionId, reopened.CurrentVersionId);
                    var materials = reopened.Materials
                        .Where(material => material.RecordingId == recordingId)
                        .OrderBy(material => material.RecordingSegment)
                        .ToArray();
                    Assert.Equal(
                        [1, 2],
                        materials.Select(
                            material => material.RecordingSegment.GetValueOrDefault()));
                    Assert.Equal(
                        firstMaterial.MaterialId,
                        materials[0].MaterialId);
                    Assert.Equal(
                        firstBytes,
                        await File.ReadAllBytesAsync(
                            (await reopenedStore.ResolveMaterialFileAsync(
                                note.NoteId,
                                materials[0].MaterialId)).AbsolutePath));
                    Assert.Single(
                        await reopenedStore.ListVersionsAsync(note.NoteId));
                    var notesList = Assert.IsType<ListBox>(
                        window.FindName("NotesList"));
                    Assert.Equal(
                        note.NoteId,
                        Assert.IsType<NativeNoteListRow>(
                            notesList.Items[0]).Note.NoteId);
                    Assert.Equal(
                        other.NoteId,
                        Assert.IsType<NativeNoteListRow>(
                            notesList.Items[1]).Note.NoteId);
                }
                finally
                {
                    CloseWindow(window);
                }
            });
        }
        finally
        {
            appServices.SetValue(null, previousReopened);
        }
    }

    [Fact]
    public async Task InterruptedRecordingPickerKeepsUniqueLabelsAndRefreshesSelectedHint()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("中断录音选择标签唯一");
        var recordings = Path.Combine(_root, "recordings");
        var recordingA = Guid.NewGuid();
        var aWav = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            recordings,
            "unique-labels-a.wav",
            RecordingRecoveryTestArtifacts.PcmSamples(200));
        RecordingRecoveryTestArtifacts.WriteManifest(
            aWav,
            note.NoteId,
            recordingA,
            recordingNumber: 1);
        var heldPath = aWav + ".held";
        File.Move(aWav, heldPath);

        var captures = new WindowCaptureFactory();
        var recording = new WindowsRecordingService(store, captures, recordings);
        Assert.Equal(
            1,
            (await recording.RecoverInterruptedRecordingsAsync()).CorruptedCount);
        var markerA = Assert.Single(
            (await store.LoadAsync(note.NoteId)).EffectiveInterruptedRecordings);
        Assert.Equal(recordingA, markerA.RecordingId);
        Assert.Equal(1, markerA.RecordingNumber);
        Assert.Empty((await store.LoadAsync(note.NoteId)).Materials);

        await recording.StartAsync(note.NoteId);
        var recordingB = Assert.IsType<Guid>(recording.CurrentState.RecordingId);
        var numberB = recording.CurrentState.SegmentNumber;
        Assert.NotEqual(recordingA, recordingB);
        captures.Last!.Emit(RecordingRecoveryTestArtifacts.PcmSamples(120));
        Assert.NotNull(await recording.StopAsync());
        await store.UpsertInterruptedRecordingAsync(
            note.NoteId,
            new LocalNoteInterruptedRecording(
                recordingB,
                numberB,
                2,
                DateTimeOffset.UtcNow,
                "测试：B 随后中断。"));

        var cloud = new CloudNoteMaterialService(
            new ApiClient(() => new ThrowingHandler()),
            store,
            () => null);
        await using var provider = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(recording)
            .AddSingleton(cloud)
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
                    var picker = Assert.IsType<ComboBox>(
                        window.FindName("InterruptedRecordingPicker"));
                    var statusText = Assert.IsType<TextBlock>(
                        window.FindName("RecordingStatusText"));
                    Assert.Equal(Visibility.Visible, picker.Visibility);
                    Assert.Equal(2, picker.Items.Count);
                    var options = picker.Items
                        .Cast<NativeNotesWindow.InterruptedRecordingOption>()
                        .ToArray();
                    Assert.Equal(
                        2,
                        options
                            .Select(option => option.DisplayLabel)
                            .Distinct(StringComparer.Ordinal)
                            .Count());
                    var indexA = Array.FindIndex(
                        options,
                        option => option.RecordingId == recordingA);
                    var indexB = Array.FindIndex(
                        options,
                        option => option.RecordingId == recordingB);
                    Assert.True(indexA >= 0);
                    Assert.True(indexB >= 0);
                    Assert.Contains("录音 1", statusText.Text, StringComparison.Ordinal);

                    picker.SelectedIndex = indexB;
                    Assert.Contains(
                        $"录音 {numberB}",
                        statusText.Text,
                        StringComparison.Ordinal);
                    picker.SelectedIndex = indexA;
                    Assert.Contains("录音 1", statusText.Text, StringComparison.Ordinal);
                }
                finally
                {
                    CloseWindow(window);
                }
            });
        }
        finally
        {
            appServices.SetValue(null, previous);
        }
    }

    [Fact]
    public async Task TwoInterruptedRecordingsContinueIndependentlyFromWindow()
    {
        var store = new LocalNoteStore(Path.Combine(_root, "notes"));
        var note = await store.CreateAsync("两条中断录音分别继续");
        var recordingA = Guid.NewGuid();
        var recordingB = Guid.NewGuid();
        var recordings = Path.Combine(_root, "recordings");
        var a1Pcm = RecordingRecoveryTestArtifacts.PcmSamples(200);
        var a2Pcm = RecordingRecoveryTestArtifacts.PcmSamples(100);
        var b1Pcm = RecordingRecoveryTestArtifacts.PcmSamples(300);
        var b2Pcm = RecordingRecoveryTestArtifacts.PcmSamples(120);
        var a1 = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            recordings,
            "multi-a-01.wav",
            a1Pcm);
        RecordingRecoveryTestArtifacts.WriteManifest(
            a1,
            note.NoteId,
            recordingA,
            recordingNumber: 1);
        var b1 = RecordingRecoveryTestArtifacts.WriteUnsealedWave(
            recordings,
            "multi-b-01.wav",
            b1Pcm);
        RecordingRecoveryTestArtifacts.WriteManifest(
            b1,
            note.NoteId,
            recordingB,
            recordingNumber: 2);

        var captures = new WindowCaptureFactory();
        var recording = new WindowsRecordingService(store, captures, recordings);
        Assert.Equal(
            2,
            (await recording.RecoverInterruptedRecordingsAsync()).RecoveredCount);
        var recovered = await store.LoadAsync(note.NoteId);
        Assert.Equal(2, recovered.EffectiveInterruptedRecordings.Count);
        var cloud = new CloudNoteMaterialService(
            new ApiClient(() => new ThrowingHandler()),
            store,
            () => null);
        await using var provider = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(recording)
            .AddSingleton(cloud)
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
                    var picker = Assert.IsType<ComboBox>(
                        window.FindName("InterruptedRecordingPicker"));
                    var continueButton = Assert.IsType<Button>(
                        window.FindName("ContinueRecordingButton"));
                    var recordButton = Assert.IsType<Button>(
                        window.FindName("RecordButton"));
                    Assert.Equal(Visibility.Visible, picker.Visibility);
                    Assert.Equal(2, picker.Items.Count);

                    picker.SelectedIndex = 0;
                    continueButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForWindowAsync(
                        window,
                        () => recording.IsRecording
                            && recording.CurrentState.RecordingId == recordingA,
                        "窗口应能继续录音 A");
                    Assert.Equal(1, recording.CurrentState.SegmentNumber);
                    captures.Last!.Emit(a2Pcm);
                    recordButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var statusText = Assert.IsType<TextBlock>(
                        window.FindName("RecordingStatusText"));
                    await WaitForWindowAsync(
                        window,
                        () => !recording.IsRecording
                            && recording.CurrentState.Phase
                                == WindowsRecordingPhase.Completed
                            && statusText.Text.Contains(
                                "录音 2",
                                StringComparison.Ordinal),
                        "保存 A 后应保留 B 的续录入口");

                    var afterA = await store.LoadAsync(note.NoteId);
                    var aMaterials = afterA.Materials
                        .Where(material => material.RecordingId == recordingA)
                        .OrderBy(material => material.RecordingSegment)
                        .ToArray();
                    Assert.Equal(
                        [1, 2],
                        aMaterials.Select(
                            material => material.RecordingSegment.GetValueOrDefault()));
                    var bMarker = Assert.Single(afterA.EffectiveInterruptedRecordings);
                    Assert.Equal(recordingB, bMarker.RecordingId);
                    Assert.Equal(2, bMarker.RecordingNumber);
                    Assert.Contains(
                        "录音 2",
                        statusText.Text,
                        StringComparison.Ordinal);

                    continueButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForWindowAsync(
                        window,
                        () => recording.IsRecording
                            && recording.CurrentState.RecordingId == recordingB,
                        "保存 A 后窗口仍应能继续录音 B");
                    Assert.Equal(2, recording.CurrentState.SegmentNumber);
                    captures.Last!.Emit(b2Pcm);
                    recordButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitForWindowAsync(
                        window,
                        () => !recording.IsRecording
                            && recording.CurrentState.Phase
                                == WindowsRecordingPhase.Completed,
                        "保存 B 后两条录音都应完成");

                    var final = await store.LoadAsync(note.NoteId);
                    Assert.Empty(final.EffectiveInterruptedRecordings);
                    var finalA = final.Materials
                        .Where(material => material.RecordingId == recordingA)
                        .OrderBy(material => material.RecordingSegment)
                        .ToArray();
                    var finalB = final.Materials
                        .Where(material => material.RecordingId == recordingB)
                        .OrderBy(material => material.RecordingSegment)
                        .ToArray();
                    Assert.Equal([1, 2], finalA.Select(
                        material => material.RecordingSegment.GetValueOrDefault()));
                    Assert.Equal([1, 2], finalB.Select(
                        material => material.RecordingSegment.GetValueOrDefault()));
                    await RecordingRecoveryTestArtifacts.AssertMaterialBytesAsync(
                        store,
                        note.NoteId,
                        finalA[0],
                        a1Pcm);
                    await RecordingRecoveryTestArtifacts.AssertMaterialBytesAsync(
                        store,
                        note.NoteId,
                        finalA[1],
                        a2Pcm);
                    await RecordingRecoveryTestArtifacts.AssertMaterialBytesAsync(
                        store,
                        note.NoteId,
                        finalB[0],
                        b1Pcm);
                    await RecordingRecoveryTestArtifacts.AssertMaterialBytesAsync(
                        store,
                        note.NoteId,
                        finalB[1],
                        b2Pcm);
                }
                finally
                {
                    CloseWindow(window);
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

    private static bool IsRecordingMaterial(LocalNoteMaterial material)
        => material.Kind is LocalNoteMaterialKind.Recording
            or LocalNoteMaterialKind.RecordingSegment;

    private static void CloseWindow(NativeNotesWindow window)
    {
        typeof(NativeNotesWindow)
            .GetField(
                "_allowClose",
                BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(window, true);
        window.Close();
    }

    private sealed class WindowCaptureFactory : IAudioCaptureBackendFactory
    {
        public WindowCapture? Last { get; private set; }

        public IAudioCaptureBackend Create(
            int sampleRate,
            short channels,
            short bitsPerSample)
        {
            Last = new WindowCapture();
            return Last;
        }
    }

    private sealed class WindowCapture : IAudioCaptureBackend
    {
        public event Action<byte[]>? DataAvailable;

        public void Start()
        {
        }

        public void Stop()
        {
        }

        public void Dispose()
        {
        }

        public void Emit(byte[] pcm) => DataAvailable?.Invoke(pcm);
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => throw new InvalidOperationException("本用例不访问网络。");
    }
}
