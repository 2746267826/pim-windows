using Pim.Client.Core.Contract;

namespace Pim.Client.Core.Services.Notes;

/// <summary>
/// The six server-owned note content fields. Order is the contract order used
/// by API #633; it must not be inferred from UI control order.
/// </summary>
public static class NoteSearchFields
{
    public const string Title = "title";
    public const string Body = "body";
    public const string Transcript = "transcript";
    public const string Summary = "summary";
    public const string Overview = "overview";
    public const string Tags = "tags";

    public static IReadOnlyList<string> All { get; } =
        [Title, Body, Transcript, Summary, Overview, Tags];

    public static bool IsAll(IReadOnlyCollection<string>? fields)
        => fields is not null
           && fields.Count == All.Count
           && All.All(field => fields.Contains(field, StringComparer.Ordinal));
}

public sealed record NoteSearchCriteria(string Query, string Match, string Sort)
{
    /// <summary>
    /// Explicitly selected content fields. Defaults to all six; an empty list
    /// must never be treated as "no parameter" and expanded to all.
    /// </summary>
    public IReadOnlyList<string> NoteFields { get; init; } = NoteSearchFields.All;
}

/// <summary>
/// Client-side paging state for the server-owned note search. It only merges
/// server responses and de-duplicates by note identity; matching, ordering and
/// page boundaries remain server decisions.
/// </summary>
public sealed class NoteSearchState
{
    private readonly List<SearchResult> _items = [];
    private readonly HashSet<Guid> _noteIds = [];
    private readonly HashSet<Guid> _pendingServerNoteIds = [];
    private readonly HashSet<Guid> _localMatchingPendingServerNoteIds = [];
    private readonly HashSet<Guid> _accountedPendingServerNoteIds = [];
    private int _pendingTotalAdjustment;
    private long _requestGeneration;

    public long RequestGeneration => _requestGeneration;
    public NoteSearchCriteria? Criteria { get; private set; }
    public CloudNoteAccountScope? Account { get; private set; }
    public long AccountGeneration { get; private set; }
    public IReadOnlyList<SearchResult> Items => _items;
    public int TotalCount { get; private set; }
    public int TotalPages { get; private set; }
    public int LastLoadedPage { get; private set; }
    public bool IsLoading { get; private set; }
    public bool RequiresRefresh { get; private set; }
    public CloudNoteSearchFailure? Failure { get; private set; }
    public string? ErrorCode { get; private set; }
    public string? ErrorHttpStatus { get; private set; }
    public string? CorrelationId { get; private set; }
    public string? ErrorMessage { get; private set; }
    public bool IsLocalCache { get; private set; }
    public int LocalCachePage { get; private set; }
    public int LocalCacheTotalPages { get; private set; }
    public string? LocalCacheFallbackMessage { get; private set; }
    public int LoadedPageCount => IsLocalCache ? LocalCachePage : LastLoadedPage;
    public bool HasMore => IsLocalCache
        ? LocalCachePage < LocalCacheTotalPages
        : TotalPages > LastLoadedPage;

    public long Begin(
        NoteSearchCriteria criteria,
        CloudNoteAccountScope? account,
        long accountGeneration)
    {
        if (string.IsNullOrWhiteSpace(criteria.Query))
        {
            throw new ArgumentException("搜索关键词不能为空。", nameof(criteria));
        }

        _items.Clear();
        _noteIds.Clear();
        _pendingServerNoteIds.Clear();
        _localMatchingPendingServerNoteIds.Clear();
        _accountedPendingServerNoteIds.Clear();
        _pendingTotalAdjustment = 0;
        Criteria = criteria;
        Account = account;
        AccountGeneration = accountGeneration;
        TotalCount = 0;
        TotalPages = 0;
        LastLoadedPage = 0;
        RequiresRefresh = false;
        ResetLocalCache();
        return BeginRequest();
    }

    public long BeginLoadMore()
    {
        if (Criteria is null || IsLoading || RequiresRefresh || !HasMore)
        {
            throw new InvalidOperationException("当前没有可继续加载的搜索结果。");
        }

        return BeginRequest();
    }

    public long BeginLocalCacheLoadMore()
    {
        if (Criteria is null || IsLoading || RequiresRefresh || !IsLocalCache || !HasMore)
        {
            throw new InvalidOperationException("当前没有可继续加载的本机缓存结果。");
        }

        return BeginRequest();
    }

    public long BeginRefresh()
    {
        if (Criteria is null)
        {
            throw new InvalidOperationException("当前没有可更新的搜索结果。");
        }

        RequiresRefresh = true;
        return BeginRequest();
    }

    public long Retry()
    {
        if (Criteria is null || IsLoading)
        {
            throw new InvalidOperationException("当前没有可重试的搜索结果。");
        }

        return BeginRequest();
    }

    private long BeginRequest()
    {
        IsLoading = true;
        ClearFailure();
        return Interlocked.Increment(ref _requestGeneration);
    }

    public bool ApplyRefresh(long requestGeneration, NoteSearchState refreshed)
    {
        if (!IsCurrent(requestGeneration))
        {
            return false;
        }
        if (!RequiresRefresh || Criteria != refreshed.Criteria
            || !refreshed.IsAccountCurrent(Account, AccountGeneration) || refreshed.IsLoading)
        {
            throw new InvalidOperationException("重读结果与当前的搜索条件或账号不一致。");
        }

        IsLoading = false;
        if (refreshed.Failure is { } failure)
        {
            Failure = failure;
            return true;
        }

        _items.Clear();
        _items.AddRange(refreshed._items);
        _noteIds.Clear();
        _noteIds.UnionWith(refreshed._noteIds);
        _pendingServerNoteIds.Clear();
        _pendingServerNoteIds.UnionWith(refreshed._pendingServerNoteIds);
        _localMatchingPendingServerNoteIds.Clear();
        _localMatchingPendingServerNoteIds.UnionWith(refreshed._localMatchingPendingServerNoteIds);
        _accountedPendingServerNoteIds.Clear();
        _accountedPendingServerNoteIds.UnionWith(refreshed._accountedPendingServerNoteIds);
        _pendingTotalAdjustment = refreshed._pendingTotalAdjustment;
        TotalCount = refreshed.TotalCount;
        TotalPages = refreshed.TotalPages;
        LastLoadedPage = refreshed.LastLoadedPage;
        IsLocalCache = refreshed.IsLocalCache;
        LocalCachePage = refreshed.LocalCachePage;
        LocalCacheTotalPages = refreshed.LocalCacheTotalPages;
        LocalCacheFallbackMessage = refreshed.LocalCacheFallbackMessage;
        RequiresRefresh = false;
        ClearFailure();
        return true;
    }

    public bool Apply(long requestGeneration, CloudNoteSearchPage page)
    {
        if (!IsCurrent(requestGeneration))
        {
            return false;
        }
        if (Account != page.Account || AccountGeneration != page.AccountGeneration)
        {
            throw new InvalidOperationException(
                "搜索结果所属的账号或服务器已切换；请刷新搜索结果后重试。");
        }
        if (page.Page != LastLoadedPage + 1)
        {
            throw new InvalidDataException("服务器返回的搜索页顺序不连续。");
        }
        if (page.Failure is { } failure)
        {
            Failure = failure;
            IsLoading = false;
            return true;
        }
        if (IsLocalCache && page.Page != 1)
        {
            throw new InvalidDataException("恢复联网后的搜索应从第一页重新开始。");
        }

        // A retry from the local cache replaces the cache rows with the server's
        // first page. Validate that page against the post-replacement row count,
        // otherwise a smaller live group would be rejected because the cached
        // rows happen to be more numerous.
        var existingServerRowCount = IsLocalCache ? 0 : _items.Count;
        if (page.TotalCount < existingServerRowCount
            || page.TotalPages < 0
            || page.TotalPages != (page.TotalCount == 0
                ? 0
                : (int)Math.Ceiling(page.TotalCount / (double)page.PageSize)))
        {
            throw new InvalidDataException("服务器返回的搜索总数或总页数无效。");
        }

        if (IsLocalCache)
        {
            _items.Clear();
            _noteIds.Clear();
            TotalCount = 0;
            TotalPages = 0;
            LastLoadedPage = 0;
            _localMatchingPendingServerNoteIds.Clear();
            _accountedPendingServerNoteIds.Clear();
            _pendingTotalAdjustment = 0;
            ResetLocalCache();
        }

        foreach (var item in page.Items)
        {
            if (!Guid.TryParse(item.Id, out var noteId) || noteId == Guid.Empty)
            {
                throw new InvalidDataException("服务器返回了无效的笔记搜索命中。");
            }
            if (_pendingServerNoteIds.Contains(noteId))
            {
                // A pending local version owns this note's query result. Its current
                // text was already evaluated by the page-one overlay. If the server
                // row for a non-matching local draft only appears on a later page,
                // withdraw its server count exactly once.
                if (_accountedPendingServerNoteIds.Add(noteId)
                    && !_localMatchingPendingServerNoteIds.Contains(noteId))
                {
                    _pendingTotalAdjustment--;
                }
                continue;
            }
            if (!_noteIds.Add(noteId))
            {
                var existing = _items.FirstOrDefault(candidate =>
                    string.Equals(candidate.Id, item.Id, StringComparison.Ordinal));
                if (existing is not null)
                {
                    MergeSearchSources(existing, item);
                }
                continue;
            }

            _items.Add(item);
        }

        LastLoadedPage = page.Page;
        TotalCount = Math.Max(
            _items.Count,
            page.TotalCount + _pendingTotalAdjustment);
        TotalPages = page.TotalPages;
        ClearFailure();
        IsLoading = false;
        return true;
    }

    private static void MergeSearchSources(SearchResult target, SearchResult incoming)
    {
        var locations = target.FieldLocations ?? [];
        var seen = locations
            .Select(location => (location.Field, location.Index, location.Label))
            .ToHashSet();
        foreach (var location in incoming.FieldLocations ?? [])
        {
            if (seen.Add((location.Field, location.Index, location.Label)))
            {
                locations.Add(location);
            }
        }
        target.FieldLocations = locations;

        var matchedFields = target.MatchedFields ?? [];
        foreach (var field in incoming.MatchedFields ?? [])
        {
            if (!matchedFields.Contains(field, StringComparer.Ordinal))
            {
                matchedFields.Add(field);
            }
        }
        target.MatchedFields = matchedFields;
    }

    public bool ApplyPendingOverlay(
        long requestGeneration,
        IReadOnlyList<SearchResult> matchingPendingHits,
        IReadOnlyCollection<Guid> pendingServerNoteIds)
    {
        if (!IsCurrent(requestGeneration))
        {
            return false;
        }

        var pendingIds = pendingServerNoteIds.ToHashSet();
        var localById = new Dictionary<Guid, SearchResult>();
        foreach (var item in matchingPendingHits)
        {
            if (!Guid.TryParse(item.Id, out var noteId) || noteId == Guid.Empty)
            {
                throw new InvalidDataException("本机待同步结果缺少有效的笔记身份。");
            }
            if (pendingIds.Contains(noteId))
            {
                localById[noteId] = item;
            }
        }
        var loadedServerIds = new HashSet<Guid>();
        foreach (var item in _items)
        {
            if (Guid.TryParse(item.Id, out var noteId) && noteId != Guid.Empty)
            {
                loadedServerIds.Add(noteId);
            }
        }

        // A pending note already present on a loaded server page is a same-identity
        // replacement: the server group total already counts it, so replacing the
        // row must not change TotalCount. A local-only pending hit may only increase
        // the total when every server match is already loaded; otherwise the pending
        // note could be sitting on an unloaded later page and adding it here would
        // double count the same identity.
        var localOnlyAdditions = localById.Keys.Count(noteId =>
            !loadedServerIds.Contains(noteId)
            && TotalCount <= loadedServerIds.Count);
        _localMatchingPendingServerNoteIds.Clear();
        _localMatchingPendingServerNoteIds.UnionWith(localById.Keys);

        var merged = new List<SearchResult>(_items.Count + localById.Count);
        var mergedIds = new HashSet<Guid>();
        var removedWithoutReplacement = 0;
        foreach (var item in _items)
        {
            Guid.TryParse(item.Id, out var noteId);
            if (pendingIds.Contains(noteId))
            {
                var hasLocalReplacement = localById.Remove(noteId, out var local);
                if (_accountedPendingServerNoteIds.Add(noteId)
                    && !hasLocalReplacement)
                {
                    // The server row is withdrawn and the current local draft does
                    // not match the query, so the effective group total decreases.
                    removedWithoutReplacement++;
                }
                if (hasLocalReplacement)
                {
                    merged.Add(local!);
                    mergedIds.Add(noteId);
                }
                continue;
            }
            if (mergedIds.Add(noteId))
            {
                merged.Add(item);
            }
        }
        foreach (var local in localById.Values)
        {
            Guid.TryParse(local.Id, out var noteId);
            if (mergedIds.Add(noteId))
            {
                merged.Add(local);
            }
        }

        _items.Clear();
        _items.AddRange(merged);
        _noteIds.Clear();
        _noteIds.UnionWith(mergedIds);
        _pendingServerNoteIds.Clear();
        _pendingServerNoteIds.UnionWith(pendingIds);
        _pendingTotalAdjustment += localOnlyAdditions - removedWithoutReplacement;
        TotalCount = Math.Max(
            mergedIds.Count,
            TotalCount + localOnlyAdditions - removedWithoutReplacement);
        IsLoading = false;
        ClearFailure();
        return true;
    }

    public bool ApplyLocalCache(
        long requestGeneration,
        CloudNoteAccountScope account,
        long accountGeneration,
        int page,
        int pageSize,
        int totalCount,
        int totalPages,
        IReadOnlyList<SearchResult> items,
        string fallbackMessage)
    {
        if (!IsCurrent(requestGeneration))
        {
            return false;
        }
        if (Account != account || AccountGeneration != accountGeneration)
        {
            throw new InvalidOperationException(
                "本机缓存搜索结果所属的账号或服务器已切换；请重新搜索。");
        }
        var expectedPage = page == 1
            ? 1
            : IsLocalCache
                ? LocalCachePage + 1
                : 1;
        if (page != expectedPage)
        {
            throw new InvalidDataException("本机缓存搜索页顺序不连续。");
        }
        if (pageSize is < 1 or > 100
            || totalCount < 0
            || totalPages < 0
            || totalPages != (totalCount == 0
                ? 0
                : (int)Math.Ceiling(totalCount / (double)pageSize)))
        {
            throw new InvalidDataException("本机缓存搜索总数或总页数无效。");
        }
        if (page == 1)
        {
            _items.Clear();
            _noteIds.Clear();
            _pendingServerNoteIds.Clear();
            _localMatchingPendingServerNoteIds.Clear();
            _accountedPendingServerNoteIds.Clear();
            _pendingTotalAdjustment = 0;
            LastLoadedPage = 0;
        }

        foreach (var item in items)
        {
            if (!Guid.TryParse(item.Id, out var noteId) || noteId == Guid.Empty)
            {
                throw new InvalidDataException("本机缓存返回了无效的笔记搜索命中。");
            }
            if (_noteIds.Add(noteId))
            {
                _items.Add(item);
            }
        }

        IsLocalCache = true;
        LocalCachePage = page;
        LocalCacheTotalPages = totalPages;
        LocalCacheFallbackMessage = string.IsNullOrWhiteSpace(fallbackMessage)
            ? null
            : fallbackMessage;
        TotalCount = totalCount;
        TotalPages = totalPages;
        IsLoading = false;
        ClearFailure();
        return true;
    }

    public bool Fail(
        long requestGeneration,
        string message,
        string? code = null,
        string? correlationId = null,
        string? httpStatus = null)
    {
        if (!IsCurrent(requestGeneration))
        {
            return false;
        }

        ErrorMessage = string.IsNullOrWhiteSpace(message) ? "搜索请求失败。" : message;
        ErrorCode = code;
        ErrorHttpStatus = httpStatus;
        CorrelationId = correlationId;
        Failure = null;
        IsLoading = false;
        return true;
    }

    public bool Invalidate()
    {
        if (Criteria is null)
        {
            return false;
        }

        _items.Clear();
        _noteIds.Clear();
        _pendingServerNoteIds.Clear();
        _localMatchingPendingServerNoteIds.Clear();
        _accountedPendingServerNoteIds.Clear();
        _pendingTotalAdjustment = 0;
        Criteria = null;
        Account = null;
        AccountGeneration = 0;
        TotalCount = 0;
        TotalPages = 0;
        LastLoadedPage = 0;
        IsLoading = false;
        RequiresRefresh = false;
        ClearFailure();
        ResetLocalCache();
        Interlocked.Increment(ref _requestGeneration);
        return true;
    }

    public bool IsCurrent(long requestGeneration)
        => requestGeneration == Interlocked.Read(ref _requestGeneration);

    public bool IsAccountCurrent(
        CloudNoteAccountScope? account,
        long accountGeneration)
        => Account is not null
           && Account == account
           && AccountGeneration == accountGeneration;

    private void ClearFailure()
    {
        Failure = null;
        ErrorCode = null;
        ErrorHttpStatus = null;
        CorrelationId = null;
        ErrorMessage = null;
    }

    private void ResetLocalCache()
    {
        IsLocalCache = false;
        LocalCachePage = 0;
        LocalCacheTotalPages = 0;
        LocalCacheFallbackMessage = null;
    }
}
