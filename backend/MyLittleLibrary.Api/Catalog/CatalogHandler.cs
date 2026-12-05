using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Raven.Client.Documents;

public static class CatalogHandler
{
    public static async Task<Results<Ok<CatalogWork[]>, ValidationProblem, ProblemHttpResult>> SearchCatalog(
        string? q, ClaimsPrincipal user, OpenLibraryClient catalog, IDocumentStore store, CancellationToken ct)
    {
        var query = q?.Trim();
        if (string.IsNullOrEmpty(query) || query.Length > 200)
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["q"] = ["Enter a title, author, or ISBN (up to 200 characters)."] });

        CatalogWork[] works;
        var isbn = Isbn.Normalize(query);
        try
        {
            works = isbn is not null ? await FindStoredWorks(isbn, store, ct) : [];
            if (works.Length == 0) works = await catalog.SearchAsync(query, ct);
        }
        catch (CatalogUnavailableException ex)
        {
            return TypedResults.Problem(title: ex.Message, statusCode: 503);
        }

        if (isbn is null && works.Length > 0) works = await UseStoredEditionsAsync(works, store, ct);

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
        var states = await LoadWorkStatesAsync([workId], user, store, ct);
        var state = states[workId];
        return TypedResults.Ok(page with { InLibrary = state.InLibrary, ReadingState = state.State });
    }

    private static async Task<CatalogWork[]> UseStoredEditionsAsync(CatalogWork[] works, IDocumentStore store, CancellationToken ct)
    {
        using var session = store.OpenAsyncSession();
        var storedWorks = await session.LoadAsync<LibraryBook>(works.Select(work => LibraryBook.DocumentId(work.WorkId)).Distinct(), ct);
        var storedIds = storedWorks.Values.OfType<LibraryBook>().Select(work => work.WorkId).ToHashSet(StringComparer.Ordinal);
        if (storedIds.Count == 0) return works;

        var editions = await session.Advanced.AsyncDocumentQuery<LibraryEdition, LibraryEditionsByWork>()
            .WhereIn(nameof(LibraryEdition.WorkId), storedIds)
            .WaitForNonStaleResults(TimeSpan.FromSeconds(10)).Take(int.MaxValue).ToListAsync(ct);
        var byWork = editions.OrderBy(edition => edition.EditionId, StringComparer.Ordinal)
            .ToLookup(edition => edition.WorkId, edition => edition.ToSuggestion(), StringComparer.Ordinal);
        return works.Select(work => storedIds.Contains(work.WorkId)
            ? work with { Editions = byWork[work.WorkId].ToArray(), UsesStoredEditions = true }
            : work).ToArray();
    }

    private static async Task<CatalogWork[]> FindStoredWorks(string isbn, IDocumentStore store, CancellationToken ct)
    {
        using var session = store.OpenAsyncSession();
        var editions = await Isbn.FindEditionsAsync(session, [isbn], ct);
        if (editions.Count == 0) return [];
        var byWork = editions.GroupBy(edition => edition.WorkId, StringComparer.Ordinal).ToArray();
        var works = await session.LoadAsync<LibraryBook>(byWork.Select(group => LibraryBook.DocumentId(group.Key)), ct);
        return byWork.Select(group =>
        {
            if (works.GetValueOrDefault(LibraryBook.DocumentId(group.Key)) is not { } work) return null;
            return new CatalogWork(work.WorkId, work.Title, work.Authors, work.FirstPublicationYear,
                group.OrderBy(edition => edition.EditionId, StringComparer.Ordinal).Select(edition => edition.ToSuggestion()).ToArray())
            { InLibrary = false, ReadingState = null };
        }).OfType<CatalogWork>().OrderBy(work => work.Title, StringComparer.OrdinalIgnoreCase).ThenBy(work => work.WorkId, StringComparer.Ordinal).ToArray();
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
