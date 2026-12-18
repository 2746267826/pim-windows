using Pim.Client.Core.Services;
using Xunit;

namespace Pim.UnitTests.ClientWindows;

public class ScheduledTaskServiceTests
{
    private const string ProcessStartFailureText =
        "An error occurred trying to start process 'schtasks' with working directory 'C:\\PIM'. "
        + "The system cannot find the file specified.";

    private const string EnabledTaskXml =
        "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">"
        + "<Settings><Enabled>true</Enabled></Settings></Task>";

    private const string DisabledTaskXml =
        "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">"
        + "<Settings><Enabled>false</Enabled></Settings></Task>";

    private sealed class FakeRunner : ISchtasksRunner
    {
        public List<string[]> Calls { get; } = new();
        public Queue<(int code, string output)> Responses { get; } = new();
        public (int code, string output) DefaultResponse { get; set; } = (0, "");

        public (int ExitCode, string Output) Exec(params string[] args)
        {
            Calls.Add(args);
            if (Responses.Count > 0) return Responses.Dequeue();
            return DefaultResponse;
        }
    }

    [Fact]
    public void TaskExists_ReturnsTrue_WhenExitZero()
    {
        var fake = new FakeRunner { DefaultResponse = (0, "TaskName: \\PIM\\PIM Daemon") };
        var svc = new ScheduledTaskService(fake);
        Assert.True(svc.TaskExists(ScheduledTaskService.DaemonTaskPath));
        Assert.Single(fake.Calls);
        Assert.Contains("/query", fake.Calls[0]);
    }

    [Fact]
    public void TaskExists_ReturnsFalse_WhenExitNonZero()
    {
        var fake = new FakeRunner { DefaultResponse = (1, "ERROR: The system cannot find the file specified.") };
        var svc = new ScheduledTaskService(fake);
        Assert.False(svc.TaskExists(ScheduledTaskService.DaemonTaskPath));
    }

    [Fact]
    public void IsDaemonTaskRegistered_ReturnsTrue_WhenTaskExistsAndEnabled()
    {
        var fake = new FakeRunner { DefaultResponse = (0, EnabledTaskXml) };
        var svc = new ScheduledTaskService(fake);
        Assert.True(
            svc.IsDaemonTaskRegistered(),
            $"enabled task expected registered=true; calls={string.Join("; ", fake.Calls.Select(c => string.Join(" ", c)))}");
    }

    [Fact]
    public void IsDaemonTaskRegistered_ReturnsFalse_WhenTaskExistsButDisabled()
    {
        var fake = new FakeRunner { DefaultResponse = (0, DisabledTaskXml) };
        var svc = new ScheduledTaskService(fake);
        var registered = svc.IsDaemonTaskRegistered();
        Assert.False(
            registered,
            "disabled scheduled task reported as enabled: "
            + $"IsDaemonTaskRegistered expected=false actual={registered}; "
            + $"calls={string.Join("; ", fake.Calls.Select(c => string.Join(" ", c)))}");
    }

    [Fact]
    public void IsDaemonTaskRegistered_ReturnsFalse_WhenTaskIsMissing()
    {
        var fake = new FakeRunner { DefaultResponse = (1, "ERROR: The system cannot find the file specified.") };
        var svc = new ScheduledTaskService(fake);
        Assert.False(
            svc.IsDaemonTaskRegistered(),
            $"missing task expected registered=false; calls={string.Join("; ", fake.Calls.Select(c => string.Join(" ", c)))}");
    }

    [Fact]
    public void GetTaskState_DoesNotReportEnabled_WhenXmlQueryFailsButPlainQuerySucceeds()
    {
        var fake = new FakeRunner();
        fake.Responses.Enqueue((1, "ERROR: XML query is not supported."));
        fake.Responses.Enqueue((0, "TaskName: \\PIM\\PIM Daemon"));
        var svc = new ScheduledTaskService(fake);

        var state = svc.GetTaskState(ScheduledTaskService.DaemonTaskPath);

        Assert.False(
            state == ScheduledTaskState.Enabled,
            "xml query failure with a successful plain query must not report enabled: "
            + $"state expected!=Enabled actual={state}; "
            + $"calls={string.Join("; ", fake.Calls.Select(c => string.Join(" ", c)))}");
        Assert.Equal(ScheduledTaskState.Unknown, state);
        Assert.Equal(2, fake.Calls.Count);
        Assert.Contains("/xml", fake.Calls[0]);
        Assert.DoesNotContain("/xml", fake.Calls[1]);
    }

    [Fact]
    public void IsDaemonTaskRegistered_ReturnsFalse_WhenXmlQueryFailsButTaskExists()
    {
        var fake = new FakeRunner();
        fake.Responses.Enqueue((1, "ERROR: XML query is not supported."));
        fake.Responses.Enqueue((0, "TaskName: \\PIM\\PIM Daemon"));
        var svc = new ScheduledTaskService(fake);

        var registered = svc.IsDaemonTaskRegistered();

        Assert.False(
            registered,
            "xml query failure with a successful plain query must not report registered=true: "
            + $"expected=false actual={registered}; "
            + $"calls={string.Join("; ", fake.Calls.Select(c => string.Join(" ", c)))}");
    }

    [Fact]
    public void ServiceNotFoundPlainQuery_ReportsUnknownNotMissing()
    {
        const string serviceError =
            "ERROR: The specified service does not exist as an installed service.";
        var fake = new FakeRunner { DefaultResponse = (1, serviceError) };
        var svc = new ScheduledTaskService(fake);

        var state = svc.GetTaskState(ScheduledTaskService.DaemonTaskPath);

        Assert.True(
            state == ScheduledTaskState.Unknown,
            "service error 1060 must not be treated as a missing task: "
            + $"state={state}; IsDaemonTaskRegistered={svc.IsDaemonTaskRegistered()}; "
            + $"calls={string.Join("; ", fake.Calls.Select(c => string.Join(" ", c)))}");
        Assert.False(svc.IsDaemonTaskRegistered());
    }

    [Fact]
    public void LogonSessionMissingPlainQuery_ReportsUnknownNotMissing()
    {
        const string logonSessionError = "A specified logon session does not exist.";
        var fake = new FakeRunner { DefaultResponse = (1, logonSessionError) };
        var svc = new ScheduledTaskService(fake);

        var state = svc.GetTaskState(ScheduledTaskService.DaemonTaskPath);

        Assert.True(
            state == ScheduledTaskState.Unknown,
            "logon-session error 1312 must not be treated as a missing task: "
            + $"state={state}; IsDaemonTaskRegistered={svc.IsDaemonTaskRegistered()}; "
            + $"calls={string.Join("; ", fake.Calls.Select(c => string.Join(" ", c)))}");
        Assert.False(svc.IsDaemonTaskRegistered());
    }

    [Fact]
    public void ProcessStartFailure_ReportsUnknownNotMissing()
    {
        var fake = new FakeRunner { DefaultResponse = (1, ProcessStartFailureText) };
        var svc = new ScheduledTaskService(fake);

        var state = svc.GetTaskState(ScheduledTaskService.DaemonTaskPath);

        Assert.True(
            state == ScheduledTaskState.Unknown,
            "a Process.Start failure must not be treated as a missing task: "
            + $"state={state}; IsDaemonTaskRegistered={svc.IsDaemonTaskRegistered()}; "
            + $"output={ProcessStartFailureText}; "
            + $"calls={string.Join("; ", fake.Calls.Select(c => string.Join(" ", c)))}");
        Assert.False(svc.IsDaemonTaskRegistered());
    }

    [Theory]
    [InlineData("ERROR: The system cannot find the file specified.")]
    [InlineData("ERROR: The task \"\\PIM\\PIM Daemon\" does not exist.")]
    [InlineData("ERROR: No such task.")]
    [InlineData("错误: 系统找不到指定的文件。")]
    [InlineData("错误: 任务不存在。")]
    public void ExplicitTaskNotFoundPlainQuery_RemainsMissing(string output)
    {
        var fake = new FakeRunner { DefaultResponse = (1, output) };
        var svc = new ScheduledTaskService(fake);

        var state = svc.GetTaskState(ScheduledTaskService.DaemonTaskPath);

        Assert.True(
            state == ScheduledTaskState.Missing,
            "an explicit task-not-found output must remain Missing: "
            + $"state={state}; output={output}; "
            + $"calls={string.Join("; ", fake.Calls.Select(c => string.Join(" ", c)))}");
    }

    [Theory]
    [InlineData("ERROR: The specified service does not exist as an installed service.")]
    [InlineData("ERROR: The specified service is not installed.")]
    [InlineData("ERROR: The RPC server is unavailable.")]
    [InlineData("ERROR: Access is denied.")]
    [InlineData("A specified logon session does not exist.")]
    public void NonTaskPlainQueryFailure_ReportsUnknown(string output)
    {
        var fake = new FakeRunner { DefaultResponse = (1, output) };
        var svc = new ScheduledTaskService(fake);

        var state = svc.GetTaskState(ScheduledTaskService.DaemonTaskPath);

        Assert.True(
            state == ScheduledTaskState.Unknown,
            "non-task query failures must not be classified as Missing: "
            + $"state={state}; output={output}; "
            + $"calls={string.Join("; ", fake.Calls.Select(c => string.Join(" ", c)))}");
    }

    [Fact]
    public void TryCreateDaemonTask_RetriesWithoutDelay_WhenFirstFails()
    {
        var fake = new FakeRunner();
        fake.Responses.Enqueue((1, "delay not supported"));
        fake.Responses.Enqueue((0, "SUCCESS"));
        var svc = new ScheduledTaskService(fake);
        var ok = svc.TryCreateDaemonTask(@"C:\Program Files\PIM\Pim.Client.App.exe");
        Assert.True(ok);
        Assert.Equal(2, fake.Calls.Count);
        Assert.Contains("/delay", fake.Calls[0]);
        Assert.DoesNotContain("/delay", fake.Calls[1]);
        Assert.Contains("highest", fake.Calls[0]);
    }

    [Fact]
    public void TryCreateKeyStatsTask_UsesHighest()
    {
        var fake = new FakeRunner { DefaultResponse = (0, "") };
        var svc = new ScheduledTaskService(fake);
        var ok = svc.TryCreateKeyStatsTask(@"C:\Program Files\PIM\KeyStats.exe");
        Assert.True(ok);
        Assert.Contains("highest", fake.Calls[0]);
        Assert.Contains(ScheduledTaskService.KeyStatsTaskPath, fake.Calls[0]);
        Assert.Equal("\"C:\\Program Files\\PIM\\KeyStats.exe\"", fake.Calls[0][Array.IndexOf(fake.Calls[0], "/tr") + 1]);
    }

    [Fact]
    public void TryRunTask_Succeeds_WhenExitZero()
    {
        var fake = new FakeRunner { DefaultResponse = (0, "SUCCESS") };
        var svc = new ScheduledTaskService(fake);
        Assert.True(svc.TryRunTask(ScheduledTaskService.KeyStatsTaskPath));
        Assert.Contains("/run", fake.Calls[0]);
    }

    [Fact]
    public void TryRunTask_Fails_WhenNonZero()
    {
        var fake = new FakeRunner { DefaultResponse = (1, "ERROR") };
        var svc = new ScheduledTaskService(fake);
        Assert.False(svc.TryRunTask(ScheduledTaskService.KeyStatsTaskPath));
    }

    [Fact]
    public void TryDeleteTask_ReturnsTrueOnZero()
    {
        var fake = new FakeRunner { DefaultResponse = (0, "") };
        var svc = new ScheduledTaskService(fake);
        Assert.True(svc.TryDeleteTask(ScheduledTaskService.DaemonTaskPath));
        Assert.Contains("/delete", fake.Calls[0]);
        Assert.Contains("/f", fake.Calls[0]);
    }

    [Fact]
    public void CleanupLegacyTasks_AttemptsBothNames()
    {
        var fake = new FakeRunner { DefaultResponse = (1, "not found") };
        var svc = new ScheduledTaskService(fake);
        svc.CleanupLegacyTasks();
        Assert.Equal(2, fake.Calls.Count);
        var allArgs = string.Join(" ", fake.Calls.SelectMany(a => a));
        Assert.Contains("PimKeyStats", allArgs);
    }

    [Fact]
    public void TryCreateDaemonTask_QuotesExePath()
    {
        var fake = new FakeRunner { DefaultResponse = (0, "") };
        var svc = new ScheduledTaskService(fake);
        var path = @"C:\Program Files\PIM\Pim.Client.App.exe";
        svc.TryCreateDaemonTask(path);
        var trIndex = Array.IndexOf(fake.Calls[0], "/tr");
        Assert.True(trIndex >= 0);
        var trValue = fake.Calls[0][trIndex + 1];
        Assert.Equal($"\"{path}\" --background", trValue);
    }

    [Fact]
    public void TryRestoreTaskSnapshot_RejectsReorderedExecActions()
    {
        var snapshotXml = TaskXmlWithActions("A.exe", "B.exe");
        var reorderedXml = TaskXmlWithActions("B.exe", "A.exe");
        var fake = new FakeRunner();
        fake.Responses.Enqueue((0, reorderedXml));
        fake.Responses.Enqueue((0, "SUCCESS"));
        fake.Responses.Enqueue((0, reorderedXml));
        var svc = new ScheduledTaskService(fake);
        var snapshot = new ScheduledTaskSnapshot(
            ScheduledTaskService.DaemonTaskPath,
            snapshotXml,
            ScheduledTaskState.Enabled);

        var restored = svc.TryRestoreTaskSnapshot(snapshot);

        Assert.False(
            restored,
            "按声明顺序不同的 Exec 动作不能被当成同一个任务："
            + $"expected=false actual={restored}; "
            + $"calls={string.Join("; ", fake.Calls.Select(call => string.Join(" ", call)))}");
    }

    private static string TaskXmlWithActions(params string[] commands)
    {
        var actions = string.Concat(commands.Select(command =>
            $"<Exec><Command>{command}</Command></Exec>"));
        return "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">"
            + "<Settings><Enabled>true</Enabled></Settings>"
            + "<Triggers><LogonTrigger><Enabled>true</Enabled></LogonTrigger></Triggers>"
            + "<Principals><Principal><RunLevel>HighestAvailable</RunLevel></Principal></Principals>"
            + $"<Actions>{actions}</Actions></Task>";
    }
}
