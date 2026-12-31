using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pim.Client.Core.Contract;

namespace Pim.Client.Core.Services.Notes;

/// <summary>Maintains an ordered, mixed folder and note selection by stable server identity.</summary>
public sealed class NativeNoteBulkSelection
{
    private readonly List<NativeNoteBulkItem> _items = [];
    private readonly Dictionary<(string Kind, Guid Id), HashSet<(string Kind, Guid Id)>> _membersByRoot = [];

    public IReadOnlyList<NativeNoteBulkItem> Items => _items;

    public bool Contains(string kind, Guid id)
        => _items.Any(item => item.Kind == kind && Guid.TryParse(item.Id, out var itemId) && itemId == id);

    public bool IsCoveredBySelectedFolder(string kind, Guid id)
    {
        var item = (kind, id);
        return _membersByRoot.Any(root =>
            root.Key.Kind == "folder"
            && root.Key != item
            && root.Value.Contains(item));
    }

    public void Load(
        IEnumerable<NativeNoteBulkItem>? items,
        IEnumerable<NativeNoteBulkSelectionCoverage>? coverage = null)
    {
        var snapshot = items?.ToList();
        _items.Clear();
        _membersByRoot.Clear();
        if (snapshot is null) return;
        foreach (var item in snapshot) Add(item.Kind, item.Id, item.NewName);
        foreach (var root in coverage ?? [])
        {
            if (!TryGetKey(root.Kind, root.Id, out var rootKey)
                || !_membersByRoot.ContainsKey(rootKey))
            {
                continue;
            }

            var members = new HashSet<(string Kind, Guid Id)> { rootKey };
            foreach (var member in root.Members ?? [])
            {
                if (TryGetKey(member.Kind, member.Id, out var memberKey))
                    members.Add(memberKey);
            }
            _membersByRoot[rootKey] = members;
        }
    }

    public void ReplaceItemsPreservingCoverage(IEnumerable<NativeNoteBulkItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var previousCoverage = _membersByRoot.ToDictionary(
            pair => pair.Key,
            pair => new HashSet<(string Kind, Guid Id)>(pair.Value));
        _items.Clear();
        _membersByRoot.Clear();
        foreach (var item in items)
        {
            Add(item.Kind, item.Id, item.NewName);
            if (Guid.TryParse(item.Id, out var id)
                && previousCoverage.TryGetValue((item.Kind, id), out var coverage))
            {
                _membersByRoot[(item.Kind, id)] = coverage;
            }
        }
    }

    public void MergeScope(NativeNoteBulkScopeDto scope)
    {
        foreach (var folderId in scope.FolderIds) Add("folder", folderId);
        foreach (var noteId in scope.NoteIds) Add("note", noteId);
    }

    public void ToggleNote(Guid noteId, IReadOnlyCollection<Guid> folderPath)
    {
        if (folderPath.Any(folderId => Contains("folder", folderId))
            || IsCoveredBySelectedFolder("note", noteId)) return;
        if (!Remove("note", noteId)) Add("note", noteId.ToString("D"));
    }

    /// <summary>Applies an authoritative subtree scope so a parent and its descendants cannot coexist.</summary>
    public void ToggleFolder(Guid folderId, NativeNoteBulkScopeDto subtree)
    {
        if (folderId == Guid.Empty) return;
        var alreadySelected = Contains("folder", folderId);
        var folderIds = subtree.FolderIds
            .Select(id => Guid.TryParse(id, out var parsed) ? parsed : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .ToHashSet();
        var noteIds = subtree.NoteIds
            .Select(id => Guid.TryParse(id, out var parsed) ? parsed : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .ToHashSet();
        folderIds.Add(folderId);
        _items.RemoveAll(item =>
            item.Kind == "folder" && Guid.TryParse(item.Id, out var parsedFolderId) && folderIds.Contains(parsedFolderId)
            || item.Kind == "note" && Guid.TryParse(item.Id, out var parsedNoteId) && noteIds.Contains(parsedNoteId));
        foreach (var root in _membersByRoot.Keys
                     .Where(root => root.Kind == "folder" && folderIds.Contains(root.Id)
                         || root.Kind == "note" && noteIds.Contains(root.Id))
                     .ToArray())
        {
            _membersByRoot.Remove(root);
        }

        if (alreadySelected) return;
        Add("folder", folderId.ToString("D"));
        var coverage = new HashSet<(string Kind, Guid Id)> { ("folder", folderId) };
        coverage.UnionWith(folderIds.Select(id => ("folder", id)));
        coverage.UnionWith(noteIds.Select(id => ("note", id)));
        _membersByRoot[("folder", folderId)] = coverage;
    }

    /// <summary>Replaces local roots with the hierarchy-normalized roots returned by the server.</summary>
    public void ReplaceRoots(IEnumerable<NativeNoteBulkPreviewItemDto> roots)
    {
        _items.Clear();
        _membersByRoot.Clear();
        foreach (var root in roots)
        {
            if (root.Kind is not ("folder" or "note")
                || !Guid.TryParse(root.Id, out var rootId)
                || rootId == Guid.Empty)
            {
                continue;
            }

            Add(root.Kind, root.Id);
            var rootKey = (root.Kind, rootId);
            var members = new HashSet<(string Kind, Guid Id)> { rootKey };
            foreach (var member in root.Members)
            {
                if (Guid.TryParse(member.Id, out var memberId) && memberId != Guid.Empty)
                    members.Add((member.Kind, memberId));
            }
            _membersByRoot[rootKey] = members;
        }
    }

    public void Remove(IEnumerable<(string Kind, Guid Id)> roots)
    {
        var keys = roots.ToHashSet();
        _items.RemoveAll(item => Guid.TryParse(item.Id, out var id) && keys.Contains((item.Kind, id)));
        foreach (var key in keys) _membersByRoot.Remove(key);
    }

    public List<NativeNoteBulkItem> Snapshot()
        => _items.Select(item => new NativeNoteBulkItem
        {
            Kind = item.Kind,
            Id = item.Id,
            NewName = item.NewName,
        }).ToList();

    public List<NativeNoteBulkSelectionCoverage> SnapshotCoverage()
    {
        var result = new List<NativeNoteBulkSelectionCoverage>();
        foreach (var item in _items)
        {
            if (!TryGetKey(item.Kind, item.Id, out var rootKey)) continue;
            var members = _membersByRoot.TryGetValue(rootKey, out var covered)
                ? covered
                : new HashSet<(string Kind, Guid Id)> { rootKey };
            result.Add(new NativeNoteBulkSelectionCoverage
            {
                Kind = item.Kind,
                Id = item.Id,
                Members = members
                    .OrderBy(member => member.Kind, StringComparer.Ordinal)
                    .ThenBy(member => member.Id)
                    .Select(member => new NativeNoteBulkItem
                    {
                        Kind = member.Kind,
                        Id = member.Id.ToString("D"),
                    })
                    .ToList(),
            });
        }
        return result;
    }

    public NativeNoteBulkSelection Clone()
    {
        var copy = new NativeNoteBulkSelection();
        copy._items.AddRange(Snapshot());
        foreach (var (root, members) in _membersByRoot)
            copy._membersByRoot[root] = new HashSet<(string Kind, Guid Id)>(members);
        return copy;
    }

    public void RestoreFrom(NativeNoteBulkSelection selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (ReferenceEquals(selection, this)) return;
        _items.Clear();
        _items.AddRange(selection.Snapshot());
        _membersByRoot.Clear();
        foreach (var (root, members) in selection._membersByRoot)
            _membersByRoot[root] = new HashSet<(string Kind, Guid Id)>(members);
    }

    private bool Remove(string kind, Guid id)
        => _items.RemoveAll(item => item.Kind == kind
            && Guid.TryParse(item.Id, out var itemId)
            && itemId == id) > 0;

    private void Add(string kind, string id, string? newName = null)
    {
        if (kind is not ("folder" or "note")
            || !Guid.TryParse(id, out var parsedId)
            || parsedId == Guid.Empty
            || Contains(kind, parsedId))
        {
            return;
        }

        _items.Add(new NativeNoteBulkItem
        {
            Kind = kind,
            Id = parsedId.ToString("D"),
            NewName = newName,
        });
        _membersByRoot[(kind, parsedId)] = [(kind, parsedId)];
    }

    private static bool TryGetKey(string kind, string id, out (string Kind, Guid Id) key)
    {
        if ((kind is "folder" or "note")
            && Guid.TryParse(id, out var parsedId)
            && parsedId != Guid.Empty)
        {
            key = (kind, parsedId);
            return true;
        }

        key = default;
        return false;
    }
}

public sealed class NativeNoteBulkSelectionCoverage
{
    public string Kind { get; set; } = string.Empty;
    public string Id { get; set; } = string.Empty;
    public List<NativeNoteBulkItem> Members { get; set; } = [];
}

public sealed class NativeNoteBulkAttemptState
{
    public required NativeNoteBulkExecuteRequest Request { get; init; }
    public NativeNoteBulkReceiptDto? Receipt { get; set; }
    public string? LookupState { get; set; }
    public string? LookupMessage { get; set; }
}

public sealed class NativeNoteBulkOperationState
{
    public required string Action { get; init; }
    public string? TargetFolderId { get; set; }
    public required string OperationId { get; init; }
    public List<NativeNoteBulkAttemptState> Attempts { get; init; } = [];
}

public sealed class NativeNoteBulkWorkspaceState
{
    public List<NativeNoteBulkItem> Selection { get; set; } = [];
    public List<NativeNoteBulkSelectionCoverage> SelectionCoverage { get; set; } = [];
    public NativeNoteBulkOperationState? Operation { get; set; }
}

/// <summary>Stores selection and interruption receipts per server/account without storing credentials.</summary>
public sealed class NativeNoteBulkWorkspaceStore
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> FileLocks = new(StringComparer.OrdinalIgnoreCase);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };
    private readonly string _root;

    public NativeNoteBulkWorkspaceStore(string root)
    {
        _root = Path.Combine(Path.GetFullPath(root), "native-note-bulk");
    }

    public async Task<NativeNoteBulkWorkspaceState> LoadAsync(
        CloudNoteAccountScope account,
        CancellationToken cancellationToken = default)
    {
        var path = StatePath(account);
        var fileLock = FileLocks.GetOrAdd(path, static _ => new SemaphoreSlim(1, 1));
        await fileLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(path)) return new NativeNoteBulkWorkspaceState();
            var json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<NativeNoteBulkWorkspaceState>(json, JsonOptions)
                ?? throw new InvalidDataException("批量笔记工作区文件为空。");
        }
        finally
        {
            fileLock.Release();
        }
    }

    public async Task SaveAsync(
        CloudNoteAccountScope account,
        NativeNoteBulkWorkspaceState state,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        var path = StatePath(account);
        var fileLock = FileLocks.GetOrAdd(path, static _ => new SemaphoreSlim(1, 1));
        await fileLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(_root);
            var json = JsonSerializer.Serialize(state, JsonOptions);
            await File.WriteAllTextAsync(temporaryPath, json, cancellationToken).ConfigureAwait(false);
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
            }
            finally
            {
                fileLock.Release();
            }
        }
    }

    private string StatePath(CloudNoteAccountScope account)
    {
        ArgumentNullException.ThrowIfNull(account);
        var identity = account.ServerUrl.TrimEnd('/').ToLowerInvariant() + ":" + account.AccountId;
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
        return Path.Combine(_root, digest + ".json");
    }
}
