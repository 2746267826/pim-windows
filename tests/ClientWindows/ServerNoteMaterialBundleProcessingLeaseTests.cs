using System.Text;
using Pim.Client.Core.Services.Notes;
using Xunit;

namespace Pim.Client.Tests;

public sealed class ServerNoteMaterialBundleProcessingLeaseTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "pim-server-material-processing-lease-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task BuildAsync_ReleasesProcessingLeaseAfterSuccessfulProcessing()
    {
        var (store, note, material) = await CreatePhotoNoteAsync();
        var builder = new ServerNoteMaterialBundleBuilder(store);
        var path = Path.Combine(_root, material.RelativePath);
        var observed = false;
        builder.BeforeMaterialProcessingForTest = () =>
        {
            AssertProcessingLeaseBlocksCleanup(store, path, material);
            observed = true;
            return Task.CompletedTask;
        };

        var bundle = await builder.BuildAsync(note.NoteId, note.CurrentVersionId);

        Assert.True(observed);
        Assert.Equal(note.NoteId, bundle.NoteId);
        Assert.Equal(note.CurrentVersionId, bundle.VersionId);
        AssertNoProcessingLease(store, path, material);
    }

    [Fact]
    public async Task BuildAsync_ReleasesProcessingLeaseAfterProcessingFailure()
    {
        var (store, note, material) = await CreatePhotoNoteAsync();
        var builder = new ServerNoteMaterialBundleBuilder(store);
        var path = Path.Combine(_root, material.RelativePath);
        builder.BeforeMaterialProcessingForTest = () =>
        {
            AssertProcessingLeaseBlocksCleanup(store, path, material);
            throw new InvalidOperationException("synthetic processing failure");
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            builder.BuildAsync(note.NoteId, note.CurrentVersionId));

        AssertNoProcessingLease(store, path, material);
    }

    [Fact]
    public async Task BuildAsync_ReleasesProcessingLeaseAfterProcessingCancellation()
    {
        var (store, note, material) = await CreatePhotoNoteAsync();
        var builder = new ServerNoteMaterialBundleBuilder(store);
        using var cancellation = new CancellationTokenSource();
        var path = Path.Combine(_root, material.RelativePath);
        builder.BeforeMaterialProcessingForTest = () =>
        {
            AssertProcessingLeaseBlocksCleanup(store, path, material);
            cancellation.Cancel();
            return Task.CompletedTask;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            builder.BuildAsync(note.NoteId, note.CurrentVersionId, cancellation.Token));

        AssertNoProcessingLease(store, path, material);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private async Task<(LocalNoteStore Store, LocalNoteDocument Note, LocalNoteMaterial Material)>
        CreatePhotoNoteAsync()
    {
        var store = new LocalNoteStore(_root);
        var note = await store.CreateAsync("处理 lease");
        note = await store.SaveAsync(note.NoteId, note.Title, "处理中的正文");
        await using var photo = new MemoryStream(Photo("processing-payload"));
        note = await store.AddMaterialsAsync(
            note.NoteId,
            [new LocalNoteMaterialInput(
                photo,
                "processing.png",
                LocalNoteMaterialKind.Photo,
                "image/png")]);

        return (store, note, Assert.Single(note.Materials));
    }

    private static void AssertProcessingLeaseBlocksCleanup(
        LocalNoteStore store,
        string path,
        LocalNoteMaterial material)
    {
        Assert.True(store.MaterialUsage.TryGetActive(path, material.ContentSha256, out var usage));
        Assert.NotNull(usage);
        Assert.Equal(LocalNoteMaterialUsageKind.Processing, usage!.Kind);
        Assert.False(store.MaterialUsage.TryAcquireCleanup(
            path,
            material.ContentSha256,
            out var cleanupLease,
            out var activeUsage));
        Assert.Null(cleanupLease);
        Assert.Equal(usage.LeaseId, activeUsage!.LeaseId);
    }

    private static void AssertNoProcessingLease(
        LocalNoteStore store,
        string path,
        LocalNoteMaterial material)
    {
        Assert.False(store.MaterialUsage.TryGetActive(
            path,
            material.ContentSha256,
            out var usage));
        Assert.Null(usage);
    }

    private static byte[] Photo(string payload)
        =>
        [
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
            .. Encoding.UTF8.GetBytes(payload),
        ];
}
