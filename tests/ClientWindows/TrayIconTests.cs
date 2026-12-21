using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Pim.Client.App;
using Pim.Client.App.Services;
using Pim.Client.App.Tests;
using Pim.Client.Core.Models;
using Pim.Client.Core.Services;
using Pim.Client.Core.Services.Notes;
using Xunit;
using DrawingColor = System.Drawing.Color;
using Forms = System.Windows.Forms;
using Wpf = System.Windows;

namespace Pim.UnitTests.ClientWindows;

public class TrayIconTests
{
    [Fact]
    public void TrayMenu_ContainsAboutAndCheckUpdate()
    {
        var menu = TrayIcon.BuildMenu(version: "2026.08.212");
        Assert.Contains(menu.Items, i => i.Text == "关于" || i.Text.StartsWith("关于") || i.Text.Contains("关于"));
        Assert.Contains(menu.Items, i => i.Text == "检查更新");
    }

    [Fact]
    public void TrayMenu_AboutContainsVersion()
    {
        var menu = TrayIcon.BuildMenu(version: "2026.08.212");
        var about = menu.Items.First(i => i.Text.Contains("关于"));
        Assert.Contains("2026.08.212", about.Text);
    }

    [Fact]
    public void TrayMenu_FallbackVersion_WhenNull()
    {
        var menu = TrayIcon.BuildMenu(version: null);
        Assert.NotEmpty(menu.Items);
        Assert.Contains(menu.Items, i => i.Text.Contains("关于"));
    }

    [Theory]
    [InlineData(WindowsRecordingPhase.Recording, true, 2, "00:01:05", "录音中 · 录音 2 · 00:01:05")]
    [InlineData(WindowsRecordingPhase.Suspended, true, 3, "00:00:09", "录音已暂停 · 录音 3 · 00:00:09")]
    [InlineData(WindowsRecordingPhase.Resumed, true, 2, "00:01:05", "录音中（已自动续接） · 录音 2 · 00:01:05")]
    [InlineData(WindowsRecordingPhase.Interrupted, true, 1, "00:00:09", "录音已中断 · 录音 1 · 00:00:09")]
    [InlineData(WindowsRecordingPhase.Stopping, true, 2, "00:01:05", "正在保存录音 · 录音 2 · 00:01:05")]
    [InlineData(WindowsRecordingPhase.StopFailed, true, 2, "00:01:05", "录音已停止，待重试保存 · 录音 2 · 00:01:05")]
    [InlineData(WindowsRecordingPhase.Completed, false, 4, "00:01:05", "录音已结束 · 录音 4 · 00:01:05")]
    [InlineData(WindowsRecordingPhase.Idle, false, 0, "00:00:00", "录音：未开始")]
    public void RecordingStatus_ShowsRecordingPhaseAndSessionNumber(
        WindowsRecordingPhase phase,
        bool isRecording,
        int segment,
        string elapsed,
        string expected)
    {
        var time = TimeSpan.Parse(elapsed);
        var state = new WindowsRecordingState(
            isRecording,
            Guid.NewGuid(),
            isRecording ? Guid.NewGuid() : null,
            segment,
            time,
            0.25,
            null,
            phase);

        Assert.Equal(expected, TrayIcon.RecordTrayStatus(state));
    }

    [Fact]
    public void RecordingStatus_DoesNotExposeNoteTitleIdsOrPaths()
    {
        var noteId = Guid.NewGuid();
        var recordingId = Guid.NewGuid();
        var state = new WindowsRecordingState(
            true,
            noteId,
            recordingId,
            2,
            TimeSpan.FromMinutes(1),
            0.25,
            null,
            WindowsRecordingPhase.Resumed,
            "已自动续接");

        var text = TrayIcon.RecordTrayStatus(state);

        Assert.DoesNotContain("私有标题", text, StringComparison.Ordinal);
        Assert.DoesNotContain(noteId.ToString("N"), text, StringComparison.Ordinal);
        Assert.DoesNotContain(recordingId.ToString("N"), text, StringComparison.Ordinal);
        Assert.DoesNotContain("/", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\\", text, StringComparison.Ordinal);
    }

    [Fact]
    public void RecordingStateCoversMenuActionsForEveryPhase()
    {
        using var tray = new TrayIcon();
        using var menu = new System.Windows.Forms.ContextMenuStrip();
        tray.BuildContextMenu(menu);
        var returnToRecording = menu.Items
            .OfType<System.Windows.Forms.ToolStripMenuItem>()
            .Single(item => item.Text == "返回正在录音的笔记");
        var stop = menu.Items
            .OfType<System.Windows.Forms.ToolStripMenuItem>()
            .Single(item => item.Text == "停止并保存本次录音");
        var pause = menu.Items
            .OfType<System.Windows.Forms.ToolStripMenuItem>()
            .Single(item => item.Text == "暂停笔记录音");
        var resume = menu.Items
            .OfType<System.Windows.Forms.ToolStripMenuItem>()
            .Single(item => item.Text == "继续笔记录音");
        var storage = menu.Items
            .OfType<System.Windows.Forms.ToolStripMenuItem>()
            .Single(item => item.Text == "管理存储");
        Assert.Equal(DrawingColor.FromArgb(0x94, 0xA3, 0xB8), pause.ForeColor);
        Assert.Equal(DrawingColor.FromArgb(0x94, 0xA3, 0xB8), resume.ForeColor);

        tray.ApplyRecordingState(new WindowsRecordingState(
            true,
            Guid.NewGuid(),
            Guid.NewGuid(),
            2,
            TimeSpan.FromSeconds(12),
            0.25,
            null,
            WindowsRecordingPhase.Recording));

        Assert.True(returnToRecording.Enabled);
        Assert.True(pause.Enabled);
        Assert.False(resume.Enabled);
        Assert.True(stop.Enabled);
        Assert.Equal(DrawingColor.FromArgb(0x0F, 0x17, 0x2A), pause.ForeColor);
        Assert.Equal(DrawingColor.FromArgb(0x94, 0xA3, 0xB8), resume.ForeColor);

        tray.ApplyRecordingState(new WindowsRecordingState(
            true,
            Guid.NewGuid(),
            Guid.NewGuid(),
            2,
            TimeSpan.FromSeconds(12),
            0.25,
            null,
            WindowsRecordingPhase.Suspended));

        Assert.True(returnToRecording.Enabled);
        Assert.False(pause.Enabled);
        Assert.True(resume.Enabled);
        Assert.True(stop.Enabled);
        Assert.Equal(DrawingColor.FromArgb(0x94, 0xA3, 0xB8), pause.ForeColor);
        Assert.Equal(DrawingColor.FromArgb(0x0F, 0x17, 0x2A), resume.ForeColor);

        tray.ApplyRecordingState(new WindowsRecordingState(
            true,
            Guid.NewGuid(),
            Guid.NewGuid(),
            2,
            TimeSpan.FromSeconds(12),
            0.25,
            null,
            WindowsRecordingPhase.Resumed));

        Assert.True(returnToRecording.Enabled);
        Assert.True(pause.Enabled);
        Assert.False(resume.Enabled);
        Assert.True(stop.Enabled);

        tray.ApplyRecordingState(new WindowsRecordingState(
            true,
            Guid.NewGuid(),
            Guid.NewGuid(),
            2,
            TimeSpan.FromSeconds(12),
            0.25,
            null,
            WindowsRecordingPhase.Interrupted));

        Assert.True(returnToRecording.Enabled);
        Assert.False(pause.Enabled);
        Assert.True(resume.Enabled);
        Assert.True(stop.Enabled);

        tray.ApplyRecordingState(new WindowsRecordingState(
            true,
            Guid.NewGuid(),
            Guid.NewGuid(),
            2,
            TimeSpan.FromSeconds(12),
            0.25,
            null,
            WindowsRecordingPhase.Stopping));

        Assert.True(returnToRecording.Enabled);
        Assert.False(pause.Enabled);
        Assert.False(resume.Enabled);
        Assert.False(stop.Enabled);
        Assert.Equal("停止并保存本次录音", stop.Text);

        tray.ApplyRecordingState(new WindowsRecordingState(
            true,
            Guid.NewGuid(),
            Guid.NewGuid(),
            2,
            TimeSpan.FromSeconds(12),
            0.25,
            "磁盘空间不足，请管理存储。",
            WindowsRecordingPhase.Interrupted));

        Assert.True(storage.Enabled);
        Assert.Equal(DrawingColor.FromArgb(0x0F, 0x17, 0x2A), storage.ForeColor);

        tray.ApplyRecordingState(new WindowsRecordingState(
            false,
            null,
            null,
            2,
            TimeSpan.FromSeconds(12),
            0,
            null,
            WindowsRecordingPhase.Completed));

        Assert.False(storage.Enabled);
        Assert.Equal(DrawingColor.FromArgb(0x94, 0xA3, 0xB8), storage.ForeColor);

        tray.ApplyRecordingState(new WindowsRecordingState(
            true,
            Guid.NewGuid(),
            Guid.NewGuid(),
            2,
            TimeSpan.FromSeconds(12),
            0.25,
            "录音已停止，但未能写入本机笔记库；已保留原始 WAV，可重试保存。",
            WindowsRecordingPhase.StopFailed));

        Assert.True(returnToRecording.Enabled);
        Assert.False(pause.Enabled);
        Assert.False(resume.Enabled);
        Assert.True(stop.Enabled);
        Assert.Equal("重试保存本次录音", stop.Text);

        tray.ApplyRecordingState(new WindowsRecordingState(
            false,
            null,
            null,
            2,
            TimeSpan.FromSeconds(12),
            0,
            null,
            WindowsRecordingPhase.Completed));

        Assert.False(returnToRecording.Enabled);
        Assert.False(pause.Enabled);
        Assert.False(resume.Enabled);
        Assert.False(stop.Enabled);
        Assert.Equal("停止并保存本次录音", stop.Text);
    }

    [Fact]
    public void TrayMenuContainsRecordingStatusAndPauseContinueStopCommands()
    {
        using var tray = new TrayIcon();
        using var menu = new System.Windows.Forms.ContextMenuStrip();
        tray.BuildContextMenu(menu);

        var texts = menu.Items
            .OfType<System.Windows.Forms.ToolStripMenuItem>()
            .Select(item => item.Text)
            .ToArray();

        Assert.Contains("录音：未开始", texts);
        Assert.Contains("新建笔记", texts);
        Assert.Contains("返回正在录音的笔记", texts);
        Assert.Contains("暂停笔记录音", texts);
        Assert.Contains("继续笔记录音", texts);
        Assert.Contains("停止并保存本次录音", texts);
    }
}

[Collection(WpfApplicationCollection.Name)]
public sealed class TrayHealthMenuTests(WpfApplicationFixture wpf)
{
    private static readonly TrayHealthSnapshot Healthy = new(
        Authenticated: true,
        TrackerRunning: true,
        BrowserConnected: true,
        PendingUploadCount: 0,
        KeyStatsState: "Available",
        KeyStatsSkipReason: null,
        HasUploadIssue: false,
        HeartbeatFailed: false);

    [Fact]
    public void ReopeningMenuReflectsCurrentHealthAndKeepsTheSameCommands()
    {
        wpf.Run(() =>
        {
            var current = Healthy;
            using var tray = new TrayIcon();
            using var menu = new Forms.ContextMenuStrip();
            tray.BuildContextMenu(menu, () => current);
            var commands = menu.Items.Cast<Forms.ToolStripItem>().ToArray();
            var status = Assert.Single(commands, item => item.Text == "打开状态中心");
            var others = commands.Where(item => item != status).Select(item => item.Text).ToArray();

            void Expect(TrayHealthSnapshot snapshot, string label)
            {
                current = snapshot;
                menu.Show(System.Drawing.Point.Empty);
                try
                {
                    Assert.Equal($"打开状态中心（{label}）", status.Text);
                    Assert.True(status.Enabled);
                    Assert.Equal(commands, menu.Items.Cast<Forms.ToolStripItem>().ToArray());
                    Assert.Equal(others, commands.Where(item => item != status).Select(item => item.Text).ToArray());
                }
                finally
                {
                    menu.Close();
                }
            }

            Expect(Healthy, "正常");
            Expect(Healthy with { Authenticated = false }, "异常");
            Expect(Healthy with { TrackerRunning = false, KeyStatsState = "Unavailable" }, "异常");
            Expect(Healthy, "正常");

            foreach (var degraded in new[]
            {
                Healthy with { TrackerRunning = false },
                Healthy with { BrowserConnected = false },
                Healthy with { KeyStatsState = null },
                Healthy with { KeyStatsState = "Unavailable" },
                Healthy with { KeyStatsSkipReason = "stale-zero" },
                Healthy with { PendingUploadCount = 1 },
                Healthy with { HasUploadIssue = true },
                Healthy with { HeartbeatFailed = true },
            })
            {
                Expect(degraded, "需注意");
                Expect(Healthy, "正常");
            }
        });
    }

    [Fact]
    public void SnapshotFailureDoesNotKeepStaleHealthOrPreventRecovery()
    {
        wpf.Run(() =>
        {
            using var tray = new TrayIcon();
            using var menu = new Forms.ContextMenuStrip();
            var fail = false;
            tray.BuildContextMenu(menu, () => fail ? throw new InvalidOperationException() : Healthy);
            var status = Assert.Single(menu.Items.OfType<Forms.ToolStripMenuItem>(),
                item => item.Text == "打开状态中心");
            foreach (var unavailable in new[] { false, true, false })
            {
                fail = unavailable;
                menu.Show(System.Drawing.Point.Empty);
                Assert.Equal(unavailable ? "打开状态中心（异常）" : "打开状态中心（正常）", status.Text);
                Assert.True(status.Enabled);
                menu.Close();
            }
        });
    }
}

[Collection(WpfApplicationCollection.Name)]
public sealed class TrayWorkbenchLifecycleTests(WpfApplicationFixture wpf, Xunit.Abstractions.ITestOutputHelper output)
{
    [Theory]
    [InlineData("minimize")]
    [InlineData("close-to-tray")]
    [InlineData("cancel-exit")]
    public Task TrayRecallKeepsWorkbenchAndPendingTaskInput(string action) =>
        wpf.RunAsync(async () =>
        {
            var root = Directory.CreateTempSubdirectory("pim-m04-");
            var api = new ApiClient(() => new NoNetworkHandler());
            using var provider = new ServiceCollection()
                .AddSingleton(api)
                .AddSingleton(new AuthService(api, Path.Combine(root.FullName, "token.json")))
                .AddSingleton(new FileTransferQueueStore(
                    Path.Combine(root.FullName, "file-transfers.bin"),
                    new TestTokenProtector()))
                .AddSingleton(new CalendarTaskService(api))
                .BuildServiceProvider();
            var property = typeof(App).GetProperty(nameof(App.Services))!;
            var previous = property.GetValue(null);
            property.SetValue(null, provider);
            using var tray = new TrayIcon();
            try
            {
                tray.Show();
                var icon = (Forms.NotifyIcon)typeof(TrayIcon).GetField("_notifyIcon",
                    BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(tray)!;
                var menu = icon.ContextMenuStrip!;
                menu.Items.OfType<Forms.ToolStripMenuItem>().Single(item => item.Text == "原生工作台").PerformClick();
                var workbench = Assert.Single(Wpf.Application.Current.Windows.OfType<NativeWorkbenchWindow>());
                workbench.PlannerButton.RaiseEvent(new RoutedEventArgs(Wpf.Controls.Button.ClickEvent));
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var planner = Assert.Single(workbench.OwnedWindows.OfType<NativePlannerWindow>());
                planner.PlannerTabs.SelectedIndex = 1;
                planner.UpdateLayout();
                var input = planner.TaskTitleBox;
                input.Focus();
                input.SelectedText = "事项13 未提交任务";
                input.Select(5, 3);
                var workbenchHandle = new WindowInteropHelper(workbench).Handle;
                var plannerHandle = new WindowInteropHelper(planner).Handle;
                Assert.NotEqual(IntPtr.Zero, workbenchHandle);
                GetWindowThreadProcessId(workbenchHandle, out var pid);
                Assert.Equal((uint)Environment.ProcessId, pid);
                output.WriteLine($"before: action={action}, pid={pid}, workbench={workbenchHandle}, planner={plannerHandle}, page=任务, input={input.Text}");
                switch (action)
                {
                    case "minimize":
                        SystemCommands.MinimizeWindow(workbench);
                        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                        Assert.True(IsIconic(workbenchHandle));
                        Assert.True(IsWindowVisible(workbenchHandle));
                        Assert.True(workbench.ShowInTaskbar);
                        break;
                    case "close-to-tray":
                        SystemCommands.CloseWindow(workbench);
                        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                        Assert.False(IsWindowVisible(workbenchHandle));
                        Assert.False(IsWindowVisible(plannerHandle));
                        Assert.True(IsWindow(workbenchHandle), "Main X destroyed the workspace HWND instead of hiding it.");
                        Assert.True(IsWindow(plannerHandle), "Main X destroyed the task page HWND and its unsaved input.");
                        break;
                    case "cancel-exit":
                        var threadId = GetWindowThreadProcessId(workbenchHandle, out _);
                        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        using (var timer = new Forms.Timer { Interval = 50 })
                        {
                            timer.Tick += (_, _) => EnumThreadWindows(threadId, (dialog, _) =>
                            {
                                var no = GetDlgItem(dialog, 7);
                                if (no == IntPtr.Zero || GetDlgItem(dialog, 6) == IntPtr.Zero)
                                    return true;
                                if (!PostMessage(dialog, 0x0111, 7, no))
                                    return true;
                                answered.TrySetResult();
                                return false;
                            }, IntPtr.Zero);
                            timer.Start();
                            menu.Items.OfType<Forms.ToolStripMenuItem>().Single(item => item.Text == "退出").PerformClick();
                            Assert.True(answered.Task.IsCompletedSuccessfully, "No exit confirmation received the No response.");
                        }
                        Assert.True(IsWindowVisible(workbenchHandle));
                        Assert.True(IsWindowVisible(plannerHandle));
                        break;
                }

                Assert.True(icon.Visible);
                typeof(Forms.NotifyIcon).GetMethod("OnDoubleClick", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(icon, [new Forms.MouseEventArgs(Forms.MouseButtons.Left, 2, 0, 0, 0)]);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.Same(workbench, Assert.Single(Wpf.Application.Current.Windows.OfType<NativeWorkbenchWindow>()));
                Assert.Same(planner, Assert.Single(workbench.OwnedWindows.OfType<NativePlannerWindow>()));
                Assert.Equal(workbenchHandle, new WindowInteropHelper(workbench).Handle);
                Assert.Equal(plannerHandle, new WindowInteropHelper(planner).Handle);
                GetWindowThreadProcessId(plannerHandle, out var recalledPid);
                Assert.Equal(pid, recalledPid);
                Assert.True(IsWindowVisible(workbenchHandle));
                Assert.False(IsIconic(workbenchHandle));
                Assert.True(IsWindowVisible(plannerHandle));
                Assert.Equal(1, planner.PlannerTabs.SelectedIndex);
                Assert.Equal("事项13 未提交任务", input.Text);
                Assert.Equal("未提交", input.SelectedText);
                output.WriteLine($"recalled: pid={recalledPid}, workbench={workbenchHandle}, planner={plannerHandle}, task tab={planner.PlannerTabs.SelectedIndex}, input={input.Text}, selection={input.SelectedText}");
            }
            finally
            {
                foreach (var window in Wpf.Application.Current.Windows.OfType<NativeWorkbenchWindow>().ToArray())
                    window.Close();
                property.SetValue(null, previous);
                root.Delete(true);
            }
        });

    private sealed class TestTokenProtector : ITokenProtector
    {
        public bool CanProtect => true;
        public bool ShouldMigratePlaintext => false;

        public byte[] Protect(byte[] plaintext) => plaintext.ToArray();

        public byte[] Unprotect(byte[] payload) => payload.ToArray();
    }

    private sealed class NoNetworkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new InvalidOperationException("Anonymous M04 window should not send a request.");
    }

    private delegate bool VisitWindow(IntPtr window, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool EnumThreadWindows(uint threadId, VisitWindow visit, IntPtr parameter);
    [DllImport("user32.dll")] private static extern IntPtr GetDlgItem(IntPtr window, int id);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr window, uint message, nint command, IntPtr data);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
}

[Collection(WpfApplicationCollection.Name)]
public sealed class TrayExitConfirmationTests(
    WpfApplicationFixture wpf,
    Xunit.Abstractions.ITestOutputHelper output)
{
    [Fact]
    public async Task FailedExitConfirmationCannotEndANewRecording()
    {
        var root = Directory.CreateTempSubdirectory("pim-m04-confirmation-");
        var store = new LocalNoteStore(Path.Combine(root.FullName, "notes"));
        var note = await store.CreateAsync("M04 确认交错");
        var captures = new ExitCaptureFactory();
        var recording = new WindowsRecordingService(
            store,
            captures,
            Path.Combine(root.FullName, "recordings"),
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
                Path.Combine(root.FullName, "tracker-state.json")));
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
        var previousServices = SwapServices(provider);
        try
        {
            tracker.UseExitOutbox(Path.Combine(root.FullName, "outbox"), () => null);

            await wpf.RunAsync(async () =>
            {
                var dispatcher = Wpf.Application.Current.Dispatcher;
                var app = CreateExitApp(dispatcher);
                // Fail a stage that runs after the recording seal without
                // touching process-wide hook seams shared with other tests.
                typeof(App).GetField(
                    "_heartbeatTask",
                    BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(
                    app,
                    Task.FromException(new IOException("合成的守护程序心跳失败。")));
                var applicationField = typeof(Wpf.Application).GetField(
                    "_appInstance",
                    BindingFlags.Static | BindingFlags.NonPublic)!;
                var previousApplication = applicationField.GetValue(null);
                var window = new NativeNotesWindow();
                using var tray = new TrayIcon();
                using var responder = new TrayDialogResponder(true, false, true);
                try
                {
                    window.Show();
                    Assert.True(await window.OpenNoteForTestAsync(note.NoteId));
                    RegisterExitWindow(app, window);
                    applicationField.SetValue(null, app);
                    tray.Show();
                    var icon = (Forms.NotifyIcon)typeof(TrayIcon)
                        .GetField("_notifyIcon", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .GetValue(tray)!;
                    var menu = icon.ContextMenuStrip!;
                    var titleBox = Assert.IsType<System.Windows.Controls.TextBox>(
                        window.FindName("TitleBox"));
                    var title = "M04 A/B 未提交";
                    titleBox.Text = title;

                    await window.ToggleRecordingAsync();
                    Assert.True(recording.IsRecording);
                    captures.Last.Emit(PcmSamples(3_200));
                    var firstRecordingId = recording.CurrentState.RecordingId!.Value;

                    ClickExit(menu);
                    await WaitUntilAsync(
                        () => responder.ConfirmationCount == 1
                            && responder.WarningCount >= 1
                            && !ExitInProgress(tray),
                        "首次退出应完成确认、录音封口并停在后续失败步骤。",
                        TimeSpan.FromSeconds(30),
                        () => responder.Describe()
                            + $"; recording={recording.CurrentState.Phase}"
                            + $"; exit={ExitInProgress(tray)}");
                    var afterFirst = await store.LoadAsync(note.NoteId);
                    Assert.Single(
                        afterFirst.Materials,
                        material => material.RecordingId == firstRecordingId);
                    Assert.True(window.IsVisible);
                    Assert.True(window.IsEnabled);
                    Assert.Equal(title, titleBox.Text);

                    await window.ToggleRecordingAsync();
                    Assert.True(recording.IsRecording);
                    captures.Last.Emit(PcmSamples(1_600));
                    var secondRecordingId = recording.CurrentState.RecordingId!.Value;
                    Assert.NotEqual(firstRecordingId, secondRecordingId);

                    ClickExit(menu);
                    await WaitUntilAsync(
                        () => responder.ConfirmationCount >= 2
                            || responder.WarningCount >= 2,
                        "第二次托盘退出必须有结果，不能没有确认也没有失败。",
                        TimeSpan.FromSeconds(30),
                        () => responder.Describe()
                            + $"; recording={recording.CurrentState.Phase}");
                    await WaitUntilAsync(
                        () => !ExitInProgress(tray),
                        "第二次托盘退出已经结束。",
                        TimeSpan.FromSeconds(30),
                        () => responder.Describe()
                            + $"; recording={recording.CurrentState.Phase}");
                    output.WriteLine(
                        $"A={firstRecordingId:N} B={secondRecordingId:N} "
                        + $"confirmations={responder.ConfirmationCount} "
                        + $"warnings={responder.WarningCount} "
                        + $"recording={recording.CurrentState.Phase}");

                    Assert.True(
                        responder.ConfirmationCount >= 2,
                        "录音 A 的失败退出确认被复用，录音 B 未取得新的明确确认："
                        + $"confirmations={responder.ConfirmationCount}; "
                        + $"warnings={responder.WarningCount}; "
                        + $"recording={recording.CurrentState.Phase}");
                    Assert.Equal(1, responder.NoCount);
                    Assert.True(
                        recording.IsRecording,
                        "用户取消录音 B 的新确认后，B 必须继续录制。");
                    Assert.Equal(
                        secondRecordingId,
                        recording.CurrentState.RecordingId!.Value);
                    Assert.Equal(title, titleBox.Text);
                    Assert.True(window.IsVisible);
                    var afterSecond = await store.LoadAsync(note.NoteId);
                    Assert.Single(
                        afterSecond.Materials,
                        material => material.RecordingId == firstRecordingId);
                    Assert.DoesNotContain(
                        afterSecond.Materials,
                        material => material.RecordingId == secondRecordingId);

                    ClickExit(menu);
                    await WaitUntilAsync(
                        () => responder.ConfirmationCount >= 3
                            && responder.WarningCount >= 2
                            && !ExitInProgress(tray),
                        "第三次托盘退出应在针对录音 B 的新确认后处理 B。",
                        TimeSpan.FromSeconds(30),
                        () => responder.Describe()
                            + $"; recording={recording.CurrentState.Phase}"
                            + $"; exit={ExitInProgress(tray)}");
                    Assert.Equal(3, responder.ConfirmationCount);
                    Assert.Equal(1, responder.NoCount);
                    Assert.False(
                        recording.IsRecording,
                        "用户确认处理录音 B 后，B 应已封口。");
                    var afterThird = await store.LoadAsync(note.NoteId);
                    Assert.Single(
                        afterThird.Materials,
                        material => material.RecordingId == firstRecordingId);
                    Assert.Single(
                        afterThird.Materials,
                        material => material.RecordingId == secondRecordingId);
                    Assert.Equal(title, titleBox.Text);
                    Assert.True(window.IsVisible);
                }
                finally
                {
                    applicationField.SetValue(null, previousApplication);
                    try
                    {
                        typeof(NativeNotesWindow)
                            .GetField("_allowClose", BindingFlags.Instance | BindingFlags.NonPublic)!
                            .SetValue(window, true);
                        window.Close();
                    }
                    catch
                    {
                    }
                }
            });
        }
        finally
        {
            SwapServices(previousServices);
            try
            {
                root.Delete(recursive: true);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task StartingRecordingCannotReuseAnEarlierExitConfirmation()
    {
        var root = Directory.CreateTempSubdirectory("pim-m04-starting-confirmation-");
        var store = new LocalNoteStore(Path.Combine(root.FullName, "notes"));
        var note = await store.CreateAsync("M04 启动中确认交错");
        var captures = new ExitCaptureFactory();
        var recording = new WindowsRecordingService(
            store,
            captures,
            Path.Combine(root.FullName, "recordings"),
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
                Path.Combine(root.FullName, "tracker-state.json")));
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
        var previousServices = SwapServices(provider);
        var startEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseStart = new ManualResetEventSlim(false);
        var previousCreationFault = recording.RecordingWriterCreationFault;
        var storeGate = (SemaphoreSlim)typeof(LocalNoteStore)
            .GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(store)!;
        var gateHeld = false;
        Task? secondStart = null;
        try
        {
            tracker.UseExitOutbox(Path.Combine(root.FullName, "outbox"), () => null);

            await wpf.RunAsync(async () =>
            {
                var dispatcher = Wpf.Application.Current.Dispatcher;
                var app = CreateExitApp(dispatcher);
                typeof(App).GetField(
                    "_heartbeatTask",
                    BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(
                    app,
                    Task.FromException(new IOException("合成的守护程序心跳失败。")));
                var applicationField = typeof(Wpf.Application).GetField(
                    "_appInstance",
                    BindingFlags.Static | BindingFlags.NonPublic)!;
                var previousApplication = applicationField.GetValue(null);
                var window = new NativeNotesWindow();
                using var tray = new TrayIcon();
                using var responder = new TrayDialogResponder(true, false, true);
                try
                {
                    window.Show();
                    Assert.True(await window.OpenNoteForTestAsync(note.NoteId));
                    RegisterExitWindow(app, window);
                    applicationField.SetValue(null, app);
                    tray.Show();
                    var icon = (Forms.NotifyIcon)typeof(TrayIcon)
                        .GetField("_notifyIcon", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .GetValue(tray)!;
                    var menu = icon.ContextMenuStrip!;
                    var titleBox = Assert.IsType<System.Windows.Controls.TextBox>(
                        window.FindName("TitleBox"));
                    var title = "M04 启动中未提交";
                    titleBox.Text = title;
                    var operations = (NativeNoteOperationCoordinator)typeof(NativeNotesWindow)
                        .GetField(
                            "_operations",
                            BindingFlags.Instance | BindingFlags.NonPublic)!
                        .GetValue(window)!;

                    await window.ToggleRecordingAsync();
                    Assert.True(recording.IsRecording);
                    captures.Last.Emit(PcmSamples(3_200));
                    var firstRecordingId = recording.CurrentState.RecordingId!.Value;

                    ClickExit(menu);
                    await WaitUntilAsync(
                        () => responder.ConfirmationCount == 1
                            && responder.WarningCount >= 1
                            && !ExitInProgress(tray),
                        "首次退出应完成录音 A 的封口并停在后续失败步骤。",
                        TimeSpan.FromSeconds(30),
                        () => responder.Describe()
                            + $"; recording={recording.CurrentState.Phase}"
                            + $"; exit={ExitInProgress(tray)}");
                    Assert.Single(
                        (await store.LoadAsync(note.NoteId)).Materials,
                        material => material.RecordingId == firstRecordingId);
                    Assert.True(window.IsVisible);
                    Assert.Equal(title, titleBox.Text);

                    // Hold B inside StartAsync after _starting is set but
                    // before _recordingId is published. A second tray exit
                    // must enter the draft barrier under A's old confirmation
                    // while B has no recording identity yet.
                    recording.RecordingWriterCreationFault = (_, _, _) =>
                    {
                        startEntered.TrySetResult();
                        releaseStart.Wait(TimeSpan.FromSeconds(30));
                        return null;
                    };
                    secondStart = Task.Run(() => recording.StartAsync(note.NoteId));
                    await startEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    Assert.False(
                        recording.IsRecording,
                        "合成门闩必须把录音 B 停在取得录音身份之前。");
                    Assert.Equal(1, responder.ConfirmationCount);

                    // Hold the note store so the draft save cannot finish
                    // before B publishes its recording identity.
                    Assert.True(
                        await storeGate.WaitAsync(TimeSpan.FromSeconds(10)),
                        "测试必须持有笔记存储门闩，才能在 B 取得身份后放行草稿保存。");
                    gateHeld = true;
                    var secondTitle = "M04 B 启动中未提交";
                    titleBox.Text = secondTitle;

                    ClickExit(menu);
                    await WaitUntilAsync(
                        () => operations.IsFinishing,
                        "第二次托盘退出必须先进入草稿保存屏障。",
                        TimeSpan.FromSeconds(10),
                        () => responder.Describe()
                            + $"; recording={recording.CurrentState.Phase}"
                            + $"; finishing={operations.IsFinishing}");

                    releaseStart.Set();
                    await secondStart.WaitAsync(TimeSpan.FromSeconds(10));
                    Assert.True(recording.IsRecording);
                    var secondRecordingId = recording.CurrentState.RecordingId!.Value;
                    captures.Last.Emit(PcmSamples(3_200));

                    storeGate.Release();
                    gateHeld = false;

                    // The draft save now completes while B records. The old
                    // product reuses A's confirmation and seals B without a
                    // new prompt; the fixed product must stop at a new
                    // confirmation and leave B recording when it is declined.
                    await WaitUntilAsync(
                        () => !ExitInProgress(tray),
                        "第二次托盘退出应在旧确认不能结束录音 B 后结束。",
                        TimeSpan.FromSeconds(30),
                        () => responder.Describe()
                            + $"; recording={recording.CurrentState.Phase}"
                            + $"; exit={ExitInProgress(tray)}");
                    output.WriteLine(
                        $"A={firstRecordingId:N} B={secondRecordingId:N} "
                        + $"confirmations={responder.ConfirmationCount} "
                        + $"warnings={responder.WarningCount} "
                        + $"no={responder.NoCount} "
                        + $"recording={recording.CurrentState.Phase}");
                    Assert.Equal(2, responder.ConfirmationCount);
                    Assert.Equal(1, responder.NoCount);
                    Assert.True(
                        recording.IsRecording,
                        "旧确认不得结束启动后才取得身份的录音 B。");
                    Assert.Equal(
                        secondRecordingId,
                        recording.CurrentState.RecordingId!.Value);
                    Assert.Equal(secondTitle, titleBox.Text);
                    Assert.True(window.IsVisible);
                    var afterSecond = await store.LoadAsync(note.NoteId);
                    Assert.Single(
                        afterSecond.Materials,
                        material => material.RecordingId == firstRecordingId);
                    Assert.DoesNotContain(
                        afterSecond.Materials,
                        material => material.RecordingId == secondRecordingId);

                    ClickExit(menu);
                    await WaitUntilAsync(
                        () => !ExitInProgress(tray) && responder.ConfirmationCount >= 3,
                        "用户确认处理录音 B 后，托盘退出才允许封口 B。",
                        TimeSpan.FromSeconds(30),
                        () => responder.Describe()
                            + $"; recording={recording.CurrentState.Phase}"
                            + $"; exit={ExitInProgress(tray)}");
                    Assert.Equal(3, responder.ConfirmationCount);
                    Assert.Equal(1, responder.NoCount);
                    Assert.False(
                        recording.IsRecording,
                        "用户确认处理录音 B 后，B 应已封口。");
                    Assert.Equal(
                        WindowsRecordingPhase.Completed,
                        recording.CurrentState.Phase);
                    var afterThird = await store.LoadAsync(note.NoteId);
                    Assert.Single(
                        afterThird.Materials,
                        material => material.RecordingId == firstRecordingId);
                    Assert.Single(
                        afterThird.Materials,
                        material => material.RecordingId == secondRecordingId);
                    Assert.Equal(secondTitle, titleBox.Text);
                    Assert.True(window.IsVisible);
                }
                finally
                {
                    applicationField.SetValue(null, previousApplication);
                    try
                    {
                        typeof(NativeNotesWindow)
                            .GetField("_allowClose", BindingFlags.Instance | BindingFlags.NonPublic)!
                            .SetValue(window, true);
                        window.Close();
                    }
                    catch
                    {
                    }
                }
            });
        }
        finally
        {
            if (gateHeld)
            {
                storeGate.Release();
            }

            releaseStart.Set();
            if (secondStart is not null)
            {
                try
                {
                    await secondStart.WaitAsync(TimeSpan.FromSeconds(10));
                }
                catch
                {
                }
            }

            recording.RecordingWriterCreationFault = previousCreationFault;
            SwapServices(previousServices);
            try
            {
                root.Delete(recursive: true);
            }
            catch
            {
            }
        }
    }

    private static void ClickExit(Forms.ContextMenuStrip menu)
    {
        var exit = menu.Items
            .OfType<Forms.ToolStripMenuItem>()
            .Single(item => item.Text == "退出");
        Wpf.Application.Current.Dispatcher.BeginInvoke(
            () => exit.PerformClick(),
            DispatcherPriority.Send);
    }

    private static bool ExitInProgress(TrayIcon tray)
        => (bool)typeof(TrayIcon)
            .GetField("_exitInProgress", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(tray)!;

    private static App CreateExitApp(Dispatcher dispatcher)
    {
        var app = (App)RuntimeHelpers.GetUninitializedObject(typeof(App));
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(DispatcherObject).GetField("_dispatcher", flags)!.SetValue(app, dispatcher);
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
        // The real tray exit swaps Application.Current to this fixture app.
        // NativeNotesWindow resolves theme brushes through Application
        // resources while saving, so the fake application must carry the same
        // theme dictionary as the shared WPF fixture.
        var resources = new ResourceDictionary();
        resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri(
                "pack://application:,,,/Pim.Client.App;component/Styles/Theme.xaml"),
        });
        typeof(Wpf.Application)
            .GetProperty(nameof(Wpf.Application.Resources), flags | BindingFlags.Public)!
            .SetValue(app, resources);
        return app;
    }

    private static void RegisterExitWindow(App app, Window window)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var windows = typeof(Wpf.Application)
            .GetProperty("WindowsInternal", flags)!
            .GetValue(app)!;
        windows.GetType()
            .GetMethod("Add", flags)!
            .Invoke(windows, [window]);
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

    private static int FreePort()
    {
        var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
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

    private static async Task WaitUntilAsync(
        Func<bool> condition,
        string description,
        TimeSpan timeout,
        Func<string>? details = null)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new Xunit.Sdk.XunitException(
                    $"等待超时：{description}"
                    + (details is null ? string.Empty : $"；现场：{details()}"));
            }

            await Task.Delay(20);
        }
    }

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

        public void Start()
        {
        }

        public void Emit(byte[] pcm) => DataAvailable?.Invoke(pcm);

        public void Stop()
        {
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

    private sealed class TrayDialogResponder : IDisposable
    {
        private const uint WmCommand = 0x0111;
        private const uint BmClick = 0x00F5;
        private const int IdOk = 1;
        private const int IdYes = 6;
        private const int IdNo = 7;
        private readonly CancellationTokenSource _stop = new();
        private readonly Thread _thread;
        private readonly Dictionary<IntPtr, string> _handled = [];
        private readonly ConcurrentQueue<bool> _answers;
        private int _confirmations;
        private int _warnings;
        private int _no;

        public TrayDialogResponder(params bool[] answers)
        {
            _answers = new ConcurrentQueue<bool>(
                answers.Length == 0 ? new[] { true } : answers);
            _thread = new Thread(Run)
            {
                IsBackground = true,
                Name = "PIM M04 tray dialog responder",
            };
            _thread.Start();
        }

        public int ConfirmationCount => Volatile.Read(ref _confirmations);
        public int WarningCount => Volatile.Read(ref _warnings);
        public int NoCount => Volatile.Read(ref _no);

        public string Describe()
        {
            var dialogs = new List<string>();
            EnumWindows((window, _) =>
            {
                if (IsWindowVisible(window)
                    && string.Equals(
                        ReadWindowText(window),
                        "PIM",
                        StringComparison.Ordinal)
                    && GetWindowThreadProcessId(window, out var processId) != 0
                    && processId == (uint)Environment.ProcessId)
                {
                    dialogs.Add(
                        $"0x{window.ToInt64():X}:{ReadClassName(window)}:{ReadDialogText(window)}");
                }

                return true;
            }, IntPtr.Zero);
            return $"confirmations={ConfirmationCount}; warnings={WarningCount}; "
                + $"no={NoCount}; answers={_answers.Count}; "
                + $"dialogs=[{string.Join(" | ", dialogs)}]";
        }

        public void Dispose()
        {
            _stop.Cancel();
            _thread.Join(TimeSpan.FromSeconds(2));
            _stop.Dispose();
        }

        private void Run()
        {
            while (!_stop.IsCancellationRequested)
            {
                var seen = new HashSet<IntPtr>();
                EnumWindows((window, _) =>
                {
                    if (!IsWindowVisible(window))
                    {
                        return true;
                    }

                    GetWindowThreadProcessId(window, out var processId);
                    if (processId != (uint)Environment.ProcessId)
                    {
                        return true;
                    }
                    if (ReadClassName(window) != "#32770")
                    {
                        return true;
                    }

                    seen.Add(window);
                    // GetWindowText on a child control sends WM_GETTEXT to the
                    // thread that owns the modal dialog. That thread is blocked
                    // inside MessageBox.Show here, so classify the dialog by
                    // its standard button ids and only post the answer.
                    var yes = GetDlgItem(window, IdYes);
                    var no = GetDlgItem(window, IdNo);
                    var ok = GetDlgItem(window, IdOk);
                    var warningButton = ok != IntPtr.Zero
                        ? ok
                        : FindButton(window);
                    var kind = yes != IntPtr.Zero && no != IntPtr.Zero
                        ? "confirm"
                        : warningButton != IntPtr.Zero ? "warning" : null;
                    if (kind is null)
                    {
                        return true;
                    }
                    if (_handled.TryGetValue(window, out var handled)
                        && string.Equals(handled, kind, StringComparison.Ordinal))
                    {
                        return true;
                    }

                    var posted = false;
                    if (kind == "confirm")
                    {
                        var accept = !_answers.TryPeek(out var queued) || queued;
                        var button = accept ? yes : no;
                        if (PostMessage(
                            window,
                            WmCommand,
                            accept ? (nint)IdYes : (nint)IdNo,
                            button))
                        {
                            _answers.TryDequeue(out var ignoredAnswer);
                            Interlocked.Increment(ref _confirmations);
                            if (!accept)
                            {
                                Interlocked.Increment(ref _no);
                            }
                            posted = true;
                        }
                    }
                    else
                    {
                        // WinForms has used more than one template for the
                        // OK-only warning; click the actual Button child.
                        var postedWarning = PostMessage(
                            warningButton,
                            BmClick,
                            0,
                            IntPtr.Zero);
                        if (postedWarning)
                        {
                            Interlocked.Increment(ref _warnings);
                            posted = true;
                        }
                    }

                    if (posted)
                    {
                        _handled[window] = kind;
                    }

                    return true;
                }, IntPtr.Zero);
                foreach (var stale in _handled.Keys.Where(window => !seen.Contains(window)).ToList())
                {
                    _handled.Remove(stale);
                }
                Thread.Sleep(20);
            }
        }

        private static string ReadDialogText(IntPtr window)
        {
            var parts = new List<string>();
            EnumChildWindows(window, (child, _) =>
            {
                var text = ReadWindowText(child);
                var className = ReadClassName(child);
                if (!string.IsNullOrWhiteSpace(text) || className == "Button")
                {
                    parts.Add($"{className}:{text}#{GetDlgCtrlID(child)}");
                }
                return true;
            }, IntPtr.Zero);
            return string.Join("\n", parts);
        }

        private static IntPtr FindButton(IntPtr window)
        {
            var found = IntPtr.Zero;
            EnumChildWindows(window, (child, _) =>
            {
                if (IsWindowVisible(child) && ReadClassName(child) == "Button")
                {
                    found = child;
                    return false;
                }

                return true;
            }, IntPtr.Zero);
            return found;
        }

        private static string ReadWindowText(IntPtr window)
        {
            var text = new StringBuilder(512);
            GetWindowText(window, text, text.Capacity);
            return text.ToString();
        }

        private static string ReadClassName(IntPtr window)
        {
            var text = new StringBuilder(128);
            GetClassName(window, text, text.Capacity);
            return text.ToString();
        }

        private delegate bool VisitWindow(IntPtr window, IntPtr parameter);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(VisitWindow visit, IntPtr parameter);

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(
            IntPtr parent,
            VisitWindow visit,
            IntPtr parameter);

        [DllImport("user32.dll")]
        private static extern int GetWindowText(
            IntPtr window,
            StringBuilder text,
            int length);

        [DllImport("user32.dll")]
        private static extern int GetClassName(
            IntPtr window,
            StringBuilder text,
            int length);

        [DllImport("user32.dll")]
        private static extern IntPtr GetDlgItem(IntPtr window, int id);

        [DllImport("user32.dll")]
        private static extern int GetDlgCtrlID(IntPtr window);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(
            IntPtr window,
            out uint processId);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr window);

        [DllImport("user32.dll")]
        private static extern bool PostMessage(
            IntPtr window,
            uint message,
            nint command,
            IntPtr data);
    }
}
