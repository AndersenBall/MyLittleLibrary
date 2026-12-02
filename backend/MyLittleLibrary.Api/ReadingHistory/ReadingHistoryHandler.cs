using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Raven.Client.Documents;
using Raven.Client.Documents.Session;
using Raven.Client.Exceptions;

public static class ReadingHistoryHandler
{
    public static async Task<Ok<IReadOnlyList<ReadGalleryBook>>> GetReadBooks(ClaimsPrincipal user, IDocumentStore store, CancellationToken ct)
    {
        using var session = store.OpenAsyncSession();
        var ownerKey = LibraryAuthentication.OwnerKey(user);
        var entries = await session.Query<ReadingHistoryEntry>()
            .Customize(query => query.WaitForNonStaleResults(TimeSpan.FromSeconds(10)))
            .Where(entry => entry.OwnerKey == ownerKey)
            .ToListAsync(ct);
        if (entries.Count == 0) return TypedResults.Ok<IReadOnlyList<ReadGalleryBook>>([]);

        var editions = await session.LoadAsync<LibraryEdition>(entries.Select(entry => LibraryEdition.DocumentId(entry.EditionId)), ct);
        var works = await session.LoadAsync<LibraryBook>(entries.Select(entry => LibraryBook.DocumentId(entry.WorkId)).Distinct(), ct);
        var gallery = new List<ReadGalleryBook>(entries.Count);
        foreach (var entry in entries)
            if (editions[LibraryEdition.DocumentId(entry.EditionId)] is { } edition && works[LibraryBook.DocumentId(entry.WorkId)] is { } work)
                gallery.Add(entry.ToGallery(edition, work));
        return TypedResults.Ok<IReadOnlyList<ReadGalleryBook>>(gallery.OrderBy(book => book.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(book => book.EditionId, StringComparer.Ordinal).ToArray());
    }

    public static async Task<Results<NoContent, ProblemHttpResult>> MarkAsRead(
        MarkBookAsReadRequest input, ClaimsPrincipal user, IDocumentStore store, OpenLibraryClient catalog, ILogger<LibraryBook> logger, CancellationToken ct)
    {
        var reviewComment = input.ReviewComment?.Trim();
        var finishDate = input.FinishDate ?? (AllowsReview(input.State) ? DateOnly.FromDateTime(DateTime.UtcNow) : (DateOnly?)null);
        if (ValidateState(input.State, input.Rating, reviewComment, input.StartDate, finishDate) is { } error) return error;

        var ownerKey = LibraryAuthentication.OwnerKey(user);
        try
        {
            await BookStore.SaveAsync(input.WorkId, input.EditionId, store, catalog, logger,
                editionId => ReadingHistoryEntry.DocumentId(ownerKey, editionId),
                book => new ReadingHistoryEntry
                {
                    OwnerKey = ownerKey, WorkId = book.WorkId, EditionId = book.EditionId, State = input.State, Rating = input.Rating,
                    ReviewComment = string.IsNullOrEmpty(reviewComment) ? null : reviewComment,
                    StartDate = input.StartDate, FinishDate = finishDate
                }, ct);
            return TypedResults.NoContent();
        }
        catch (BookWriteException ex) { return ex.ToProblem(); }
    }

    public static async Task<Results<NoContent, NotFound>> RemoveReadBook(
        string editionId, ClaimsPrincipal user, IDocumentStore store, CancellationToken ct)
    {
        if (!LibraryEdition.IsValidEditionId(editionId)) return TypedResults.NotFound();

        using var session = store.OpenAsyncSession();
        session.Delete(ReadingHistoryEntry.DocumentId(LibraryAuthentication.OwnerKey(user), editionId));
        await session.SaveChangesAsync(ct);
        return TypedResults.NoContent();
    }

    public static Task<Results<NoContent, NotFound, ProblemHttpResult>> UpdateReview(
        string editionId, UpdateBookReviewRequest input, ClaimsPrincipal user, IDocumentStore store, CancellationToken ct) =>
        UpdateEntry(editionId, input, null, user, store, ct);

    public static Task<Results<NoContent, NotFound, ProblemHttpResult>> UpdateReadingState(
        string editionId, UpdateBookReadingStateRequest input, ClaimsPrincipal user, IDocumentStore store, CancellationToken ct) =>
        UpdateEntry(editionId, input, input.State, user, store, ct);

    private static async Task<Results<NoContent, NotFound, ProblemHttpResult>> UpdateEntry(
        string editionId, UpdateBookReviewRequest input, ReadingState? state, ClaimsPrincipal user, IDocumentStore store, CancellationToken ct)
    {
        if (!LibraryEdition.IsValidEditionId(editionId)) return TypedResults.NotFound();
        var reviewComment = input.ReviewComment?.Trim();
        var error = state is { } newState
            ? ValidateState(newState, input.Rating, reviewComment, input.StartDate, input.FinishDate)
            : ValidateReview(input.Rating, reviewComment, input.StartDate, input.FinishDate);
        if (error is not null) return error;

        using var session = store.OpenAsyncSession();
        session.Advanced.OptimisticConcurrencyMode = OptimisticConcurrencyMode.Writes;
        var entry = await session.LoadAsync<ReadingHistoryEntry>(
            ReadingHistoryEntry.DocumentId(LibraryAuthentication.OwnerKey(user), editionId), ct);
        if (entry is null) return TypedResults.NotFound();
        if (state is null && !AllowsReview(entry.State))
            return TypedResults.Problem(detail: "Only Read and Did Not Finish entries can be reviewed.", statusCode: 400);

        entry.State = state ?? entry.State;
        entry.Rating = input.Rating;
        entry.ReviewComment = string.IsNullOrEmpty(reviewComment) ? null : reviewComment;
        entry.StartDate = input.StartDate;
        entry.FinishDate = input.FinishDate;
        try { await session.SaveChangesAsync(ct); }
        catch (ConcurrencyException)
        {
            return TypedResults.Problem(detail: "This reading history entry changed. Reopen the book to see the latest details.", statusCode: 409);
        }
        return TypedResults.NoContent();
    }

    private static bool AllowsReview(ReadingState state) => state is ReadingState.Read or ReadingState.DidNotFinish;

    private static ProblemHttpResult? ValidateState(ReadingState state, decimal? rating, string? reviewComment, DateOnly? startDate, DateOnly? finishDate)
    {
        if (!AllowsReview(state) && (rating is not null || !string.IsNullOrEmpty(reviewComment) || finishDate is not null))
            return TypedResults.Problem(detail: "Only Read and Did Not Finish entries can have a rating, review, or finish date.", statusCode: 400);
        if (state == ReadingState.ToBeRead && startDate is not null)
            return TypedResults.Problem(detail: "To Be Read entries cannot have a start date.", statusCode: 400);
        return ValidateReview(rating, reviewComment, startDate, finishDate);
    }

    private static ProblemHttpResult? ValidateReview(decimal? rating, string? reviewComment, DateOnly? startDate, DateOnly? finishDate)
    {
        if (rating is { } stars && (stars is < 1 or > 5 || stars % 0.5m != 0))
            return TypedResults.Problem(detail: "Choose a rating from 1 to 5 stars in half-star increments.", statusCode: 400);
        if (reviewComment?.Length > 2000)
            return TypedResults.Problem(detail: "Keep your review comment to 2,000 characters or fewer.", statusCode: 400);
        if (startDate > finishDate)
            return TypedResults.Problem(detail: "The finish date cannot be before the start date.", statusCode: 400);
        return null;
    }
}