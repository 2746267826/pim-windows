using System.Diagnostics;
using System.IO;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
    private const string AppTargetFramework = "net8.0-windows10.0.17763.0";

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
            await WaitFor(() => Windows(pid).Any(window =>
                    Control(window.Handle, "TitleBox") is not null
                    || Control(window.Handle, "EditorStateTitleText") is not null),
                "directed notes window");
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
        var pid = process.Id;
        var completed = false;
        try
        {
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
                var click = await InvokeTrayExit(pid, expectedHealth: "异常");
                await Answer(pid, 6);
                await WaitFor(() => process.HasExited || DialogButton(pid, 6) == 0, "exit confirmation closed");
                if (lockDraft)
                {
                    await WaitFor(() => process.HasExited || PimDialog(pid) != 0, "draft failure or premature exit");
                    Assert.False(process.HasExited, "Explicit exit terminated the original process with its note still locked.");
                    await DismissPimDialog(pid);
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
            completed = true;
        }
        finally
        {
            if (!completed)
            {
                DumpDaemonLog(output);
                DumpWindows(pid, output);
            }
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            }
            await KillRemainingAppProcessesAsync();
            dir.Delete(recursive: true);
        }
    }

    private static async Task KillRemainingAppProcessesAsync()
    {
        foreach (var stray in Process.GetProcessesByName("Pim.Client.App"))
        {
            try
            {
                stray.Kill(entireProcessTree: true);
                await stray.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException)
            {
            }
            finally
            {
                stray.Dispose();
            }
        }
    }

    private static void DumpDaemonLog(ITestOutputHelper output)
    {
        var logs = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PIM", "logs");
        foreach (var name in new[] { "bootstrap.log" })
        {
            var path = Path.Combine(logs, name);
            if (!File.Exists(path)) continue;
            long offset = 0;
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length > 16 * 1024) offset = stream.Length - 16 * 1024;
                stream.Seek(offset, SeekOrigin.Begin);
                using var reader = new StreamReader(stream);
                output.WriteLine($"--- {name} ---");
                output.WriteLine(reader.ReadToEnd());
            }
            catch (Exception error)
            {
                output.WriteLine($"--- {name} unavailable: {error.GetType().Name} ---");
            }
        }

        if (!Directory.Exists(logs)) return;
        var jsonl = Directory.EnumerateFiles(logs, "pim-daemon-*.jsonl")
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
        if (jsonl is null) return;
        try
        {
            long offset = 0;
            using var stream = new FileStream(jsonl, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > 16 * 1024) offset = stream.Length - 16 * 1024;
            stream.Seek(offset, SeekOrigin.Begin);
            using var reader = new StreamReader(stream);
            output.WriteLine($"--- {Path.GetFileName(jsonl)} tail ---");
            output.WriteLine(reader.ReadToEnd());
        }
        catch (Exception error)
        {
            output.WriteLine($"--- {Path.GetFileName(jsonl)} unavailable: {error.GetType().Name} ---");
        }
    }

    private static void DumpWindows(int pid, ITestOutputHelper output)
    {
        foreach (var (handle, title) in Windows(pid, visibleOnly: false))
        {
            output.WriteLine(
                $"window hwnd=0x{handle.ToInt64():X} visible={IsWindowVisible(handle)} "
                + $"class={ClassName(handle)} title={title}");
        }
    }

    [HostedWindowsTheory]
    [InlineData(true)]
    public async Task OfflineExitPreservesBothBatchesAcrossNewProcessesAndIsolatesAccounts(bool obstructCheckpoint)
    {
        RequireDisposableProfile();
        var root = Directory.CreateTempSubdirectory("pim-m04-offline-");
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var tokenPath = Path.Combine(local, "PIM", "token.json");
        var statePath = Path.Combine(local, "PimDaemon", "tracker_state.json");
        var previous = File.Exists(statePath) ? await File.ReadAllBytesAsync(statePath) : null;
        var gapStart = DateTimeOffset.UtcNow.AddMinutes(-3);
        var account = Guid.NewGuid();
        var secondAccount = Guid.NewGuid();
        var marker = "pim-" + Guid.NewGuid().ToString("N") + ".example.test";
        var other = "second-" + marker;
        var executable = Path.Combine(FindAppDirectory(), "Pim.Client.App.exe");
        var checkpoint = Path.Combine(root.FullName, "collection-outbox");
        var backend = Port();
        var bridge = Port();
        while (backend == bridge) bridge = Port();
        var server = $"http://127.0.0.1:{backend}";
        var posted = new ConcurrentQueue<(Guid Account, string Path, string Body)>();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        using var listener = new HttpListener();
        listener.Prefixes.Add(server + "/");
        Task serve = Task.CompletedTask;
        Process? process = null;
        var pids = new List<int>();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(tokenPath)!);
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "config.json"), JsonSerializer.Serialize(new
            {
                ServerUrl = server, AutoStart = false, Tracker = new { Enabled = true, BrowserBridgePort = bridge,
                    PollIntervalSeconds = 1, UploadIntervalSeconds = 1, GapThresholdSeconds = 60, HealthReportIntervalSeconds = 3600 }
            }));
            new TrackerStateManager(statePath).SaveState(gapStart, gapStart, Environment.MachineName);
            Assert.Equal(gapStart, new TrackerStateManager(statePath).LoadState()!.LastPollTime);
            await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync(server + "/"));
            process = await Start(account);
            var hwnd = Named(process.Id, "PIM 原生工作台");
            await PushSite(marker);
            if (obstructCheckpoint) File.WriteAllText(checkpoint, "owned fixture");
            var click = await InvokeTrayExit(process.Id, expectedHealth: "需注意");
            await Answer(process.Id, 6);
            await WaitFor(() => process.HasExited || DialogButton(process.Id, 6) == 0, "exit confirmation closed");
            if (obstructCheckpoint)
            {
                await WaitFor(() => process.HasExited || PimDialog(process.Id) != 0, "失败回执或提前退出");
                Assert.False(process.HasExited, "队列目录不可写仍退出，原批次无法恢复。");
                await DismissPimDialog(process.Id);
                await click.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(hwnd, Named(process.Id, "PIM 原生工作台"));
                File.Delete(checkpoint);
                click = await InvokeTrayExit(process.Id);
            }
            await click.WaitAsync(TimeSpan.FromSeconds(15));
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45));
            Assert.Equal(0, process.ExitCode);
            process.Dispose();
            process = null;
            var original = Assert.Single(Directory.GetFiles(checkpoint, "*.queue"));
            var ciphertext = await File.ReadAllBytesAsync(original);
            Assert.DoesNotContain(marker, Encoding.UTF8.GetString(ciphertext));
            var stored = Encoding.UTF8.GetString(PlatformTokenProtector.Instance.Unprotect(ciphertext));
            Assert.Contains(marker, stored);
            Assert.Contains(gapStart.ToString("yyyy-MM-ddTHH:mm:ss"), stored);
            output.WriteLine($"offline checkpoint bytes={ciphertext.Length}, sha256={Convert.ToHexString(SHA256.HashData(ciphertext))}; original workspace HWND={hwnd}");

            listener.Start();
            serve = Task.Run(async () =>
            {
                while (listener.IsListening)
                {
                    HttpListenerContext context;
                    try { context = await listener.GetContextAsync(); }
                    catch (HttpListenerException) { return; }
                    catch (ObjectDisposedException) { return; }
                    var request = context.Request;
                    try
                    {
                        if (request.HttpMethod == "POST" && request.Url!.AbsolutePath is "/api/v1/pc/tracker/upload" or "/api/v1/pc/browser-tt/upload")
                        {
                            using var reader = new StreamReader(request.InputStream);
                            var body = await reader.ReadToEndAsync();
                            var header = request.Headers["Authorization"];
                            var identity = header == "Bearer fixture-" + account ? account
                                : header == "Bearer fixture-" + secondAccount ? secondAccount : Guid.Empty;
                            posted.Enqueue((identity, request.Url.AbsolutePath, body));
                            var response = JsonSerializer.SerializeToUtf8Bytes(new { code = 0, message = "ok", data = 1, timestamp = DateTimeOffset.UtcNow });
                            context.Response.ContentType = "application/json";
                            context.Response.Close(response, false);
                        }
                        else { context.Response.StatusCode = 404; context.Response.Close(); }
                    }
                    catch (HttpListenerException) { }
                    catch (IOException) { }
                }
            });
            process = await Start(secondAccount);
            await PushSite(other);
            await WaitFor(() => posted.Any(item => item.Account == secondAccount && Hosts(item.Body, other)), "第二身份有自己的真实上传");
            Assert.DoesNotContain(posted, item => Hosts(item.Body, marker) || HasGap(item.Body));
            Assert.Equal(ciphertext, await File.ReadAllBytesAsync(original));
            await Exit(process);
            process.Dispose();
            process = null;
            process = await Start(account);
            await WaitFor(() => posted.Any(item => item.Account == account && HasGap(item.Body))
                && posted.Any(item => item.Account == account && Hosts(item.Body, marker)), "原账号在新进程重放原轨迹与站点批次");
            Assert.Single(posted.Where(item => Hosts(item.Body, marker)));
            Assert.All(posted.Where(item => Hosts(item.Body, marker) || HasGap(item.Body)), item => Assert.Equal(account, item.Account));
            await Exit(process);
            Assert.Equal(3, pids.Distinct().Count());
            output.WriteLine($"source EXE sha256={Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(executable)))}; offline/other/original PIDs={string.Join(",", pids)}; both original batches reached only their original owner");
        }
        finally
        {
            if (process is { HasExited: false }) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
            process?.Dispose();
            listener.Close();
            await serve.WaitAsync(TimeSpan.FromSeconds(10));
            File.Delete(tokenPath);
            if (previous is null) File.Delete(statePath); else await File.WriteAllBytesAsync(statePath, previous);
            root.Delete(recursive: true);
        }

        async Task<Process> Start(Guid owner)
        {
            var data = JsonSerializer.SerializeToUtf8Bytes(new { AccessToken = "fixture-" + owner, RefreshToken = "fixture",
                UserId = owner.ToString(), ExpiresAt = DateTimeOffset.UtcNow.AddHours(2), ServerBaseUrl = server + "/api/v1",
                Username = "isolated-fixture", DisplayName = "隔离身份" });
            await File.WriteAllBytesAsync(tokenPath, PlatformTokenProtector.Instance.Protect(data));
            var start = new ProcessStartInfo(executable) { UseShellExecute = false };
            start.Environment["PIM_CONFIG_DIR"] = root.FullName;
            var child = Process.Start(start)!;
            process = child;
            pids.Add(child.Id);
            await WaitFor(() => Named(child.Id, "PIM 原生工作台") != 0, "使用隔离身份的主窗");
            return child;
        }

        async Task PushSite(string host)
        {
            using var payload = new StringContent(JsonSerializer.Serialize(new { events = new[] {
                new { kind = "tick", host, startMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), durationMs = 1000 } } }), Encoding.UTF8, "application/json");
            using var response = await http.PostAsync($"http://localhost:{bridge}/browser/site/heartbeat", payload);
            response.EnsureSuccessStatusCode();
        }

        static async Task Exit(Process child)
        {
            var click = await InvokeTrayExit(child.Id);
            await Answer(child.Id, 6);
            await click.WaitAsync(TimeSpan.FromSeconds(15));
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45));
            Assert.Equal(0, child.ExitCode);
        }

        bool HasGap(string body)
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.GetProperty("events").EnumerateArray().Any(item =>
                item.TryGetProperty("timestamp", out var time) && time.GetDateTimeOffset() == gapStart);
        }

        static bool Hosts(string body, string host)
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.GetProperty("events").EnumerateArray().Any(item =>
                item.TryGetProperty("host", out var value) && value.GetString() == host);
        }

        static int Port()
        {
            using var reservation = new TcpListener(IPAddress.Loopback, 0);
            reservation.Start();
            return ((IPEndPoint)reservation.LocalEndpoint).Port;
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

    private static async Task<Task> InvokeTrayExit(int pid, string? expectedHealth = null)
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
                if (item == null) continue;
                if (expectedHealth is null) return true;
                var status = menu.FindFirst(TreeScope.Descendants, new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem),
                    new PropertyCondition(AutomationElement.NameProperty, $"打开状态中心（{expectedHealth}）")));
                if (status?.Current.IsEnabled == true) return true;
            }
            return false;
        }, $"registered tray callback exposes Exit and expected health {expectedHealth}");
        return Task.Run(() => Invoke(item!));
    }

    private static void Invoke(AutomationElement element) =>
        ((InvokePattern)element.GetCurrentPattern(InvokePattern.Pattern)).Invoke();

    private static IntPtr DialogButton(int pid, int id) => Windows(pid)
        .Where(window => window.Title == "PIM").Select(window => GetDlgItem(window.Handle, id))
        .FirstOrDefault(button => button != 0);

    private static IntPtr PimDialog(int pid) => Windows(pid)
        .Where(window => window.Title == "PIM" && ClassName(window.Handle) == "#32770")
        .Select(window => window.Handle)
        .FirstOrDefault();

    private static async Task DismissPimDialog(int pid)
    {
        await WaitFor(() => PimDialog(pid) != 0, "PIM failure dialog");
        var dialog = PimDialog(pid);
        var button = IntPtr.Zero;
        EnumChildWindows(dialog, (child, _) =>
        {
            if (ClassName(child) == "Button")
            {
                button = child;
                return false;
            }

            return true;
        }, IntPtr.Zero);
        Assert.NotEqual(IntPtr.Zero, button);
        Assert.True(PostMessage(button, 0x00F5, 0, 0), "dismiss PIM failure dialog");
        await WaitFor(() => PimDialog(pid) == 0, "PIM failure dialog closed");
    }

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
            var path = Path.Combine(
                directory.FullName,
                "src",
                "client-windows",
                "Pim.Client.App",
                "bin",
                build,
                AppTargetFramework);
            if (File.Exists(Path.Combine(path, "Pim.Client.App.exe"))) return path;
        }
        throw new FileNotFoundException("Source-built Pim.Client.App.exe was not found.");
    }

    private static string ClassName(IntPtr handle)
    {
        var name = new StringBuilder(128);
        GetClassName(handle, name, name.Capacity);
        return name.ToString();
    }

    private static async Task WaitFor(Func<bool> predicate, string description)
    {
        var timer = Stopwatch.StartNew();
        while (!predicate() && timer.Elapsed < TimeSpan.FromSeconds(75)) await Task.Delay(100);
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
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, VisitWindow visit, IntPtr parameter);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetDlgItem(IntPtr window, int id);
    [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder text, int capacity);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr window, uint message, nint command, nint data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder title, int capacity);
}
