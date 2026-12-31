using Pim.Client.Core.Contract;
using Pim.Client.Core.Services.Notes;
using Xunit;

namespace Pim.Client.Tests;

public sealed class NativeNoteBulkWorkspaceTests
{
    [Fact]
    public void MergingScopesKeepsStableMixedSelectionAndDeduplicatesIdentities()
    {
        var folderId = Guid.NewGuid();
        var firstNoteId = Guid.NewGuid();
        var secondNoteId = Guid.NewGuid();
        var selection = new NativeNoteBulkSelection();

        selection.MergeScope(Scope([folderId.ToString("D")], [firstNoteId.ToString("D")]));
        selection.MergeScope(Scope([], [firstNoteId.ToString("D"), secondNoteId.ToString("D")]));

        Assert.Equal(
            [("folder", folderId), ("note", firstNoteId), ("note", secondNoteId)],
            selection.Items.Select(item => (item.Kind, Guid.Parse(item.Id))));
    }

    [Fact]
    public void TogglingFolderUsesTheWholeServerSubtreeAndLeavesOtherRoots()
    {
        var parentId = Guid.NewGuid();
        var childId = Guid.NewGuid();
        var nestedNoteId = Guid.NewGuid();
        var unrelatedNoteId = Guid.NewGuid();
        var selection = new NativeNoteBulkSelection();
        selection.Load(
        [
            Item("folder", childId),
            Item("note", nestedNoteId),
            Item("note", unrelatedNoteId),
        ]);

        selection.ToggleFolder(
            parentId,
            Scope([parentId.ToString("D"), childId.ToString("D")], [nestedNoteId.ToString("D")]));

        Assert.Equal(
            [("note", unrelatedNoteId), ("folder", parentId)],
            selection.Items.Select(item => (item.Kind, Guid.Parse(item.Id))));
    }

    [Fact]
    public void ANoteUnderASelectedFolderCannotBeAddedAsASecondRoot()
    {
        var folderId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var selection = new NativeNoteBulkSelection();
        selection.Load([Item("folder", folderId)]);

        selection.ToggleNote(noteId, [folderId]);

        Assert.Single(selection.Items);
        Assert.True(selection.Contains("folder", folderId));
        Assert.False(selection.Contains("note", noteId));
    }

    [Fact]
    public void AServerNormalizedFolderKeepsSearchResultNotesCovered()
    {
        var folderId = Guid.NewGuid();
        var nestedFolderId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var selection = new NativeNoteBulkSelection();
        selection.ReplaceRoots(
        [
            new NativeNoteBulkPreviewItemDto
            {
                FolderCount = 2,
                Id = folderId.ToString("D"),
                Kind = "folder",
                Members =
                [
                    Member("folder", nestedFolderId),
                    Member("note", noteId),
                ],
                Name = "父文件夹",
                NoteCount = 1,
                Path = [],
                Status = NativeNoteBulkPreviewStatus.ready,
            },
        ]);

        selection.ToggleNote(noteId, []);

        Assert.True(selection.IsCoveredBySelectedFolder("note", noteId));
        Assert.True(selection.Contains("folder", folderId));
        Assert.False(selection.Contains("note", noteId));
        Assert.Single(selection.Items);
    }

    [Fact]
    public void RestoringSelectionRetainsExpandedFolderCoverage()
    {
        var folderId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var selection = new NativeNoteBulkSelection();
        selection.ToggleFolder(
            folderId,
            Scope([folderId.ToString("D")], [noteId.ToString("D")]));
        var beforeChange = selection.Clone();

        selection.Remove([("folder", folderId)]);
        selection.RestoreFrom(beforeChange);

        Assert.True(selection.IsCoveredBySelectedFolder("note", noteId));
        Assert.True(selection.Contains("folder", folderId));
    }

    [Fact]
    public void ReplacingPersistedRootsRetainsCoverageForRootsStillSelected()
    {
        var folderId = Guid.NewGuid();
        var nestedNoteId = Guid.NewGuid();
        var unrelatedNoteId = Guid.NewGuid();
        var selection = new NativeNoteBulkSelection();
        selection.ToggleFolder(
            folderId,
            Scope([folderId.ToString("D")], [nestedNoteId.ToString("D")]));
        selection.ToggleNote(unrelatedNoteId, []);

        selection.ReplaceItemsPreservingCoverage([Item("folder", folderId)]);

        Assert.True(selection.IsCoveredBySelectedFolder("note", nestedNoteId));
        Assert.False(selection.Contains("note", unrelatedNoteId));
    }

    [Fact]
    public void RemovingCompletedRootsKeepsCoverageForRemainingFolders()
    {
        var completedNoteId = Guid.NewGuid();
        var remainingFolderId = Guid.NewGuid();
        var nestedNoteId = Guid.NewGuid();
        var selection = new NativeNoteBulkSelection();
        selection.ReplaceRoots(
        [
            PreviewItem("note", completedNoteId),
            new NativeNoteBulkPreviewItemDto
            {
                FolderCount = 1,
                Id = remainingFolderId.ToString("D"),
                Kind = "folder",
                Members = [Member("note", nestedNoteId)],
                Name = "保留文件夹",
                NoteCount = 1,
                Path = [],
                Status = NativeNoteBulkPreviewStatus.ready,
            },
        ]);

        selection.Remove([("note", completedNoteId)]);
        var restored = new NativeNoteBulkSelection();
        restored.Load(selection.Snapshot(), selection.SnapshotCoverage());

        Assert.True(restored.Contains("folder", remainingFolderId));
        Assert.True(restored.IsCoveredBySelectedFolder("note", nestedNoteId));
        Assert.Single(restored.Items);
    }

    [Fact]
    public void PersistedSelectionCoverageKeepsSearchResultsCoveredAfterRestart()
    {
        var folderId = Guid.NewGuid();
        var nestedFolderId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var selection = new NativeNoteBulkSelection();
        selection.ReplaceRoots(
        [
            new NativeNoteBulkPreviewItemDto
            {
                FolderCount = 2,
                Id = folderId.ToString("D"),
                Kind = "folder",
                Members = [Member("folder", nestedFolderId), Member("note", noteId)],
                Name = "父文件夹",
                NoteCount = 1,
                Path = [],
                Status = NativeNoteBulkPreviewStatus.ready,
            },
        ]);

        var restored = new NativeNoteBulkSelection();
        restored.Load(selection.Snapshot(), selection.SnapshotCoverage());

        Assert.True(restored.IsCoveredBySelectedFolder("note", noteId));
        Assert.True(restored.IsCoveredBySelectedFolder("folder", nestedFolderId));
        Assert.Single(restored.Items);
    }

    [Fact]
    public void ReplacingRootsUsesServerNormalizedFolderAndNoteIdentities()
    {
        var folderId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var selection = new NativeNoteBulkSelection();
        selection.Load([Item("note", Guid.NewGuid())]);

        selection.ReplaceRoots(
        [
            PreviewItem("folder", folderId),
            PreviewItem("note", noteId),
        ]);

        Assert.Equal(
            [("folder", folderId), ("note", noteId)],
            selection.Items.Select(item => (item.Kind, Guid.Parse(item.Id))));
    }

    [Fact]
    public async Task WorkspacePersistsReceiptsPerServerAndAccount()
    {
        var root = Path.Combine(Path.GetTempPath(), "pim-note-bulk-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var account = new CloudNoteAccountScope("https://notes.example", "owner-a");
            var otherAccount = new CloudNoteAccountScope("https://notes.example", "owner-b");
            var otherServer = new CloudNoteAccountScope("https://other.example", "owner-a");
            var operationId = Guid.NewGuid();
            var attemptId = Guid.NewGuid();
            var noteId = Guid.NewGuid();
            var folderId = Guid.NewGuid();
            var state = new NativeNoteBulkWorkspaceState
            {
                Selection = [Item("folder", folderId)],
                SelectionCoverage =
                [
                    new NativeNoteBulkSelectionCoverage
                    {
                        Kind = "folder",
                        Id = folderId.ToString("D"),
                        Members = [Item("note", noteId)],
                    },
                ],
                Operation = new NativeNoteBulkOperationState
                {
                    Action = "recycle",
                    OperationId = operationId.ToString("D"),
                    Attempts =
                    [
                        new NativeNoteBulkAttemptState
                        {
                            Request = new NativeNoteBulkExecuteRequest
                            {
                                Action = "recycle",
                                AttemptId = attemptId.ToString("D"),
                                Items = [Item("note", noteId)],
                                OperationId = operationId.ToString("D"),
                                PreviewToken = string.Empty,
                            },
                            Receipt = new NativeNoteBulkReceiptDto
                            {
                                AttemptId = attemptId.ToString("D"),
                                Items =
                                [
                                    new NativeNoteBulkResultDto
                                    {
                                        Id = noteId.ToString("D"),
                                        Kind = "note",
                                        Status = NativeNoteBulkResultStatus.failed,
                                    },
                                ],
                                OperationId = operationId.ToString("D"),
                                RecordedAt = DateTimeOffset.UtcNow,
                                Status = NativeNoteBulkReceiptStatus.completed,
                            },
                        },
                    ],
                },
            };
            var store = new NativeNoteBulkWorkspaceStore(root);

            await store.SaveAsync(account, state);

            var restored = await store.LoadAsync(account);
            var isolated = await store.LoadAsync(otherAccount);
            var isolatedServer = await store.LoadAsync(otherServer);
            Assert.Equal(folderId.ToString("D"), Assert.Single(restored.Selection).Id);
            var restoredCoverage = Assert.Single(restored.SelectionCoverage);
            var restoredSelection = new NativeNoteBulkSelection();
            restoredSelection.Load(restored.Selection, restored.SelectionCoverage);
            Assert.Equal(folderId.ToString("D"), restoredCoverage.Id);
            Assert.True(restoredSelection.IsCoveredBySelectedFolder("note", noteId));
            Assert.Equal(operationId.ToString("D"), restored.Operation?.OperationId);
            var receipt = Assert.Single(restored.Operation!.Attempts).Receipt!;
            Assert.Equal(NativeNoteBulkReceiptStatus.completed, receipt.Status);
            Assert.Equal(NativeNoteBulkResultStatus.failed, Assert.Single(receipt.Items).Status);
            Assert.Empty(isolated.Selection);
            Assert.Null(isolated.Operation);
            Assert.Empty(isolatedServer.Selection);
            Assert.Null(isolatedServer.Operation);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task WorkspacePersistsAnUnconfirmedAttemptWithoutThePreviewToken()
    {
        var root = Path.Combine(Path.GetTempPath(), "pim-note-bulk-pending-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var account = new CloudNoteAccountScope("https://notes.example", "owner-a");
            var operationId = Guid.NewGuid();
            var attemptId = Guid.NewGuid();
            var noteId = Guid.NewGuid();
            var state = new NativeNoteBulkWorkspaceState
            {
                Operation = new NativeNoteBulkOperationState
                {
                    Action = "recycle",
                    OperationId = operationId.ToString("D"),
                    Attempts =
                    [
                        new NativeNoteBulkAttemptState
                        {
                            LookupState = "pending",
                            Request = new NativeNoteBulkExecuteRequest
                            {
                                Action = "recycle",
                                AttemptId = attemptId.ToString("D"),
                                Items = [Item("note", noteId)],
                                OperationId = operationId.ToString("D"),
                                PreviewToken = string.Empty,
                            },
                        },
                    ],
                },
            };
            var store = new NativeNoteBulkWorkspaceStore(root);

            await store.SaveAsync(account, state);

            var restored = await store.LoadAsync(account);
            var operation = restored.Operation!;
            var attempt = Assert.Single(operation.Attempts);
            Assert.Equal(operationId.ToString("D"), operation.OperationId);
            Assert.Equal(attemptId.ToString("D"), attempt.Request.AttemptId);
            Assert.Equal(string.Empty, attempt.Request.PreviewToken);
            Assert.Null(attempt.Receipt);
            Assert.Equal("pending", attempt.LookupState);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static NativeNoteBulkItem Item(string kind, Guid id)
        => new() { Kind = kind, Id = id.ToString("D") };

    private static NativeNoteBulkPreviewItemDto PreviewItem(string kind, Guid id)
        => new()
        {
            FolderCount = kind == "folder" ? 1 : 0,
            Id = id.ToString("D"),
            Kind = kind,
            Members = [],
            Name = "测试项目",
            NoteCount = kind == "note" ? 1 : 0,
            Path = [],
            Status = NativeNoteBulkPreviewStatus.ready,
        };

    private static NativeNoteBulkMemberDto Member(string kind, Guid id)
        => new()
        {
            Id = id.ToString("D"),
            Kind = kind,
            Name = "子项",
            Path = [],
        };

    private static NativeNoteBulkScopeDto Scope(IReadOnlyList<string> folderIds, IReadOnlyList<string> noteIds)
        => new() { FolderIds = folderIds.ToList(), NoteIds = noteIds.ToList() };
}
