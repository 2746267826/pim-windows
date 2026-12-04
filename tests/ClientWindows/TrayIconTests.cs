using Pim.Client.App;
using Xunit;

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
