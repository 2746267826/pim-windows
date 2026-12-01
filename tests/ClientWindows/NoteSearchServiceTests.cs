using System.Net;
using System.Text;
using System.Text.Json;
using Pim.Client.Core.Contract;
using Pim.Client.Core.Services;
using Pim.Client.Core.Services.Notes;
using Xunit;

namespace Pim.Client.Tests;

public sealed class NoteSearchServiceTests : IDisposable
{
    private const string AccountA =
        "11111111-1111-4111-8111-111111111111";
    private const string AccountB =
        "22222222-2222-4222-8222-222222222222";
    private const string NoteA =
        "33333333-3333-4333-8333-333333333333";
    private const string NoteB =
        "44444444-4444-4444-8444-444444444444";
    private const string VersionA =
        "55555555-5555-4555-8555-555555555555";

    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "pim-note-search-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task SearchUsesServerOwnedPagingAndKeepsFieldLocations()
    {
        const string fields = "title,body";
        var revision = new string('a', 64);
        var response = SearchEnvelope(
            page: 2,
            pageSize: 20,
            totalCount: 21,
            totalPages: 2,
            items:
            [
                NoteHit(
                    NoteA,
                    "梯度课堂",
                    "正文命中：梯度下降",
                    [
                        new SearchFieldLocation
                        {
                            Field = "body",
                            Label = "正文",
                            Index = 3,
                        },
                        new SearchFieldLocation
                        {
                            Field = "title",
                            Label = "标题",
                        },
                    ]),
            ],
            query: "梯度 学习率",
            match: "any",
            sort: "recent_edited");
        var data = Assert.IsType<GlobalSearchResult>(response.Data);
        data.NoteFields = fields;
        data.ResultSetRevision = revision;
        var handler = new SearchHandler(() => Json(response));
        var api = new ApiClient(() => handler);
        var service = Service(api, () => new CloudNoteAccountScope(
            "http://127.0.0.1:5858",
            AccountA));

        var page = await service.SearchNotesAsync(
            "  梯度 学习率  ",
            match: "any",
            sort: "recent_edited",
            page: 2,
            pageSize: 20,
            noteFields: fields,
            resultSetRevision: revision);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("/api/v1/search", request.AbsolutePath);
        Assert.Equal(
            "?q=%E6%A2%AF%E5%BA%A6%20%E5%AD%A6%E4%B9%A0%E7%8E%87&scope=note&match=any&sort=recent_edited&page=2&pageSize=20"
                + $"&noteFields=title%2Cbody&resultSetRevision={revision}",
            request.Query);
        Assert.Equal(2, page.Page);
        Assert.Equal(21, page.TotalCount);
        Assert.Equal(2, page.TotalPages);
        Assert.Equal(AccountA, page.Account.AccountId);
        Assert.Equal(service.AccountGeneration, page.AccountGeneration);
        Assert.Equal(revision, page.ResultSetRevision);
        Assert.Null(page.Failure);
        var hit = Assert.Single(page.Items);
        Assert.Equal(NoteA, hit.Id);
        Assert.Equal("body", hit.FieldLocations![0].Field);
        Assert.Equal(3, hit.FieldLocations[0].Index);
    }

    [Fact]
    public async Task SearchReturnsDomainFailureWithCorrelationWithoutInventingHits()
    {
        var failure = new SearchGroupFailure
        {
            Code = "50301",
            CorrelationId = "corr-a04-search",
            Message = "笔记搜索暂时不可用",
            Retryable = true,
        };
        var handler = new SearchHandler(() => Json(SearchEnvelope(
            page: 1,
            pageSize: 20,
            totalCount: 0,
            totalPages: 0,
            items: [],
            failure: failure)));
        var service = Service(
            new ApiClient(() => handler),
            () => new CloudNoteAccountScope("http://127.0.0.1:5858", AccountA));

        var page = await service.SearchNotesAsync("梯度");

        Assert.Empty(page.Items);
        Assert.NotNull(page.Failure);
        Assert.Equal("50301", page.Failure.Code);
        Assert.Equal("corr-a04-search", page.Failure.CorrelationId);
        Assert.True(page.Failure.Retryable);
    }

    [Fact]
    public async Task SearchRejectsAResponseThatDoesNotEchoRequestedFilters()
    {
        var handler = new SearchHandler(() => Json(SearchEnvelope(
            page: 1,
            pageSize: 20,
            totalCount: 1,
            totalPages: 1,
            items: [NoteHit(NoteA, "梯度课堂", "正文命中", [])],
            match: "all",
            sort: "relevance")));
        var service = Service(
            new ApiClient(() => handler),
            () => new CloudNoteAccountScope("http://127.0.0.1:5858", AccountA));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.SearchNotesAsync("梯度", match: "any", sort: "recent_edited"));
    }

    [Fact]
    public async Task SearchRejectsAFailureEnvelopeThatAlsoCarriesHits()
    {
        var handler = new SearchHandler(() => Json(SearchEnvelope(
            page: 1,
            pageSize: 20,
            totalCount: 1,
            totalPages: 1,
            items: [NoteHit(NoteA, "不应出现的命中", "伪造结果", [])],
            failure: new SearchGroupFailure
            {
                Code = "50301",
                CorrelationId = "corr-conflict",
                Message = "笔记搜索暂时不可用",
                Retryable = true,
            })));
        var service = Service(
            new ApiClient(() => handler),
            () => new CloudNoteAccountScope("http://127.0.0.1:5858", AccountA));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.SearchNotesAsync("梯度"));
    }

    [Fact]
    public async Task SearchRejectsLateResponseAfterAccountAndCredentialSwitch()
    {
        CloudNoteAccountScope account =
            new("http://127.0.0.1:5858", AccountA);
        var handler = new SearchHandler(() => Json(SearchEnvelope(
            page: 1,
            pageSize: 20,
            totalCount: 1,
            totalPages: 1,
            items: [NoteHit(NoteA, "账号 A", "不应出现", [])])));
        var api = new ApiClient(() => handler);
        handler.BeforeResponse = () =>
        {
            account = new CloudNoteAccountScope("http://127.0.0.1:5858", AccountB);
            api.SetAccessToken("new-account-token");
        };
        var service = Service(api, () => account);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.SearchNotesAsync("梯度"));
    }

    [Fact]
    public async Task CurrentSearchTargetValidatesOwnerAndCurrentVersion()
    {
        var handler = new SearchHandler(() => Json(CurrentVersionEnvelope()));
        var api = new ApiClient(() => handler);
        var account = new CloudNoteAccountScope("http://127.0.0.1:5858", AccountA);
        var service = Service(api, () => account);

        var target = await service.GetCurrentSearchTargetAsync(Guid.Parse(NoteA));

        Assert.Equal(Guid.Parse(NoteA), target.NoteId);
        Assert.Equal(Guid.Parse(VersionA), target.VersionId);
        Assert.Equal(account, target.Account);
        Assert.Equal(service.AccountGeneration, target.AccountGeneration);
        Assert.Equal(
            "/api/v1/native-notes/" + NoteA + "/current",
            Assert.Single(handler.Requests).AbsolutePath);

        account = new CloudNoteAccountScope("http://127.0.0.1:5858", AccountB);
        api.SetAccessToken("another-account-token");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.GetCurrentSearchTargetAsync(
                Guid.Parse(NoteA),
                expectedAccountScope: target.Account,
                expectedAccountGeneration: target.AccountGeneration));
    }

    [Fact]
    public async Task CurrentSearchTargetAcceptsScopeWithoutGeneration()
    {
        var handler = new SearchHandler(() => Json(CurrentVersionEnvelope()));
        var api = new ApiClient(() => handler);
        var account = new CloudNoteAccountScope("http://127.0.0.1:5858", AccountA);
        var service = Service(api, () => account);

        var target = await service.GetCurrentSearchTargetAsync(
            Guid.Parse(NoteA),
            expectedAccountScope: account);

        Assert.Equal(Guid.Parse(NoteA), target.NoteId);
        Assert.Equal(account, target.Account);
    }

    [Fact]
    public async Task CurrentSearchTargetRejectsUploadingVersion()
    {
        var handler = new SearchHandler(() => Json(CurrentVersionEnvelope(phase: "Uploading")));
        var service = Service(
            new ApiClient(() => handler),
            () => new CloudNoteAccountScope("http://127.0.0.1:5858", AccountA));

        await Assert.ThrowsAsync<InvalidDataException>(
            () => service.GetCurrentSearchTargetAsync(Guid.Parse(NoteA)));
    }

    [Fact]
    public void PagingStateDeduplicatesNotesAndPreservesLoadedResultsOnFailure()
    {
        var state = new NoteSearchState();
        var account = new CloudNoteAccountScope("http://127.0.0.1:5858", AccountA);
        var firstRequest = state.Begin(
            new NoteSearchCriteria("梯度", "all", "relevance"),
            account,
            7);

        Assert.True(state.Apply(
            firstRequest,
            SearchPage(
                page: 1,
                items:
                [
                    NoteHit(NoteA, "第一篇", "摘要 A", []),
                    NoteHit(NoteB, "第二篇", "摘要 B", []),
                ])));
        Assert.Equal(2, state.Items.Count);
        Assert.True(state.HasMore);

        var appendRequest = state.BeginLoadMore();
        Assert.True(state.Apply(
            appendRequest,
            SearchPage(
                page: 2,
                items:
                [
                    NoteHit(NoteB, "第二篇（重复）", "摘要 B", []),
                    NoteHit(
                        "66666666-6666-4666-8666-666666666666",
                        "第三篇",
                        "摘要 C",
                        []),
                ])));
        Assert.Equal(3, state.Items.Count);
        Assert.Equal(2, state.LastLoadedPage);
        Assert.True(state.HasMore);

        var failedRequest = state.BeginLoadMore();
        Assert.True(state.Fail(
            failedRequest,
            "分批加载超时",
            "50401",
            "corr-append"));
        Assert.Equal(3, state.Items.Count);
        Assert.Equal("分批加载超时", state.ErrorMessage);
        Assert.Equal("corr-append", state.CorrelationId);
    }

    [Fact]
    public void RestartReplacesAllPreviouslyLoadedPagesAfterResultSetConflict()
    {
        var state = new NoteSearchState();
        var account = new CloudNoteAccountScope("http://127.0.0.1:5858", AccountA);
        var request = state.Begin(
            new NoteSearchCriteria("梯度", "all", "recent_edited"),
            account,
            7);
        var oldRevision = new string('a', 64);
        Assert.True(state.Apply(
            request,
            SearchPage(
                page: 1,
                items: [NoteHit(NoteA, "旧第一篇", "旧摘要 A", [])],
                resultSetRevision: oldRevision)));
        var append = state.BeginLoadMore();
        Assert.True(state.Apply(
            append,
            SearchPage(
                page: 2,
                items: [NoteHit(NoteB, "旧第二篇", "旧摘要 B", [])],
                resultSetRevision: oldRevision)));

        var failedAppend = state.BeginLoadMore();
        Assert.True(state.Fail(failedAppend, "搜索结果已更新", "40901", "corr-revision"));
        Assert.True(state.RequiresRestart);
        Assert.Equal(2, state.Items.Count);

        var newRevision = new string('b', 64);
        var firstReplacementPage = SearchPage(
            page: 1,
            items: [NoteHit(NoteB, "新第一篇", "新摘要 B", [])],
            resultSetRevision: newRevision);
        var failure = new CloudNoteSearchFailure("50301", "第二页暂时不可用", "corr-restart", true);
        Assert.True(state.ApplyRestart(
            state.Retry(),
            [firstReplacementPage, SearchPage(2, []) with { Failure = failure }]));
        Assert.Equal(failure, state.Failure);
        Assert.Equal(new[] { NoteA, NoteB }, state.Items.Select(item => item.Id));
        Assert.Equal(oldRevision, state.ResultSetRevision);
        Assert.True(state.RequiresRestart);

        Assert.True(state.ApplyRestart(
            state.Retry(),
            [
                firstReplacementPage,
                SearchPage(
                    page: 2,
                    items:
                    [
                        NoteHit(NoteA, "新第二篇", "新摘要 A", []),
                        NoteHit("66666666-6666-4666-8666-666666666666", "新第三篇", "新摘要 C", []),
                    ],
                    resultSetRevision: newRevision),
            ]));

        Assert.Equal(
            new[] { NoteB, NoteA, "66666666-6666-4666-8666-666666666666" },
            state.Items.Select(item => item.Id));
        Assert.Equal(2, state.LastLoadedPage);
        Assert.True(state.HasMore);
        Assert.Equal(newRevision, state.ResultSetRevision);
        Assert.False(state.RequiresRestart);
        Assert.Null(state.ErrorMessage);
        Assert.Null(state.Failure);
    }

    [Fact]
    public void StaleResponseCannotReplaceANewerSearchOrAnotherAccount()
    {
        var state = new NoteSearchState();
        var account = new CloudNoteAccountScope("http://127.0.0.1:5858", AccountA);
        var first = state.Begin(
            new NoteSearchCriteria("旧查询", "all", "relevance"),
            account,
            3);
        var second = state.Begin(
            new NoteSearchCriteria("新查询", "all", "relevance"),
            account,
            4);

        Assert.False(state.Apply(
            first,
            SearchPage(
                page: 1,
                accountGeneration: 4,
                items: [NoteHit(NoteA, "旧结果", "旧摘要", [])])));
        Assert.True(state.Apply(
            second,
            SearchPage(
                page: 1,
                accountGeneration: 4,
                items: [NoteHit(NoteB, "新结果", "新摘要", [])])));
        Assert.Equal("新结果", Assert.Single(state.Items).Title);

        var otherAccountRequest = state.Begin(
            new NoteSearchCriteria("另一账号查询", "all", "relevance"),
            account,
            4);
        Assert.Throws<InvalidOperationException>(() => state.Apply(
            otherAccountRequest,
            SearchPage(
                page: 1,
                items: [],
                account: new CloudNoteAccountScope(
                    "http://127.0.0.1:5858",
                    AccountB))));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private CloudNoteMaterialService Service(
        ApiClient api,
        Func<CloudNoteAccountScope?> accountProvider)
        => new(api, new LocalNoteStore(_root), accountProvider);

    private static CloudNoteSearchPage SearchPage(
        int page,
        IReadOnlyList<SearchResult> items,
        CloudNoteAccountScope? account = null,
        long accountGeneration = 7,
        string? resultSetRevision = null)
        => new(
            "梯度",
            "all",
            "relevance",
            page,
            20,
            45,
            3,
            DateTimeOffset.Parse("2026-11-25T00:00:00Z"),
            items,
            null,
            account ?? new CloudNoteAccountScope("http://127.0.0.1:5858", AccountA),
            accountGeneration,
            resultSetRevision);

    private static GlobalSearchResultApiResponse SearchEnvelope(
        int page,
        int pageSize,
        int totalCount,
        int totalPages,
        IReadOnlyList<SearchResult> items,
        SearchGroupFailure? failure = null,
        string query = "梯度",
        string match = "all",
        string sort = "relevance")
    {
        var group = new SearchGroup
        {
            Domain = "note",
            Failure = failure,
            Items = items.ToList(),
            Label = "笔记",
            TotalCount = totalCount,
        };
        return new GlobalSearchResultApiResponse
        {
            Code = 0,
            Data = new GlobalSearchResult
            {
                GeneratedAt = DateTimeOffset.Parse("2026-11-25T00:00:00Z"),
                Groups = [group],
                Items = items.ToList(),
                Match = match,
                Page = page,
                PageSize = pageSize,
                Query = query,
                Scope = "note",
                Sort = sort,
                TotalCount = totalCount,
                TotalPages = totalPages,
            },
            Message = "ok",
            Timestamp = DateTimeOffset.Parse("2026-11-25T00:00:00Z"),
        };
    }

    private static SearchResult NoteHit(
        string id,
        string title,
        string snippet,
        IReadOnlyList<SearchFieldLocation> locations)
        => new()
        {
            Domain = "note",
            FieldLocations = locations.ToList(),
            Id = id,
            ModuleName = "notes",
            Snippet = snippet,
            Title = title,
            Type = "note",
            Url = $"/native-notes?note={id}",
        };

    private static NoteMaterialVersionDtoApiResponse CurrentVersionEnvelope(
        string phase = "Uploaded")
        => new()
        {
            Code = 0,
            Data = new NoteMaterialVersionDto
            {
                InputJson = "{}",
                ManifestJson = "{}",
                Upload = new NoteMaterialUploadDto
                {
                    BaseVersionId = null,
                    CreatedAt = DateTimeOffset.Parse("2026-11-25T00:00:00Z"),
                    CurrentVersionId = VersionA,
                    ExpiresAt = DateTimeOffset.Parse("2026-11-25T01:00:00Z"),
                    Files = [],
                    HasConflict = false,
                    IsCurrent = phase != "Uploading",
                    Limits = new NoteMaterialUploadLimitsDto
                    {
                        MaxFiles = 100,
                        MaxMetadataCharacters = 8_388_608,
                        MaxPendingVersions = 20,
                        MaxUserReservedBytes = 64L * 1024 * 1024 * 1024,
                        MaxVersionBytes = 64L * 1024 * 1024 * 1024,
                        MaxVersionsPerUser = 10_000,
                        PartSizeBytes = 1_048_576,
                        UploadExpiryHours = 24,
                    },
                    NoteId = NoteA,
                    Phase = phase,
                    VersionId = VersionA,
                },
            },
            Message = "ok",
            Timestamp = DateTimeOffset.Parse("2026-11-25T00:00:00Z"),
        };

    private static HttpResponseMessage Json<T>(T value)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(
                    value,
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                Encoding.UTF8,
                "application/json"),
        };

    private sealed class SearchHandler(Func<HttpResponseMessage> responseFactory)
        : HttpMessageHandler
    {
        public List<(string AbsolutePath, string Query)> Requests { get; } = [];
        public Action? BeforeResponse { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add((
                request.RequestUri!.AbsolutePath,
                request.RequestUri.Query));
            BeforeResponse?.Invoke();
            return Task.FromResult(responseFactory());
        }
    }
}
