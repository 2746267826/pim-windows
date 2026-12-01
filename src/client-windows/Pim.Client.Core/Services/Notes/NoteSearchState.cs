using Pim.Client.Core.Contract;

namespace Pim.Client.Core.Services.Notes;

public sealed record NoteSearchCriteria(string Query, string Match, string Sort, string? NoteFields = null)
{
    public const string DefaultNoteFields = "title,body,transcript,summary,overview,tags";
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
    private long _requestGeneration;

    public long RequestGeneration => _requestGeneration;
    public NoteSearchCriteria? Criteria { get; private set; }
    public CloudNoteAccountScope? Account { get; private set; }
    public long AccountGeneration { get; private set; }
    public IReadOnlyList<SearchResult> Items => _items;
    public int TotalCount { get; private set; }
    public int TotalPages { get; private set; }
    public int LastLoadedPage { get; private set; }
    public string? ResultSetRevision { get; private set; }
    public bool IsLoading { get; private set; }
    public CloudNoteSearchFailure? Failure { get; private set; }
    public string? ErrorCode { get; private set; }
    public string? CorrelationId { get; private set; }
    public string? ErrorMessage { get; private set; }
    public bool HasMore => TotalPages > LastLoadedPage;
    public bool RequiresRestart { get; private set; }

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
        Criteria = criteria;
        Account = account;
        AccountGeneration = accountGeneration;
        TotalCount = 0;
        TotalPages = 0;
        LastLoadedPage = 0;
        ResultSetRevision = null;
        RequiresRestart = false;
        IsLoading = true;
        Failure = null;
        ErrorCode = null;
        CorrelationId = null;
        ErrorMessage = null;
        return Interlocked.Increment(ref _requestGeneration);
    }

    public long BeginLoadMore()
    {
        if (Criteria is null || IsLoading || !HasMore || RequiresRestart)
        {
            throw new InvalidOperationException("当前没有可继续加载的搜索结果。");
        }

        IsLoading = true;
        Failure = null;
        ErrorCode = null;
        CorrelationId = null;
        ErrorMessage = null;
        return Interlocked.Increment(ref _requestGeneration);
    }

    public long Retry()
    {
        if (Criteria is null || IsLoading)
        {
            throw new InvalidOperationException("当前没有可重试的搜索结果。");
        }

        IsLoading = true;
        Failure = null;
        ErrorCode = null;
        CorrelationId = null;
        ErrorMessage = null;
        return Interlocked.Increment(ref _requestGeneration);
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
            return ApplyDomainFailure(failure);
        }
        if (page.TotalCount < _items.Count
            || page.TotalPages < 0
            || page.TotalPages != (page.TotalCount == 0
                ? 0
                : (int)Math.Ceiling(page.TotalCount / (double)page.PageSize)))
        {
            throw new InvalidDataException("服务器返回的搜索总数或总页数无效。");
        }

        foreach (var item in page.Items)
        {
            if (!Guid.TryParse(item.Id, out var noteId) || noteId == Guid.Empty)
            {
                throw new InvalidDataException("服务器返回了无效的笔记搜索命中。");
            }
            if (!_noteIds.Add(noteId))
            {
                continue;
            }

            _items.Add(item);
        }

        LastLoadedPage = page.Page;
        TotalCount = page.TotalCount;
        TotalPages = page.TotalPages;
        ResultSetRevision = page.ResultSetRevision;
        Failure = null;
        ErrorCode = null;
        CorrelationId = null;
        ErrorMessage = null;
        IsLoading = false;
        return true;
    }

    public bool ApplyRestart(
        long requestGeneration,
        IReadOnlyList<CloudNoteSearchPage> pages)
    {
        if (!IsCurrent(requestGeneration))
        {
            return false;
        }
        if (!RequiresRestart || Criteria is null || pages.Count == 0)
        {
            throw new InvalidOperationException("没有可重新读取的搜索结果。");
        }

        var replacement = new NoteSearchState();
        var replacementRequest = replacement.Begin(Criteria, Account, AccountGeneration);
        foreach (var page in pages)
        {
            replacement.Apply(replacementRequest, page);
            if (replacement.Failure is { } failure)
            {
                return ApplyDomainFailure(failure);
            }
        }

        _items.Clear();
        _items.AddRange(replacement.Items);
        _noteIds.Clear();
        _noteIds.UnionWith(replacement._noteIds);
        TotalCount = replacement.TotalCount;
        TotalPages = replacement.TotalPages;
        LastLoadedPage = replacement.LastLoadedPage;
        ResultSetRevision = replacement.ResultSetRevision;
        Failure = null;
        ErrorCode = null;
        CorrelationId = null;
        ErrorMessage = null;
        RequiresRestart = false;
        IsLoading = false;
        return true;
    }

    private bool ApplyDomainFailure(CloudNoteSearchFailure failure)
    {
        Failure = failure;
        RequiresRestart |= ResultSetRevision is not null && failure.Code == "40901";
        IsLoading = false;
        return true;
    }

    public bool Fail(
        long requestGeneration,
        string message,
        string? code = null,
        string? correlationId = null)
    {
        if (!IsCurrent(requestGeneration))
        {
            return false;
        }

        ErrorMessage = string.IsNullOrWhiteSpace(message) ? "搜索请求失败。" : message;
        ErrorCode = code;
        CorrelationId = correlationId;
        Failure = null;
        RequiresRestart |= ResultSetRevision is not null && code == "40901";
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
        Criteria = null;
        Account = null;
        AccountGeneration = 0;
        TotalCount = 0;
        TotalPages = 0;
        LastLoadedPage = 0;
        ResultSetRevision = null;
        RequiresRestart = false;
        IsLoading = false;
        Failure = null;
        ErrorCode = null;
        CorrelationId = null;
        ErrorMessage = null;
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
}
