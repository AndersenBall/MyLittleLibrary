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

        CatalogSearchHit[] works;
        var isbn = Isbn.Normalize(query);
        try
        {
            works = isbn is not null ? await CatalogLookup.FindByIsbnAsync(isbn, store, ct) : [];
            if (works.Length == 0)
            {
                var hits = await catalog.SearchAsync(query, isbn, ct);
                works = hits.Select(hit => new CatalogSearchHit(hit.Work.WorkId, hit.Work.Title, hit.Work.Authors,
                    hit.Work.FirstPublicationYear, hit.Editions.Select(CatalogEdition.From).ToArray())).ToArray();
            }
        }
        catch (CatalogUnavailableException ex)
        {
            return TypedResults.Problem(title: ex.Message, statusCode: 503);
        }

        if (works.Length == 0) return TypedResults.Ok(Array.Empty<CatalogWork>());
        if (isbn is null) works = await CatalogLookup.UseStoredEditionsAsync(works, store, ct);

        var states = await ReadingHistoryEntry.LoadWorkStatesAsync(works.Select(work => work.WorkId),
            LibraryAuthentication.OwnerKey(user), store, ct);
        return TypedResults.Ok(works.Select(work =>
        {
            var state = states[work.WorkId];
            return new CatalogWork(work.WorkId, work.Title, work.Authors, work.FirstPublicationYear, work.Editions)
            {
                UsesStoredEditions = work.UsesStoredEditions,
                InLibrary = state.InLibrary,
                ReadingState = state.State
            };
        }).ToArray());
    }

    public static async Task<Results<Ok<CatalogEditionPage>, ProblemHttpResult>> GetCatalogEditions(
        string workId, int? offset, ClaimsPrincipal user, OpenLibraryClient catalog, IDocumentStore store, CancellationToken ct)
    {
        if (offset < 0) return TypedResults.Problem("The edition offset must not be negative.", statusCode: 400);
        if (!LibraryBook.IsValidWorkId(workId))
            return TypedResults.Problem("A valid Open Library work ID is required.", statusCode: 400);

        (OpenLibraryEdition[] Editions, int? NextOffset)? page;
        try { page = await catalog.BrowseEditionPageAsync(workId, offset ?? 0, ct); }
        catch (CatalogUnavailableException ex)
        {
            return TypedResults.Problem(title: ex.Message, statusCode: 503);
        }
        if (page is not { } found) return TypedResults.Problem("Open Library could not find this work.", statusCode: 404);
        var states = await ReadingHistoryEntry.LoadWorkStatesAsync([workId], LibraryAuthentication.OwnerKey(user), store, ct);
        var state = states[workId];
        return TypedResults.Ok(new CatalogEditionPage(found.Editions.Select(CatalogEdition.From).ToArray(), found.NextOffset)
        {
            InLibrary = state.InLibrary,
            ReadingState = state.State
        });
    }
}
