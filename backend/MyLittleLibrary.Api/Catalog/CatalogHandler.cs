using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Raven.Client.Documents;
using Raven.Client.Documents.Session;

public static class CatalogHandler
{
    public static async Task<Results<Ok<CatalogWork[]>, ValidationProblem, ProblemHttpResult>> SearchCatalog(
        string? q, string? title, string? author, bool? englishOnly, ClaimsPrincipal user, OpenLibraryClient catalog, IDocumentStore store, CancellationToken ct)
    {
        var query = q?.Trim();
        title = title?.Trim();
        author = author?.Trim();
        var structured = title is not null || author is not null;
        if (structured && (q is not null || string.IsNullOrEmpty(title) || title.Length > 200 || string.IsNullOrEmpty(author) || author.Length > 200))
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["title"] = ["Enter both a title and author (up to 200 characters each), without a free-text query."] });
        if (!structured && (string.IsNullOrEmpty(query) || query.Length > 200))
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["q"] = ["Enter a title, author, or ISBN (up to 200 characters)."] });

        CatalogSearchHit[] works;
        var isbn = structured ? null : Isbn.Normalize(query);
        try
        {
            works = isbn is not null ? await FindByIsbnAsync(isbn, englishOnly, store, ct) : [];
            if (works.Length == 0)
            {
                var hits = structured ? await catalog.SearchByTitleAuthorAsync(title!, author!, englishOnly, ct)
                    : await catalog.SearchAsync(query!, isbn, englishOnly, ct);
                works = hits.Select(hit => new CatalogSearchHit(hit.Work.WorkId, hit.Work.Title, hit.Work.Authors,
                    hit.Work.FirstPublicationYear, hit.Editions.Select(CatalogEdition.From).ToArray())).ToArray();
            }
        }
        catch (CatalogUnavailableException ex)
        {
            return TypedResults.Problem(title: ex.Message, statusCode: 503);
        }

        if (works.Length == 0) return TypedResults.Ok(Array.Empty<CatalogWork>());
        if (!structured && isbn is null) works = await UseStoredEditionsAsync(works, englishOnly, store, ct);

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
        string workId, int? offset, bool? englishOnly, ClaimsPrincipal user, OpenLibraryClient catalog, IDocumentStore store, CancellationToken ct)
    {
        if (offset < 0) return TypedResults.Problem("The edition offset must not be negative.", statusCode: 400);
        if (!LibraryBook.IsValidWorkId(workId))
            return TypedResults.Problem("A valid Open Library work ID is required.", statusCode: 400);

        (OpenLibraryEdition[] Editions, int? NextOffset)? page;
        try { page = await catalog.BrowseEditionPageAsync(workId, offset ?? 0, englishOnly, ct); }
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

    private static async Task<CatalogSearchHit[]> UseStoredEditionsAsync(CatalogSearchHit[] works, bool? englishOnly, IDocumentStore store, CancellationToken ct)
    {
        using var session = store.OpenAsyncSession();
        var storedWorks = await session.LoadAsync<LibraryBook>(works.Select(work => LibraryBook.DocumentId(work.WorkId)).Distinct(), ct);
        var storedIds = storedWorks.Values.OfType<LibraryBook>().Select(work => work.WorkId).ToHashSet(StringComparer.Ordinal);
        if (storedIds.Count == 0) return works;

        var editions = await LibraryEdition.LoadForWorksAsync(session, storedIds, ct);
        var byWork = editions.Where(edition => CatalogEditionLanguage.Matches(edition.LanguageCodes, englishOnly))
            .ToLookup(edition => edition.WorkId, edition => edition.ToSuggestion(), StringComparer.Ordinal);
        return works.Select(work => storedIds.Contains(work.WorkId)
            ? work with { Editions = byWork[work.WorkId].ToArray(), UsesStoredEditions = true }
            : work).ToArray();
    }

    private static async Task<CatalogSearchHit[]> FindByIsbnAsync(string isbn, bool? englishOnly, IDocumentStore store, CancellationToken ct)
    {
        using var session = store.OpenAsyncSession();
        var editions = await LibraryEdition.LoadByIsbnsAsync(session, [isbn], ct);
        if (editions.Count == 0) return [];
        var byWork = editions.GroupBy(edition => edition.WorkId, StringComparer.Ordinal).ToArray();
        var works = await session.LoadAsync<LibraryBook>(byWork.Select(group => LibraryBook.DocumentId(group.Key)), ct);
        return byWork.Select(group =>
        {
            if (works.GetValueOrDefault(LibraryBook.DocumentId(group.Key)) is not { } work) return null;
            return new CatalogSearchHit(work.WorkId, work.Title, work.Authors, work.FirstPublicationYear,
                group.Where(edition => CatalogEditionLanguage.Matches(edition.LanguageCodes, englishOnly))
                    .OrderBy(edition => edition.EditionId, StringComparer.Ordinal).Select(edition => edition.ToSuggestion()).ToArray());
        }).OfType<CatalogSearchHit>().OrderBy(work => work.Title, StringComparer.OrdinalIgnoreCase).ThenBy(work => work.WorkId, StringComparer.Ordinal).ToArray();
    }

    internal static async Task<LibraryBook> StageAsync(IAsyncDocumentSession session, LibraryBook? work, string workId, string? editionId, OpenLibraryClient openLibrary, CancellationToken ct)
    {
        var workCreated = work is null;
        try
        {
            if (work is null)
            {
                var metadata = await openLibrary.FetchWorkMetadataAsync(workId, ct)
                    ?? throw new BookWriteException("Open Library could not find this work.", 404);
                work = new LibraryBook
                {
                    WorkId = metadata.WorkId,
                    Title = metadata.Title,
                    Authors = metadata.Authors,
                    Subjects = metadata.Subjects,
                    Series = metadata.Series,
                    FirstPublicationYear = metadata.FirstPublicationYear,
                    Description = metadata.Description
                };
                await session.StoreAsync(work, string.Empty, LibraryBook.DocumentId(work.WorkId), ct);
            }

            var selectedId = editionId is null ? null : LibraryEdition.DocumentId(editionId);
            var selectedInImport = false;
            if (workCreated || !work.EditionsImported)
            {
                var importedEditions = await openLibrary.FetchAllEditionsAsync(workId, ct);
                var documentIds = importedEditions.Keys.Select(LibraryEdition.DocumentId).ToArray();
                var existing = await session.LoadAsync<LibraryEdition>(documentIds, ct);
                foreach (var (providerId, edition) in importedEditions)
                {
                    var id = LibraryEdition.DocumentId(providerId);
                    if (existing[id] is not { } savedEdition)
                        await session.StoreAsync(LibraryEdition.From(edition, workId), string.Empty, id, ct);
                    else if (savedEdition.WorkId != workId)
                        throw new BookWriteException("An Open Library edition is already stored for a different work.", 409);
                }
                selectedInImport = editionId is not null && importedEditions.ContainsKey(editionId);
                work.EditionsImported = true;
            }

            if (selectedId is not null && editionId is not null && !selectedInImport)
            {
                var edition = await session.LoadAsync<LibraryEdition>(selectedId, ct);
                if (edition is not null && edition.WorkId != workId)
                    throw new BookWriteException("This edition does not belong to the selected work.", 404);
                if (edition is null)
                {
                    // A selected edition can be newer than the work's cached edition list.
                    var importedEdition = await openLibrary.FetchEditionAsync(workId, editionId, ct)
                        ?? throw new BookWriteException("This edition does not belong to the selected work.", 404);
                    await session.StoreAsync(LibraryEdition.From(importedEdition, workId), string.Empty, selectedId, ct);
                }
            }

            return work;
        }
        catch (CatalogUnavailableException ex)
        {
            throw new BookWriteException(ex.Message, 503);
        }
    }

    internal static async Task EnrichGenresAsync(string workId, IDocumentStore store, OpenLibraryClient openLibrary, ILogger logger)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            var genres = await openLibrary.FetchGenresAsync(workId, timeout.Token);
            if (genres is null) return;
            using var session = store.OpenAsyncSession();
            session.Advanced.Patch<LibraryBook, string[]?>(LibraryBook.DocumentId(workId), book => book.Genres, genres);
            await session.SaveChangesAsync(timeout.Token);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not enrich genres for {WorkId}", workId);
        }
    }
}
