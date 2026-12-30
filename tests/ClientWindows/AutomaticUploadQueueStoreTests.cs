using System.IO;
using Pim.Client.Core.Services.Notes;
using Xunit;

namespace Pim.Client.App.Tests;

public sealed class AutomaticUploadQueueStoreTests
{
    [Fact]
    public async Task QueueKeepsEachFixedVersionAcrossRestartAndUpdatesTasksConditionally()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "pim-automatic-upload-queue-" + Guid.NewGuid().ToString("N"));
        var store = new LocalNoteStore(root);
        var noteId = Guid.NewGuid();
        var firstVersion = Guid.NewGuid();
        var secondVersion = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var first = CreateTask(noteId, firstVersion, now);
        var second = first with
        {
            TaskId = Guid.NewGuid(),
            VersionId = secondVersion,
            CreatedAt = now.AddSeconds(1),
            UpdatedAt = now.AddSeconds(1),
        };
        var otherScope = first with
        {
            TaskId = Guid.NewGuid(),
            ServerUrl = "https://other.example.test",
            AccountId = Guid.NewGuid().ToString("D"),
        };

        try
        {
            await store.AddAutomaticUploadTaskAsync(first);
            await store.AddAutomaticUploadTaskAsync(second);
            await store.AddAutomaticUploadTaskAsync(otherScope);
            var duplicate = await store.AddAutomaticUploadTaskAsync(first with { TaskId = Guid.NewGuid() });
            Assert.Equal(first.TaskId, duplicate.TaskId);

            var reopened = new LocalNoteStore(root);
            var restored = await reopened.ListAutomaticUploadTasksAsync(
                first.ServerUrl,
                first.AccountId);
            Assert.Equal(new[] { firstVersion, secondVersion },
                restored.Select(task => task.VersionId).ToArray());
            var restoredOtherScope = await reopened.ListAutomaticUploadTasksAsync(
                otherScope.ServerUrl,
                otherScope.AccountId);
            Assert.Equal(otherScope.TaskId, Assert.Single(restoredOtherScope).TaskId);

            var retry = first with
            {
                Phase = "RetryScheduled",
                RetryCount = 2,
                NextAttemptAt = now.AddMinutes(2),
                FailureKind = "TemporaryNetwork",
                FailureCode = 50301,
                UpdatedAt = now.AddSeconds(2),
            };
            Assert.True(await reopened.SaveAutomaticUploadTaskIfUnchangedAsync(retry, first));
            Assert.False(await reopened.SaveAutomaticUploadTaskIfUnchangedAsync(first, first));
            var persistedRetry = Assert.Single((await reopened.ListAutomaticUploadTasksAsync(
                    first.ServerUrl,
                    first.AccountId))
                .Where(task => task.TaskId == first.TaskId));
            Assert.Equal("TemporaryNetwork", persistedRetry.FailureKind);
            Assert.Equal(50301, persistedRetry.FailureCode);

            await reopened.RemoveAutomaticUploadTaskAsync(first.TaskId);
            var remaining = await reopened.ListAutomaticUploadTasksAsync(
                first.ServerUrl,
                first.AccountId);
            var task = Assert.Single(remaining);
            Assert.Equal(secondVersion, task.VersionId);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AutomaticUploadAuthorizationPersistsItsAccountAndServerScope()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "pim-automatic-upload-authorization-" + Guid.NewGuid().ToString("N"));
        var authorization = new LocalNoteAutomaticUploadAuthorization
        {
            ServerUrl = "http://127.0.0.1:5858",
            AccountId = Guid.NewGuid().ToString("D"),
            Enabled = true,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

        try
        {
            var store = new LocalNoteStore(root);
            await store.SaveAutomaticUploadAuthorizationAsync(authorization);

            var reopened = new LocalNoteStore(root);
            var restored = await reopened.LoadAutomaticUploadAuthorizationAsync();

            Assert.Equal(authorization, restored);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static LocalNoteAutomaticUploadTask CreateTask(
        Guid noteId,
        Guid versionId,
        DateTimeOffset createdAt)
        => new()
        {
            TaskId = Guid.NewGuid(),
            NoteId = noteId,
            VersionId = versionId,
            ServerUrl = "http://127.0.0.1:5858",
            AccountId = Guid.NewGuid().ToString("D"),
            Phase = "WaitingForNetwork",
            CreatedAt = createdAt,
            UpdatedAt = createdAt,
        };
}
