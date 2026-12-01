namespace Pim.Client.Core.Services.Notes;

public sealed record LocalNoteCloudCacheSearchHit(
    Guid LocalNoteId,
    Guid ServerNoteId,
    string Title,
    string Snippet,
    DateTimeOffset CreatedAt,
    DateTimeOffset? UpdatedAt,
    bool IsPending,
    bool HasConflict,
    IReadOnlyList<string> MatchedFields);

public sealed record LocalNoteCloudCacheSearchResult(
    IReadOnlyList<LocalNoteCloudCacheSearchHit> Hits,
    int TotalCount,
    int TotalPages);

public sealed record LocalNoteCloudSearchOverlay(
    IReadOnlyList<LocalNoteCloudCacheSearchHit> MatchingPendingHits,
    IReadOnlyList<Guid> PendingServerNoteIds);

public sealed partial class LocalNoteStore
{
    /// <summary>
    /// Searches only the local projections explicitly owned by this server/account.
    /// The cache currently contains the locally stored title and original note text;
    /// derived server-only fields are not implied to be cached.
    /// </summary>
    public async Task<LocalNoteCloudCacheSearchResult> SearchCloudCacheAsync(
        string serverUrl,
        string accountId,
        string query,
        string match,
        string sort,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default,
        string? noteFields = null)
    {
        if (string.IsNullOrWhiteSpace(serverUrl))
        {
            throw new ArgumentException("服务器地址不能为空。", nameof(serverUrl));
        }
        if (string.IsNullOrWhiteSpace(accountId))
        {
            throw new ArgumentException("账号标识不能为空。", nameof(accountId));
        }
        var normalizedQuery = query?.Trim() ?? string.Empty;
        if (normalizedQuery.Length == 0 || normalizedQuery.Length > 200)
        {
            throw new ArgumentOutOfRangeException(nameof(query), "搜索关键词长度应为 1 到 200。");
        }
        if (match is not ("all" or "any"))
        {
            throw new ArgumentOutOfRangeException(nameof(match));
        }
        if (sort is not ("relevance" or "recent_edited" or "recent_created"))
        {
            throw new ArgumentOutOfRangeException(nameof(sort));
        }
        if (page < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(page));
        }
        if (pageSize is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize));
        }

        var terms = normalizedQuery
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (terms.Length == 0)
        {
            throw new ArgumentException("搜索关键词不能为空。", nameof(query));
        }
        var (searchTitle, searchBody) = ResolveLocalSearchFields(noteFields);
        if (!searchTitle && !searchBody)
        {
            return new LocalNoteCloudCacheSearchResult([], 0, 0);
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureDirectoriesLocked();
            var bindings = (await ReadCloudBindingsLockedAsync(cancellationToken))
                .Where(binding =>
                    string.Equals(binding.ServerUrl, serverUrl, StringComparison.Ordinal)
                    && string.Equals(binding.AccountId, accountId, StringComparison.Ordinal))
                .ToDictionary(binding => binding.NoteId);
            var candidates = new List<CacheCandidate>();
            foreach (var notePath in EnumerateNoteMetadataPathsLocked())
            {
                cancellationToken.ThrowIfCancellationRequested();
                LocalNoteDocument note;
                try
                {
                    note = await ReadJsonAsync<LocalNoteDocument>(notePath, cancellationToken);
                    var pathNoteId = TryReadNoteIdFromPath(notePath);
                    if (note.NoteId == Guid.Empty
                        || pathNoteId != note.NoteId
                        || note.SchemaVersion != SchemaVersion
                        || note.CurrentVersionId == Guid.Empty
                        || string.IsNullOrWhiteSpace(note.Title)
                        || note.Markdown is null
                        || note.Materials is null
                        || !File.Exists(VersionPathLocked(note.NoteId, note.CurrentVersionId)))
                    {
                        continue;
                    }

                    var version = await ReadJsonAsync<LocalNoteVersion>(
                        VersionPathLocked(note.NoteId, note.CurrentVersionId),
                        cancellationToken);
                    if (version.NoteId != note.NoteId
                        || version.VersionId != note.CurrentVersionId
                        || version.SchemaVersion != SchemaVersion)
                    {
                        continue;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (
                    ex is IOException
                        or System.Text.Json.JsonException
                        or LocalNoteStoreException)
                {
                    // A damaged cache entry cannot prove ownership. Do not surface
                    // it under whichever account happens to be active.
                    continue;
                }

                var binding = bindings.GetValueOrDefault(note.NoteId);
                if (!TryResolveCloudOwnedServerNote(
                        note,
                        binding,
                        serverUrl,
                        accountId,
                        out var serverNoteId))
                {
                    continue;
                }

                var title = searchTitle ? note.Title : string.Empty;
                var body = searchBody ? note.Markdown : string.Empty;
                var titleMatches = MatchField(title, terms, match);
                var bodyMatches = MatchField(body, terms, match);
                var allTermsPresent = terms.All(term =>
                    title.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || body.Contains(term, StringComparison.OrdinalIgnoreCase));
                if (match == "all" ? !allTermsPresent : !titleMatches && !bodyMatches)
                {
                    continue;
                }

                var matchedFields = new List<string>(2);
                if (titleMatches)
                {
                    matchedFields.Add("title");
                }
                if (bodyMatches)
                {
                    matchedFields.Add("body");
                }
                var isPending = binding is not null
                    && (binding.LastVersionId != note.CurrentVersionId
                        || binding.Phase is "Uploading" or "Failed" or "Cancelled" or "Conflict");
                var hasConflict = binding is not null
                    && (binding.HasConflict
                        || string.Equals(binding.Phase, "Conflict", StringComparison.OrdinalIgnoreCase));
                candidates.Add(new CacheCandidate(
                    new LocalNoteCloudCacheSearchHit(
                        note.NoteId,
                        serverNoteId,
                        note.Title,
                        BuildPreview(note.Markdown),
                        note.CreatedAt,
                        note.UpdatedAt,
                        isPending,
                        hasConflict,
                        matchedFields),
                    titleMatches));
            }

            var ordered = sort switch
            {
                "recent_created" => candidates
                    .OrderByDescending(candidate => candidate.Hit.CreatedAt)
                    .ThenByDescending(candidate => candidate.Hit.UpdatedAt),
                "recent_edited" => candidates
                    .OrderByDescending(candidate => candidate.Hit.UpdatedAt ?? candidate.Hit.CreatedAt),
                _ => candidates
                    .OrderByDescending(candidate => candidate.TitleMatched)
                    .ThenByDescending(candidate => candidate.Hit.UpdatedAt ?? candidate.Hit.CreatedAt),
            };
            var all = ordered
                .ThenBy(candidate => candidate.Hit.ServerNoteId)
                .ThenBy(candidate => candidate.Hit.LocalNoteId)
                .ToArray();
            var totalCount = all.Length;
            var totalPages = totalCount == 0
                ? 0
                : (int)Math.Ceiling(totalCount / (double)pageSize);
            var pageHits = all
                .Skip(checked((page - 1) * pageSize))
                .Take(pageSize)
                .Select(candidate => candidate.Hit)
                .ToArray();
            return new LocalNoteCloudCacheSearchResult(pageHits, totalCount, totalPages);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Supplies the current device's pending/conflict view for an online search.
    /// The server's row for any note in <see cref="LocalNoteCloudSearchOverlay.PendingServerNoteIds"/>
    /// must be replaced, so old server text cannot satisfy a query that the current
    /// local draft no longer matches.
    /// </summary>
    public async Task<LocalNoteCloudSearchOverlay> LoadCloudPendingSearchOverlayAsync(
        string serverUrl,
        string accountId,
        string query,
        string match,
        string sort,
        CancellationToken cancellationToken = default,
        string? noteFields = null)
    {
        if (string.IsNullOrWhiteSpace(serverUrl)
            || string.IsNullOrWhiteSpace(accountId))
        {
            throw new ArgumentException("服务器地址和账号标识不能为空。");
        }
        var terms = (query ?? string.Empty)
            .Trim()
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (terms.Length == 0 || query!.Trim().Length > 200)
        {
            throw new ArgumentOutOfRangeException(nameof(query));
        }
        if (match is not ("all" or "any"))
        {
            throw new ArgumentOutOfRangeException(nameof(match));
        }
        if (sort is not ("relevance" or "recent_edited" or "recent_created"))
        {
            throw new ArgumentOutOfRangeException(nameof(sort));
        }
        var (searchTitle, searchBody) = ResolveLocalSearchFields(noteFields);
        if (!searchTitle && !searchBody)
        {
            return new LocalNoteCloudSearchOverlay([], []);
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureDirectoriesLocked();
            var bindings = (await ReadCloudBindingsLockedAsync(cancellationToken))
                .Where(binding =>
                    string.Equals(binding.ServerUrl, serverUrl, StringComparison.Ordinal)
                    && string.Equals(binding.AccountId, accountId, StringComparison.Ordinal))
                .ToDictionary(binding => binding.NoteId);
            var pendingIds = new HashSet<Guid>();
            var candidates = new List<CacheCandidate>();
            foreach (var notePath in EnumerateNoteMetadataPathsLocked())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var note = await TryReadCacheDocumentLockedAsync(notePath, cancellationToken);
                if (note is null)
                {
                    continue;
                }

                var binding = bindings.GetValueOrDefault(note.NoteId);
                if (!TryResolveCloudOwnedServerNote(
                        note,
                        binding,
                        serverUrl,
                        accountId,
                        out var serverNoteId))
                {
                    continue;
                }

                var isPending = binding is not null
                    && (binding.LastVersionId != note.CurrentVersionId
                        || binding.Phase is "Uploading" or "Failed" or "Cancelled" or "Conflict");
                var hasConflict = binding is not null
                    && (binding.HasConflict
                        || string.Equals(binding.Phase, "Conflict", StringComparison.OrdinalIgnoreCase));
                if (!isPending && !hasConflict)
                {
                    continue;
                }

                pendingIds.Add(serverNoteId);
                var title = searchTitle ? note.Title : string.Empty;
                var body = searchBody ? note.Markdown : string.Empty;
                var titleMatches = MatchField(title, terms, match);
                var bodyMatches = MatchField(body, terms, match);
                var allTermsPresent = terms.All(term =>
                    title.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || body.Contains(term, StringComparison.OrdinalIgnoreCase));
                if (match == "all" ? !allTermsPresent : !titleMatches && !bodyMatches)
                {
                    continue;
                }

                var matchedFields = new List<string>(2);
                if (titleMatches)
                {
                    matchedFields.Add("title");
                }
                if (bodyMatches)
                {
                    matchedFields.Add("body");
                }
                candidates.Add(new CacheCandidate(
                    new LocalNoteCloudCacheSearchHit(
                        note.NoteId,
                        serverNoteId,
                        note.Title,
                        BuildPreview(note.Markdown),
                        note.CreatedAt,
                        note.UpdatedAt,
                        true,
                        hasConflict,
                        matchedFields),
                    titleMatches));
            }

            var ordered = sort switch
            {
                "recent_created" => candidates
                    .OrderByDescending(candidate => candidate.Hit.CreatedAt)
                    .ThenByDescending(candidate => candidate.Hit.UpdatedAt),
                "recent_edited" => candidates
                    .OrderByDescending(candidate => candidate.Hit.UpdatedAt ?? candidate.Hit.CreatedAt),
                _ => candidates
                    .OrderByDescending(candidate => candidate.TitleMatched)
                    .ThenByDescending(candidate => candidate.Hit.UpdatedAt ?? candidate.Hit.CreatedAt),
            };
            return new LocalNoteCloudSearchOverlay(
                ordered
                    .ThenBy(candidate => candidate.Hit.ServerNoteId)
                    .ThenBy(candidate => candidate.Hit.LocalNoteId)
                    .Select(candidate => candidate.Hit)
                    .ToArray(),
                pendingIds.OrderBy(id => id).ToArray());
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Resolves a server note only through an explicit binding or account/server
    /// provenance on the restored source. A same-named local copy owned by another
    /// account is never eligible, even when its edit time is newer.
    /// </summary>
    public async Task<Guid?> FindLocalNoteIdForCloudScopeAsync(
        Guid serverNoteId,
        string serverUrl,
        string accountId,
        CancellationToken cancellationToken = default)
    {
        if (serverNoteId == Guid.Empty)
        {
            throw new ArgumentException("服务器笔记身份不能为空。", nameof(serverNoteId));
        }
        if (string.IsNullOrWhiteSpace(serverUrl))
        {
            throw new ArgumentException("服务器地址不能为空。", nameof(serverUrl));
        }
        if (string.IsNullOrWhiteSpace(accountId))
        {
            throw new ArgumentException("账号标识不能为空。", nameof(accountId));
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureDirectoriesLocked();
            var allBindings = await ReadCloudBindingsLockedAsync(cancellationToken);
            var bindings = allBindings
                .Where(binding =>
                    string.Equals(binding.ServerUrl, serverUrl, StringComparison.Ordinal)
                    && string.Equals(binding.AccountId, accountId, StringComparison.Ordinal))
                .ToDictionary(binding => binding.NoteId);
            var boundNoteIds = allBindings
                .Select(binding => binding.NoteId)
                .ToHashSet();
            Guid? result = null;
            DateTimeOffset? newest = null;
            foreach (var notePath in EnumerateNoteMetadataPathsLocked())
            {
                cancellationToken.ThrowIfCancellationRequested();
                LocalNoteDocument note;
                try
                {
                    note = await ReadJsonAsync<LocalNoteDocument>(notePath, cancellationToken);
                }
                catch (Exception ex) when (
                    ex is IOException
                        or System.Text.Json.JsonException
                        or LocalNoteStoreException)
                {
                    continue;
                }

                var hasScopedOwner = TryResolveCloudOwnedServerNote(
                    note,
                    bindings.GetValueOrDefault(note.NoteId),
                    serverUrl,
                    accountId,
                    out var ownedServerNoteId);
                if (!hasScopedOwner)
                {
                    // Legacy uploads predate account bindings. A local note whose
                    // identity is exactly the server note id is still safe to open,
                    // but only when neither an explicit binding nor server restore
                    // provenance attributes it to some account.
                    var isUnownedLegacyUpload = note.ServerSource is null
                        && note.NoteId == serverNoteId
                        && !boundNoteIds.Contains(note.NoteId);
                    if (!isUnownedLegacyUpload)
                    {
                        continue;
                    }

                    ownedServerNoteId = note.NoteId;
                }
                if (ownedServerNoteId != serverNoteId)
                {
                    continue;
                }

                var editTime = note.UpdatedAt ?? note.CreatedAt;
                if (newest is null || editTime > newest)
                {
                    newest = editTime;
                    result = note.NoteId;
                }
            }

            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<LocalNoteDocument?> TryReadCacheDocumentLockedAsync(
        string notePath,
        CancellationToken cancellationToken)
    {
        try
        {
            var note = await ReadJsonAsync<LocalNoteDocument>(notePath, cancellationToken);
            var pathNoteId = TryReadNoteIdFromPath(notePath);
            if (note.NoteId == Guid.Empty
                || pathNoteId != note.NoteId
                || note.SchemaVersion != SchemaVersion
                || note.CurrentVersionId == Guid.Empty
                || string.IsNullOrWhiteSpace(note.Title)
                || note.Markdown is null
                || note.Materials is null
                || !File.Exists(VersionPathLocked(note.NoteId, note.CurrentVersionId)))
            {
                return null;
            }

            var version = await ReadJsonAsync<LocalNoteVersion>(
                VersionPathLocked(note.NoteId, note.CurrentVersionId),
                cancellationToken);
            return version.NoteId == note.NoteId
                   && version.VersionId == note.CurrentVersionId
                   && version.SchemaVersion == SchemaVersion
                ? note
                : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (
            ex is IOException
                or System.Text.Json.JsonException
                or LocalNoteStoreException)
        {
            return null;
        }
    }

    private static bool TryResolveCloudOwnedServerNote(
        LocalNoteDocument note,
        LocalNoteCloudBinding? binding,
        string serverUrl,
        string accountId,
        out Guid serverNoteId)
    {
        serverNoteId = default;
        if (note.ServerSource is { } source)
        {
            var hasProvenance = !string.IsNullOrWhiteSpace(source.ServerUrl)
                || !string.IsNullOrWhiteSpace(source.AccountId);
            if (hasProvenance)
            {
                if (!string.Equals(source.ServerUrl, serverUrl, StringComparison.Ordinal)
                    || !string.Equals(source.AccountId, accountId, StringComparison.Ordinal))
                {
                    return false;
                }
            }
            else if (binding is null)
            {
                // Legacy restored copies did not record an owner. Treating them as
                // belonging to whichever account is active would leak across accounts.
                return false;
            }

            serverNoteId = source.SourceNoteId;
            return serverNoteId != Guid.Empty;
        }

        if (binding is null)
        {
            return false;
        }
        serverNoteId = note.NoteId;
        return true;
    }

    private static (bool Title, bool Body) ResolveLocalSearchFields(string? noteFields)
    {
        if (noteFields is null)
        {
            return (true, true);
        }

        var fields = noteFields.Split(',', StringSplitOptions.TrimEntries);
        return (fields.Contains("title", StringComparer.Ordinal), fields.Contains("body", StringComparer.Ordinal));
    }

    private static bool MatchField(
        string text,
        IReadOnlyList<string> terms,
        string match)
        => match == "all"
            ? terms.All(term => text.Contains(term, StringComparison.OrdinalIgnoreCase))
            : terms.Any(term => text.Contains(term, StringComparison.OrdinalIgnoreCase));

    private sealed record CacheCandidate(
        LocalNoteCloudCacheSearchHit Hit,
        bool TitleMatched);
}
