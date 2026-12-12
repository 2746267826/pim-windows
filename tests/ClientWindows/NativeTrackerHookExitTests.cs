using System.IO;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using Pim.Client.Core.Models;
using Pim.Client.Core.Services;
using Xunit;

namespace Pim.UnitTests.ClientWindows;

[Collection(Pim.Client.App.Tests.WpfApplicationCollection.Name)]
public sealed class NativeTrackerHookExitTests
{
    [HostedWindowsTheory]
    [InlineData(true)]
    public async Task HookReleaseFailureRetriesOnlyTheStillHeldHook(bool _)
    {
        var root = Directory.CreateTempSubdirectory("pim-hook-exit-");
        var first = new IntPtr(101);
        var second = new IntPtr(202);
        var releases = new ConcurrentQueue<IntPtr>();
        var secondAttempts = 0;
        var previousRegistration = NativeTrackerService.TestHookRegistration;
        var previousUnhook = NativeTrackerService.TestUnhook;
        NativeTrackerService.TestHookRegistration = () => (first, second);
        NativeTrackerService.TestUnhook = handle =>
        {
            releases.Enqueue(handle);
            return handle != second || Interlocked.Increment(ref secondAttempts) > 1;
        };
        var api = new ApiClient(() => new EmptyApiHandler());
        var config = new TrackerConfig
        {
            BrowserBridgePort = FreePort(),
            PollIntervalSeconds = 60,
            UploadIntervalSeconds = 60,
            HealthReportIntervalSeconds = 60,
        };
        using var tracker = new NativeTrackerService(
            api,
            config,
            stateManager: new TrackerStateManager(Path.Combine(root.FullName, "state.json")));
        try
        {
            tracker.UseExitOutbox(Path.Combine(root.FullName, "outbox"), () => null);
            tracker.Start();
            await WaitForAsync(
                () => tracker.HookActive,
                "both Windows hooks registered",
                TimeSpan.FromSeconds(15));

            var firstError = await Record.ExceptionAsync(() =>
                tracker.StopForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(15)).Token));
            Assert.NotNull(firstError);
            Assert.Contains("钩子", firstError!.Message, StringComparison.Ordinal);
            Assert.Equal(new[] { first, second }, releases.ToArray());
            Assert.Equal(1, secondAttempts);

            await tracker.StopForExitAsync(
                new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token);

            Assert.Equal(new[] { first, second, second }, releases.ToArray());
            Assert.Equal(2, secondAttempts);
        }
        finally
        {
            NativeTrackerService.TestHookRegistration = previousRegistration;
            NativeTrackerService.TestUnhook = previousUnhook;
            root.Delete(recursive: true);
        }
    }

    [HostedWindowsTheory]
    [InlineData(true)]
    public async Task HookRetryKeepsTheOriginalRegistrationThread(bool _)
    {
        var root = Directory.CreateTempSubdirectory("pim-hook-thread-");
        var first = new IntPtr(303);
        var second = new IntPtr(404);
        var releases = new ConcurrentQueue<(IntPtr Handle, int ThreadId)>();
        var registrationThread = 0;
        var registered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var secondAttempts = 0;
        var previousRegistration = NativeTrackerService.TestHookRegistration;
        var previousUnhook = NativeTrackerService.TestUnhook;
        NativeTrackerService.TestHookRegistration = () =>
        {
            Volatile.Write(ref registrationThread, Environment.CurrentManagedThreadId);
            registered.TrySetResult();
            return (first, second);
        };
        NativeTrackerService.TestUnhook = handle =>
        {
            releases.Enqueue((handle, Environment.CurrentManagedThreadId));
            return handle != second || Interlocked.Increment(ref secondAttempts) > 1;
        };
        var api = new ApiClient(() => new EmptyApiHandler());
        var config = new TrackerConfig
        {
            BrowserBridgePort = FreePort(),
            PollIntervalSeconds = 60,
            UploadIntervalSeconds = 60,
            HealthReportIntervalSeconds = 60,
        };
        using var tracker = new NativeTrackerService(
            api,
            config,
            stateManager: new TrackerStateManager(Path.Combine(root.FullName, "state.json")));
        try
        {
            tracker.UseExitOutbox(Path.Combine(root.FullName, "outbox"), () => null);
            tracker.Start();
            await registered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var hookThread = Volatile.Read(ref registrationThread);
            Assert.NotEqual(0, hookThread);
            Assert.NotEqual(Environment.CurrentManagedThreadId, hookThread);

            var firstError = await Record.ExceptionAsync(() =>
                tracker.StopForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(15)).Token));
            Assert.NotNull(firstError);
            Assert.Contains("钩子", firstError!.Message, StringComparison.Ordinal);
            Assert.Equal(1, secondAttempts);

            await tracker.StopForExitAsync(
                new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token);

            Assert.Equal(2, secondAttempts);
            Assert.All(
                releases,
                release => Assert.Equal(
                    hookThread,
                    release.ThreadId));
            Assert.Equal(
                new[] { first, second, second },
                releases.Select(release => release.Handle).ToArray());
        }
        finally
        {
            NativeTrackerService.TestHookRegistration = previousRegistration;
            NativeTrackerService.TestUnhook = previousUnhook;
            root.Delete(recursive: true);
        }
    }

    private static async Task WaitForAsync(
        Func<bool> condition,
        string description,
        TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new Xunit.Sdk.XunitException($"等待超时：{description}");
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private sealed class EmptyApiHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"code":0,"data":null,"message":"ok","timestamp":"2026-12-10T00:00:00Z"}""",
                    Encoding.UTF8,
                    "application/json"),
            });
    }
}
