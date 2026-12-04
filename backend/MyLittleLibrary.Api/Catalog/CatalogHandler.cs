using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Raven.Client.Documents;
using Raven.Client.Exceptions;

public static class CatalogHandler
{
    public static async Task<Results<Ok<CatalogWork[]>, ValidationProblem, ProblemHttpResult>> SearchCatalog(
        string? q, ClaimsPrincipal user, OpenLibraryClient catalog, IDocumentStore store, CancellationToken ct)
    {
        var query = q?.Trim();
        if (string.IsNullOrEmpty(query) || query.Length > 200)
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["q"] = ["Enter a title, author, or ISBN (up to 200 characters)."] });

        CatalogWork[] works;
        try
        {
            works = Isbn.Normalize(query) is { } isbn ? await FindStoredWorks(isbn, store, ct) : [];
            if (works.Length == 0) works = await catalog.SearchAsync(query, ct);
        }
        catch (CatalogUnavailableException ex)
        {
            return TypedResults.Problem(title: ex.Message, statusCode: 503);
        }

        var states = await LoadWorkStatesAsync(works.Select(work => work.WorkId), user, store, ct);
        return TypedResults.Ok(works.Select(work =>
        {
            var state = states[work.WorkId];
            return work with { InLibrary = state.InLibrary, ReadingState = state.State };
        }).ToArray());
    }

    public static async Task<Results<Ok<CatalogEditionPage>, ProblemHttpResult>> GetCatalogEditions(
        string workId, int? offset, ClaimsPrincipal user, OpenLibraryClient catalog, IDocumentStore store, CancellationToken ct)
    {
        if (offset < 0) return TypedResults.Problem("The edition offset must not be negative.", statusCode: 400);
        if (!LibraryBook.IsValidWorkId(workId))
            return TypedResults.Problem("A valid Open Library work ID is required.", statusCode: 400);

        CatalogEditionPage? page;
        try { page = await catalog.BrowseEditionPageAsync(workId, offset ?? 0, ct); }
        catch (CatalogUnavailableException ex)
        {
            return TypedResults.Problem(title: ex.Message, statusCode: 503);
        }
        if (page is null) return TypedResults.Problem("Open Library could not find this work.", statusCode: 404);
        var editions = await CacheSuggestions(workId, page.Editions, store, ct);

        var states = await LoadWorkStatesAsync([workId], user, store, ct);
        var state = states[workId];
        return TypedResults.Ok(page with { Editions = editions, InLibrary = state.InLibrary, ReadingState = state.State });
    }

    private static async Task<CatalogWork[]> FindStoredWorks(string isbn, IDocumentStore store, CancellationToken ct)
    {
        using var session = store.OpenAsyncSession();
        var editions = await Isbn.FindEditionsAsync(session, [isbn], ct);
        if (editions.Count == 0) return [];
        var byWork = editions.GroupBy(edition => edition.WorkId, StringComparer.Ordinal).ToArray();
        var works = await session.LoadAsync<LibraryBook>(byWork.Select(group => LibraryBook.DocumentId(group.Key)), ct);
        // A browsed edition can be cached before its work is imported. Do not silently drop such a match.
        if (works.Values.Any(work => work is null)) return [];
        return byWork.Select(group =>
        {
            var work = works[LibraryBook.DocumentId(group.Key)];
            return new CatalogWork(work.WorkId, work.Title, work.Authors, work.FirstPublicationYear,
                group.OrderBy(edition => edition.EditionId, StringComparer.Ordinal).Select(edition => edition.ToSuggestion()).ToArray())
            { InLibrary = false, ReadingState = null };
        }).OrderBy(work => work.Title, StringComparer.OrdinalIgnoreCase).ThenBy(work => work.WorkId, StringComparer.Ordinal).ToArray();
    }

    private static async Task<CatalogEdition[]> CacheSuggestions(string workId, CatalogEdition[] editions,
        IDocumentStore store, CancellationToken ct)
    {
        if (editions.Length == 0) return editions;
        using var session = store.OpenAsyncSession();
        var stored = await session.LoadAsync<LibraryEdition>(editions.Select(edition => LibraryEdition.DocumentId(edition.EditionId)), ct);
        var valid = new List<CatalogEdition>(editions.Length);
        var hasNewEditions = false;
        foreach (var edition in editions)
        {
            var id = LibraryEdition.DocumentId(edition.EditionId);
            if (stored.GetValueOrDefault(id) is { } prior)
            {
                if (prior.WorkId == workId) valid.Add(edition);
                continue;
            }
            valid.Add(edition);
            await session.StoreAsync(LibraryEdition.From(edition, workId), string.Empty, id, ct);
            hasNewEditions = true;
        }
        // Already validated suggestions remain usable if a concurrent browse filled the cache.
        if (hasNewEditions)
        {
            try { await session.SaveChangesAsync(ct); }
            catch (ConcurrencyException) { }
        }
        return [.. valid];
    }

    private static async Task<Dictionary<string, (bool InLibrary, ReadingState? State)>> LoadWorkStatesAsync(
        IEnumerable<string> workIds, ClaimsPrincipal user, IDocumentStore store, CancellationToken ct)
    {
        var ids = workIds.Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0) return [];

        var ownerKey = LibraryAuthentication.OwnerKey(user);
        using var session = store.OpenAsyncSession();
        var shelves = await session.LoadAsync<LibraryEntry>(ids.Select(id => LibraryEntry.DocumentId(ownerKey, id)), ct);
        var history = await session.LoadAsync<ReadingHistoryEntry>(ids.Select(id => ReadingHistoryEntry.DocumentId(ownerKey, id)), ct);
        return ids.ToDictionary(
            id => id,
            id => (shelves[LibraryEntry.DocumentId(ownerKey, id)] is not null,
                history[ReadingHistoryEntry.DocumentId(ownerKey, id)]?.State),
            StringComparer.Ordinal);
    }
}
