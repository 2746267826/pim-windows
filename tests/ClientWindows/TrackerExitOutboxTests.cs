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
