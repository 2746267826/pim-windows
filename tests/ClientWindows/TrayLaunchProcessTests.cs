using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Automation;
using Microsoft.Win32;
using Pim.Client.Core.Services;
using Pim.Client.Core.Services.Notes;
using Xunit;
using Xunit.Abstractions;

namespace Pim.UnitTests.ClientWindows;

public sealed class HostedWindowsTheoryAttribute : TheoryAttribute
{
    public HostedWindowsTheoryAttribute()
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true"
            || Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
            Skip = "Uses the real shell and logon registration on a disposable GitHub-hosted Windows runner only.";
    }
}

public sealed class TrayLaunchProcessTests(ITestOutputHelper output)
{
    [Fact]
    public async Task ExitOnlyStopsTheChildOwnedByThisInstanceAndCanRetry()
    {
        var executable = Path.Combine(AppContext.BaseDirectory, "helper", "Pim.LocalRuntime.Helper.exe");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { "--mode", "sleep", "--ms", "120000" }) start.ArgumentList.Add(argument);
        var manager = new KeyStatsProcessManager();
        using var independent = Process.Start(start)!;
        using var owned = Process.GetProcessById(manager.StartOwned(start));
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                manager.StopOwnedForExitAsync(new CancellationToken(canceled: true)));
            Assert.False(owned.HasExited);
            Assert.False(independent.HasExited);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await manager.StopOwnedForExitAsync(timeout.Token);
            await manager.StopOwnedForExitAsync(timeout.Token);
            Assert.True(owned.HasExited);
            Assert.False(independent.HasExited);
            output.WriteLine($"owned PID={owned.Id} exited; other PID={independent.Id} alive in session={independent.SessionId}");
        }
        finally
        {
            foreach (var child in new[] { owned, independent })
                if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); }
        }
    }

    [HostedWindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SourceBuiltExeDistinguishesLogonAndManualLaunchAndRecallsTheOriginalProcess(bool logon)
    {
        var root = Directory.CreateTempSubdirectory("PIM M04 ");
        var scheduler = RequireDisposableProfile();
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PIM");
        Process? primary = null;
        try
        {
            var source = FindAppDirectory();
            var destination = Path.Combine(root.FullName, "Windows client");
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var copy = Path.Combine(destination, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(file, copy);
            }
            var executable = Path.Combine(destination, "Pim.Client.App.exe");
            var config = Directory.CreateDirectory(Path.Combine(root.FullName, "isolated config"));
            File.WriteAllText(Path.Combine(config.FullName, "config.json"), """{"AutoStart":true,"ServerUrl":""}""");
            output.WriteLine($"source EXE sha256={Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(executable)))}; logon={logon}");
            if (logon)
            {
                var seed = new DefaultSchtasksRunner().Exec("/create", "/tn", ScheduledTaskService.DaemonTaskPath,
                    "/tr", $"\"{executable}\"", "/sc", "onlogon", "/rl", "highest");
                Assert.True(seed.ExitCode == 0, seed.Output);
            }

            primary = Launch(logon ? "--background" : null);
            var pid = primary.Id;
            var log = Path.Combine(local, "logs", "bootstrap.log");
            await WaitFor(() => Named(pid, "PIM 账号与服务器") != IntPtr.Zero || Started(), "L09 or completed startup");
            var registered = new DefaultSchtasksRunner().Exec("/query", "/tn", ScheduledTaskService.DaemonTaskPath, "/xml");
            Assert.Equal(0, registered.ExitCode);
            var xml = registered.Output.Replace("\0", "");
            var definition = System.Xml.Linq.XDocument.Parse(xml[xml.IndexOf('<')..]).Root!;
            var ns = definition.Name.Namespace;
            Assert.NotNull(definition.Element(ns + "Triggers")?.Element(ns + "LogonTrigger"));
            var action = Assert.Single(definition.Element(ns + "Actions")!.Elements(ns + "Exec"));
            Assert.Equal(executable, action.Element(ns + "Command")!.Value.Trim('"'), ignoreCase: true);
            output.WriteLine($"scheduled action: spaced EXE={action.Element(ns + "Command")!.Value}; arguments={action.Element(ns + "Arguments")?.Value ?? "(none)"}");
            if (logon)
            {
                Assert.Equal(IntPtr.Zero, Named(pid, "PIM 账号与服务器"));
                Assert.True(Started());
                Assert.Empty(Windows(pid).Where(window => window.Title.Length != 0));
                using var manual = Launch(null);
                await manual.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
                Assert.Equal(0, manual.ExitCode);
            }
            var login = Named(pid, "PIM 账号与服务器");
            if (login != IntPtr.Zero)
            {
                var later = Control(login, "ServerCancelButton");
                ((InvokePattern)later!.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            }
            await WaitFor(Started, "startup reached heartbeat loop");
            await WaitFor(() => Named(pid, "PIM 原生工作台") != IntPtr.Zero, "manual activation shows the native workspace");
            var workspace = Named(pid, "PIM 原生工作台");
            await WaitFor(() => Named(pid, "今日") != IntPtr.Zero, "no prior page defaults to Today");
            Assert.True(PostMessage(workspace, 0x0112, 0xF060, 0));
            await WaitFor(() => Named(pid, "PIM 原生工作台") == IntPtr.Zero, "workspace hidden");
            using var again = Launch(null);
            await again.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(0, again.ExitCode);
            await WaitFor(() => Named(pid, "PIM 原生工作台") != IntPtr.Zero, "second manual launch recalls the primary");
            Assert.Equal(workspace, Named(pid, "PIM 原生工作台"));
            using var notes = Launch("--notes");
            await notes.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(0, notes.ExitCode);
            await WaitFor(() => Windows(pid).Any(window => Control(window.Handle, "NotesSortBox") is not null), "directed notes window");
            Assert.False(primary.HasExited);
            Assert.Equal("--background", action.Element(ns + "Arguments")?.Value);
            output.WriteLine($"primary={pid}; recalled workspace={workspace}; secondary exit codes=0; notes control=NotesSortBox");

            bool Started()
            {
                if (primary.HasExited) throw new InvalidOperationException($"Primary exited: {primary.ExitCode}");
                if (!File.Exists(log)) return false;
                using var stream = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd().Contains($"[{pid}] Heartbeat loop started", StringComparison.Ordinal);
            }

            Process Launch(string? argument)
            {
                var start = new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = destination };
                start.Environment["PIM_CONFIG_DIR"] = config.FullName;
                if (argument != null) start.ArgumentList.Add(argument);
                return Process.Start(start)!;
            }
        }
        finally
        {
            if (primary is { HasExited: false })
            {
                primary.Kill(entireProcessTree: true);
                await primary.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            }
            primary?.Dispose();
            if (scheduler.TaskExists(ScheduledTaskService.DaemonTaskPath))
                Assert.True(scheduler.TryDeleteTask(ScheduledTaskService.DaemonTaskPath));
            root.Delete(recursive: true);
        }
    }

    [HostedWindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TrayExitSavesOriginalNoteAndLetsTheSameProcessRetryALockedDraft(bool lockDraft)
    {
        RequireDisposableProfile();
        var dir = Directory.CreateTempSubdirectory("pim-m04-exit-");
        var storeRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PIM", "Notes");
        var store = new LocalNoteStore(storeRoot);
        var note = await store.CreateAsync("M04-" + Guid.NewGuid().ToString("N"));
        var notePath = Path.Combine(storeRoot, "notes", note.NoteId.ToString("N"), "note.json");
        var pending = note.Title + "-未提交";
        var expected = pending;
        var executable = Path.Combine(FindAppDirectory(), "Pim.Client.App.exe");
        File.WriteAllText(Path.Combine(dir.FullName, "config.json"),
            """{"AutoStart":false,"ServerUrl":"","Tracker":{"Enabled":false}}""");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        start.ArgumentList.Add("--notes");
        start.Environment["PIM_CONFIG_DIR"] = dir.FullName;
        using var process = Process.Start(start)!;
        try
        {
            var pid = process.Id;
            await WaitFor(() => Named(pid, "PIM 账号与服务器") != 0, "first-run connection window");
            Invoke(Control(Named(pid, "PIM 账号与服务器"), "ServerCancelButton")!);
            IntPtr notes = 0;
            await WaitFor(() =>
            {
                notes = Windows(pid).FirstOrDefault(window => Control(window.Handle, "TitleBox") is { } box
                    && box.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern)
                    && ((ValuePattern)pattern).Current.Value == note.Title).Handle;
                return notes != 0;
            }, "original note open in native editor");
            var title = (ValuePattern)Control(notes, "TitleBox")!.GetCurrentPattern(ValuePattern.Pattern);
            using (var locked = lockDraft ? File.Open(notePath, FileMode.Open, FileAccess.Read, FileShare.None) : null)
            {
                title.SetValue(pending);
                var click = await InvokeTrayExit(pid);
                await Answer(pid, 6);
                if (lockDraft)
                {
                    await WaitFor(() => process.HasExited || DialogButton(pid, 1) != 0, "draft failure or premature exit");
                    Assert.False(process.HasExited, "Explicit exit terminated the original process with its note still locked.");
                    await Answer(pid, 1);
                    Assert.True(IsWindowVisible(notes));
                    Assert.Equal(pending, title.Current.Value);
                    expected += "-重试";
                    title.SetValue(expected);
                    output.WriteLine($"retained note={note.NoteId:N}, pid={pid}, HWND={notes}, draft={title.Current.Value}");
                }
                await click.WaitAsync(TimeSpan.FromSeconds(10));
            }
            if (lockDraft) await (await InvokeTrayExit(pid)).WaitAsync(TimeSpan.FromSeconds(15));
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(40));
            Assert.Equal(0, process.ExitCode);
            var reopened = await new LocalNoteStore(storeRoot).LoadAsync(note.NoteId);
            Assert.Equal(expected, reopened.Title);
            output.WriteLine($"EXE={Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(executable)))} pid={pid} exited; reopened note={note.NoteId:N} title={reopened.Title}");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            }
            dir.Delete(recursive: true);
        }
    }

    private static ScheduledTaskService RequireDisposableProfile()
    {
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PIM");
        Assert.False(File.Exists(Path.Combine(local, "token.json")), "This test requires an anonymous runner profile.");
        Assert.Empty(Process.GetProcessesByName("Pim.Client.App"));
        Assert.Empty(Process.GetProcessesByName("KeyStats"));
        var scheduler = new ScheduledTaskService();
        foreach (var name in new[] { ScheduledTaskService.DaemonTaskPath, ScheduledTaskService.KeyStatsTaskPath, ScheduledTaskService.LegacyTaskFull })
            Assert.Equal(ScheduledTaskState.Missing, scheduler.GetTaskState(name));
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var run = hive.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            Assert.Null(run?.GetValue("PIM"));
            Assert.Null(run?.GetValue("KeyStats"));
        }
        return scheduler;
    }

    private static async Task<Task> InvokeTrayExit(int pid)
    {
        foreach (var window in Windows(pid, visibleOnly: false))
        {
            var name = new StringBuilder(128);
            GetClassName(window.Handle, name, name.Capacity);
            if (name.ToString().StartsWith("WindowsForms10.Window.", StringComparison.Ordinal) && !IsWindowVisible(window.Handle))
                PostMessage(window.Handle, 0x0800, 0, 0x0205);
        }
        AutomationElement? item = null;
        await WaitFor(() =>
        {
            foreach (var window in Windows(pid))
            {
                var menu = AutomationElement.FromHandle(window.Handle);
                item = menu.FindFirst(TreeScope.Descendants, new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem),
                    new PropertyCondition(AutomationElement.NameProperty, "退出")));
                if (item != null) return true;
            }
            return false;
        }, "registered tray callback exposes Exit menu item");
        return Task.Run(() => Invoke(item!));
    }

    private static void Invoke(AutomationElement element) =>
        ((InvokePattern)element.GetCurrentPattern(InvokePattern.Pattern)).Invoke();

    private static IntPtr DialogButton(int pid, int id) => Windows(pid)
        .Where(window => window.Title == "PIM").Select(window => GetDlgItem(window.Handle, id))
        .FirstOrDefault(button => button != 0);

    private static async Task Answer(int pid, int id)
    {
        await WaitFor(() => DialogButton(pid, id) != 0, $"PIM dialog button {id}");
        var button = DialogButton(pid, id);
        Assert.True(PostMessage(GetParent(button), 0x0111, id, button));
    }

    private static string FindAppDirectory()
    {
        var build = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "src", "client-windows", "Pim.Client.App", "bin", build, "net8.0-windows");
            if (File.Exists(Path.Combine(path, "Pim.Client.App.exe"))) return path;
        }
        throw new FileNotFoundException("Source-built Pim.Client.App.exe was not found.");
    }

    private static async Task WaitFor(Func<bool> predicate, string description)
    {
        var timer = Stopwatch.StartNew();
        while (!predicate() && timer.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(100);
        Assert.True(predicate(), description);
    }

    private static AutomationElement? Control(IntPtr handle, string id) =>
        AutomationElement.FromHandle(handle).FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, id));

    private static IntPtr Named(int pid, string title) =>
        Windows(pid).FirstOrDefault(window => window.Title == title).Handle;

    private static List<(IntPtr Handle, string Title)> Windows(int pid, bool visibleOnly = true)
    {
        var windows = new List<(IntPtr, string)>();
        EnumWindows((handle, _) =>
        {
            GetWindowThreadProcessId(handle, out var owner);
            if (owner == pid && (!visibleOnly || IsWindowVisible(handle)))
            {
                var title = new StringBuilder(256);
                GetWindowText(handle, title, title.Capacity);
                windows.Add((handle, title.ToString()));
            }
            return true;
        }, IntPtr.Zero);
        return windows;
    }

    private delegate bool VisitWindow(IntPtr window, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool EnumWindows(VisitWindow visit, IntPtr parameter);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetDlgItem(IntPtr window, int id);
    [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder text, int capacity);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr window, uint message, nint command, nint data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder title, int capacity);
}
