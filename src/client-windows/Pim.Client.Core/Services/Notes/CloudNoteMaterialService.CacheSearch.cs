using Pim.Client.Core.Contract;

namespace Pim.Client.Core.Services.Notes;

public sealed record CloudNoteCacheSearchHit(
    Guid LocalNoteId,
    SearchResult Item,
    bool IsPending,
    bool HasConflict);

public sealed record CloudNoteCacheSearchPage(
    string Query,
    string Match,
    string Sort,
    int Page,
    int PageSize,
    int TotalCount,
    int TotalPages,
    IReadOnlyList<CloudNoteCacheSearchHit> Hits,
    CloudNoteAccountScope Account,
    long AccountGeneration)
{
    public IReadOnlyList<SearchResult> Items => Hits.Select(hit => hit.Item).ToArray();
}

public sealed record CloudNoteSearchOverlay(
    IReadOnlyList<CloudNoteCacheSearchHit> MatchingPendingHits,
    IReadOnlyList<Guid> PendingServerNoteIds);

public sealed partial class CloudNoteMaterialService
{
    /// <summary>
    /// Searches the current owner's local cache without pretending it came from the
    /// server index. Only title and original-note text are cached here; derived
    /// server-only fields are deliberately not inferred.
    /// </summary>
    public async Task<CloudNoteCacheSearchPage> SearchLocalCacheAsync(
        string query,
        string match = "all",
        string sort = "relevance",
        int page = 1,
        int pageSize = 20,
        CancellationToken cancellationToken = default,
        IReadOnlyList<string>? noteFields = null)
    {
        ValidateSearchNoteFields(noteFields);
        using var operation = BeginOperation();
        var local = await _store.SearchCloudCacheAsync(
                operation.Account.ServerUrl,
                operation.Account.AccountId,
                query,
                match,
                sort,
                page,
                pageSize,
                cancellationToken: cancellationToken,
                noteFields: noteFields)
            .ConfigureAwait(false);
        RequireOperationCurrent(operation);
        var hits = local.Hits
            .Select(MapCacheHit)
            .ToArray();
        return new CloudNoteCacheSearchPage(
            query.Trim(),
            match,
            sort,
            page,
            pageSize,
            local.TotalCount,
            local.TotalPages,
            hits,
            operation.Account,
            operation.Generation);
    }

    public async Task<CloudNoteSearchOverlay> GetPendingSearchOverlayAsync(
        string query,
        string match = "all",
        string sort = "relevance",
        CancellationToken cancellationToken = default,
        IReadOnlyList<string>? noteFields = null)
    {
        ValidateSearchNoteFields(noteFields);
        using var operation = BeginOperation();
        var local = await _store.LoadCloudPendingSearchOverlayAsync(
                operation.Account.ServerUrl,
                operation.Account.AccountId,
                query,
                match,
                sort,
                cancellationToken: cancellationToken,
                noteFields: noteFields)
            .ConfigureAwait(false);
        RequireOperationCurrent(operation);
        return new CloudNoteSearchOverlay(
            local.MatchingPendingHits.Select(MapCacheHit).ToArray(),
            local.PendingServerNoteIds);
    }

    private static CloudNoteCacheSearchHit MapCacheHit(LocalNoteCloudCacheSearchHit hit)
        => new(
            hit.LocalNoteId,
            new SearchResult
            {
                CreatedAt = hit.CreatedAt,
                Domain = "note",
                FieldLocations = BuildFieldLocations(hit),
                Id = hit.ServerNoteId.ToString("D"),
                MatchedFields = hit.MatchedFields.ToList(),
                ModuleName = "notes",
                Score = 1,
                Snippet = hit.Snippet,
                SourceState = hit.HasConflict
                    ? "conflict"
                    : hit.IsPending
                        ? "pending"
                        : "local-cache",
                Title = hit.Title,
                Type = "note",
                UpdatedAt = hit.UpdatedAt,
                Url = $"/native-notes?note={hit.ServerNoteId:D}",
            },
            hit.IsPending,
            hit.HasConflict);

    private static List<SearchFieldLocation> BuildFieldLocations(
        LocalNoteCloudCacheSearchHit hit)
    {
        var fields = new List<SearchFieldLocation>(hit.MatchedFields.Count);
        foreach (var field in hit.MatchedFields)
        {
            fields.Add(field == "title"
                ? new SearchFieldLocation
                {
                    Field = "title",
                    Label = "标题",
                }
                : new SearchFieldLocation
                {
                    Field = "body",
                    Index = 1,
                    Label = "正文",
                });
        }
        if (fields.Count == 0)
        {
            fields.Add(new SearchFieldLocation
            {
                Field = "body",
                Index = 1,
                Label = "正文",
            });
        }

        return fields;
    }
}
