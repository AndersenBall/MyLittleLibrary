using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Raven.Client.Documents;
using Raven.Client.Documents.Session;
using Raven.Client.Exceptions;

public static class LibraryHandler
{
    public static async Task<Results<Ok<BookDetails>, NotFound>> GetBookDetails(
        string workId, ClaimsPrincipal user, IDocumentStore store, CancellationToken ct)
    {
        if (!LibraryBook.IsValidWorkId(workId)) return TypedResults.NotFound();

        var ownerKey = LibraryAuthentication.OwnerKey(user);
        using var session = store.OpenAsyncSession();
        var shelf = await session.LoadAsync<LibraryEntry>(LibraryEntry.DocumentId(ownerKey, workId), ct);
        if (shelf is null) return TypedResults.NotFound();

        var work = await session.LoadAsync<LibraryBook>(LibraryBook.DocumentId(workId), ct);
        if (work is null) return TypedResults.NotFound();
        var history = await session.LoadAsync<ReadingHistoryEntry>(ReadingHistoryEntry.DocumentId(ownerKey, workId), ct);
        var editions = await LibraryEdition.LoadForWorksAsync(session, [work.WorkId], ct);
        return TypedResults.Ok(BookDetails.From(work, shelf.CoverUrl, shelf.PageCount, shelf.Format, shelf.Isbn, true, history, editions));
    }

    public static async Task<Ok<IReadOnlyList<GalleryBook>>> GetBooks(
        ClaimsPrincipal user, IDocumentStore store, CancellationToken ct)
    {
        using var session = store.OpenAsyncSession();
        var ownerKey = LibraryAuthentication.OwnerKey(user);
        var entries = await session.Query<LibraryEntry>()
            .Customize(query => query.WaitForNonStaleResults(TimeSpan.FromSeconds(10)))
            .Where(entry => entry.OwnerKey == ownerKey)
            .OrderByDescending(entry => entry.AddedAt)
            .ThenBy(entry => entry.WorkId)
            .ToListAsync(ct);
        if (entries.Count == 0) return TypedResults.Ok<IReadOnlyList<GalleryBook>>([]);

        var works = await session.LoadAsync<LibraryBook>(entries.Select(entry => LibraryBook.DocumentId(entry.WorkId)), ct);
        var gallery = entries
            .Select(entry => works.GetValueOrDefault(LibraryBook.DocumentId(entry.WorkId)) is { } work
                ? entry.ToGallery(work)
                : null)
            .OfType<GalleryBook>()
            .ToArray();
        return TypedResults.Ok<IReadOnlyList<GalleryBook>>(gallery);
    }

    public static async Task<Results<NoContent, NotFound>> RemoveBook(
        string workId, ClaimsPrincipal user, IDocumentStore store, CancellationToken ct)
    {
        if (!LibraryBook.IsValidWorkId(workId)) return TypedResults.NotFound();

        using var session = store.OpenAsyncSession();
        session.Delete(LibraryEntry.DocumentId(LibraryAuthentication.OwnerKey(user), workId));
        await session.SaveChangesAsync(ct);
        return TypedResults.NoContent();
    }

    public static async Task<Results<Ok<GalleryBook>, JsonHttpResult<GalleryBook>, ProblemHttpResult>> AddBook(
        AddLibraryBookRequest input,
        ClaimsPrincipal user,
        IDocumentStore store,
        OpenLibraryClient catalog,
        ILogger<LibraryBook> logger,
        CancellationToken ct)
    {
        if (!input.TryNormalize(out var copy, out var copyError))
            return TypedResults.Problem(detail: copyError, statusCode: 400);

        var workId = input.WorkId?.Trim();
        if (workId is null || !LibraryBook.IsValidWorkId(workId))
            return TypedResults.Problem(detail: "A valid Open Library work ID is required.", statusCode: 400);

        var ownerKey = LibraryAuthentication.OwnerKey(user);
        try
        {
            var saved = await BookStore.SaveAsync(workId, input.EditionId, ownerKey, store, catalog, logger,
                () =>
                {
                    var entry = new LibraryEntry { OwnerKey = ownerKey, WorkId = workId, AddedAt = DateTimeOffset.UtcNow };
                    entry.SetCopy(copy);
                    return entry;
                }, null, ct);
            var result = saved.Shelf!.ToGallery(saved.Work);
            if (saved.ShelfCreated) return TypedResults.Json(result, statusCode: StatusCodes.Status201Created);
            return TypedResults.Ok(result);
        }
        catch (BookWriteException ex) { return ex.ToProblem(); }
    }

    public static async Task<Results<Ok<GalleryBook>, NotFound, ProblemHttpResult>> UpdateCopy(
        string workId, CopyDetails input, ClaimsPrincipal user, IDocumentStore store, CancellationToken ct)
    {
        if (!LibraryBook.IsValidWorkId(workId)) return TypedResults.NotFound();
        if (!input.TryNormalize(out var copy, out var copyError))
            return TypedResults.Problem(detail: copyError, statusCode: 400);

        var ownerKey = LibraryAuthentication.OwnerKey(user);
        using var session = store.OpenAsyncSession();
        session.Advanced.OptimisticConcurrencyMode = OptimisticConcurrencyMode.Writes;
        var entry = await session.LoadAsync<LibraryEntry>(LibraryEntry.DocumentId(ownerKey, workId), ct);
        if (entry is null) return TypedResults.NotFound();
        var work = await session.LoadAsync<LibraryBook>(LibraryBook.DocumentId(workId), ct);
        if (work is null) return TypedResults.NotFound();

        entry.SetCopy(copy);
        try { await session.SaveChangesAsync(ct); }
        catch (ConcurrencyException)
        {
            return TypedResults.Problem(detail: "This library entry changed. Reopen the book to see the latest details.", statusCode: 409);
        }
        return TypedResults.Ok(entry.ToGallery(work));
    }
}
