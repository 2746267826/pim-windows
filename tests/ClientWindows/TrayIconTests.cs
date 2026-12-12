using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Pim.Client.App;
using Pim.Client.App.Tests;
using Pim.Client.Core.Services;
using Xunit;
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
