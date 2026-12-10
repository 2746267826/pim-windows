using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;
using Xunit;

namespace Pim.UnitTests.ClientWindows;

public sealed class TrackerExitOutboxTests
{
    [Fact]
    public async Task LateSuccessCannotAcknowledgeThePreviousAccountsBatch()
    {
        var root = Directory.CreateTempSubdirectory("pim-tracker-outbox-");
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        string? current = first.ToString("D");
        var handler = new GatedTrackerHandler();
        var api = new ApiClient(() => handler);
        api.SetBaseUrl("http://127.0.0.1:5858");
        api.SetAccessToken("first");
        var owner = new TrackerQueueOwner(api.CurrentBaseUrl, first.ToString("D"), Environment.MachineName);
        try
        {
            var outbox = new TrackerExitOutbox(root.FullName, api, () => current);
            outbox.Add(owner, new TrackerEventDto
            {
                AppName = "原始采集",
                Date = "2026-12-10",
                Duration = 1,
                EventType = "active",
                IsIdle = false,
                IsMediaActive = false,
                PageVisitCount = 0,
                PageVisitDuration = 0,
                Timestamp = DateTimeOffset.UtcNow.ToString("O"),
            });
            await outbox.SaveAsync(CancellationToken.None);
            Assert.Single(Directory.GetFiles(root.FullName, "*.queue"));

            var send = outbox.SendAsync(false, 10, CancellationToken.None);
            await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            current = second.ToString("D");
            api.SetAccessToken("second");
            handler.Release();
            await Assert.ThrowsAnyAsync<Exception>(() => send);

            Assert.Equal(1, outbox.Count);
            Assert.Single(Directory.GetFiles(root.FullName, "*.queue"));
            await outbox.SendAsync(false, 10, CancellationToken.None);
            Assert.Equal(1, handler.RequestCount);

            current = first.ToString("D");
            api.SetAccessToken("first");
            Assert.Equal(1, await outbox.SendAsync(false, 10, CancellationToken.None));
            Assert.Equal(2, handler.RequestCount);
            Assert.Empty(Directory.GetFiles(root.FullName, "*.queue"));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task AccountPublishedBeforeCredentialCannotSendEitherAccountsQueue()
    {
        var root = Directory.CreateTempSubdirectory("pim-tracker-outbox-");
        var accountA = Guid.NewGuid().ToString("D");
        var accountB = Guid.NewGuid().ToString("D");
        string? current = accountA;
        var handler = new RecordingTrackerHandler();
        var api = new ApiClient(() => handler);
        api.SetBaseUrl("http://127.0.0.1:5858");
        api.SetAccessToken("account-a-token");
        var ownerA = new TrackerQueueOwner(
            api.CurrentBaseUrl, accountA, Environment.MachineName);
        var ownerB = new TrackerQueueOwner(
            api.CurrentBaseUrl, accountB, Environment.MachineName);
        try
        {
            var outbox = new TrackerExitOutbox(root.FullName, api, () => current);
            outbox.Add(ownerA, Event("A 的原始采集"));
            outbox.Add(ownerB, Event("B 的原始采集"));
            await outbox.SaveAsync(CancellationToken.None);
            Assert.Equal(2, Directory.GetFiles(root.FullName, "*.queue").Length);

            // AuthService has published B on CurrentUserId but the bearer token
            // and scope generation still belong to A. Neither queue may move or
            // be acknowledged from this mixed state.
            current = accountB;
            Assert.Equal(0, await outbox.SendAsync(false, 10, CancellationToken.None));
            Assert.Empty(handler.Requests);
            Assert.Equal(2, Directory.GetFiles(root.FullName, "*.queue").Length);

            // The actual credential publication is the only point at which B's
            // queue may be sent, and it must use B's token.
            api.SetAccessToken("account-b-token");
            Assert.Equal(1, await outbox.SendAsync(false, 10, CancellationToken.None));
            var sentB = Assert.Single(handler.Requests);
            Assert.Equal("Bearer account-b-token", sentB.Authorization);
            Assert.Equal(new[] { "B 的原始采集" }, sentB.AppNames);
            Assert.Single(Directory.GetFiles(root.FullName, "*.queue"));

            // A's untouched disk batch reopens and resumes with A's identity.
            current = accountA;
            api.SetAccessToken("account-a-token");
            var reopened = new TrackerExitOutbox(root.FullName, api, () => current);
            Assert.Equal(1, await reopened.SendAsync(false, 10, CancellationToken.None));
            var sentA = handler.Requests[1];
            Assert.Equal("Bearer account-a-token", sentA.Authorization);
            Assert.Equal(new[] { "A 的原始采集" }, sentA.AppNames);
            Assert.Empty(Directory.GetFiles(root.FullName, "*.queue"));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static TrackerEventDto Event(string appName) => new()
    {
        AppName = appName,
        Date = "2026-12-10",
        Duration = 1,
        EventType = "active",
        IsIdle = false,
        IsMediaActive = false,
        PageVisitCount = 0,
        PageVisitDuration = 0,
        Timestamp = DateTimeOffset.UtcNow.ToString("O"),
    };

    private sealed class RecordingTrackerHandler : HttpMessageHandler
    {
        private readonly List<(string? Authorization, string[] AppNames)> _requests = [];

        public IReadOnlyList<(string? Authorization, string[] AppNames)> Requests
        {
            get
            {
                lock (_requests)
                {
                    return _requests.ToArray();
                }
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var document = JsonDocument.Parse(body);
            var names = document.RootElement.GetProperty("events").EnumerateArray()
                .Select(item => item.GetProperty("appName").GetString()!)
                .ToArray();
            lock (_requests)
            {
                _requests.Add((request.Headers.Authorization?.ToString(), names));
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new
                    {
                        code = 0,
                        data = 1,
                        message = "ok",
                        timestamp = DateTimeOffset.UtcNow,
                    }),
                    Encoding.UTF8,
                    "application/json"),
            };
        }
    }

    private sealed class GatedTrackerHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource _gate =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _requests;

        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int RequestCount => Volatile.Read(ref _requests);

        public void Release() => _gate.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            _ = await request.Content!.ReadAsStringAsync(cancellationToken);
            Started.TrySetResult();
            await _gate.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new
                    {
                        code = 0,
                        data = 1,
                        message = "ok",
                        timestamp = DateTimeOffset.UtcNow,
                    }),
                    Encoding.UTF8,
                    "application/json"),
            };
        }
    }
}
