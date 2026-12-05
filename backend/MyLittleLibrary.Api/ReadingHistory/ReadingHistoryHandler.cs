using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Raven.Client.Documents;
using Raven.Client.Documents.Session;
using Raven.Client.Exceptions;

public static class ReadingHistoryHandler
{
    public static async Task<Results<Ok<BookDetails>, NotFound>> GetBookDetails(
        string workId, ClaimsPrincipal user, IDocumentStore store, CancellationToken ct)
    {
        if (!LibraryBook.IsValidWorkId(workId)) return TypedResults.NotFound();

        var ownerKey = LibraryAuthentication.OwnerKey(user);
        using var session = store.OpenAsyncSession();
        var history = await session.LoadAsync<ReadingHistoryEntry>(ReadingHistoryEntry.DocumentId(ownerKey, workId), ct);
        if (history is null) return TypedResults.NotFound();
        var work = await session.LoadAsync<LibraryBook>(LibraryBook.DocumentId(workId), ct);
        if (work is null) return TypedResults.NotFound();
        var shelf = await session.LoadAsync<LibraryEntry>(LibraryEntry.DocumentId(ownerKey, workId), ct);
        var editions = await LibraryEdition.LoadForWorksAsync(session, [work.WorkId], ct);
        return TypedResults.Ok(BookDetails.From(work, history.CoverUrl, history.PageCount, history.Format, history.Isbn,
            shelf is not null, history, editions));
    }

    public static async Task<Ok<IReadOnlyList<ReadGalleryBook>>> GetReadBooks(
        ClaimsPrincipal user, IDocumentStore store, CancellationToken ct)
    {
        using var session = store.OpenAsyncSession();
        var ownerKey = LibraryAuthentication.OwnerKey(user);
        var entries = await session.Query<ReadingHistoryEntry>()
            .Customize(query => query.WaitForNonStaleResults(TimeSpan.FromSeconds(10)))
            .Where(entry => entry.OwnerKey == ownerKey)
            .ToListAsync(ct);
        if (entries.Count == 0) return TypedResults.Ok<IReadOnlyList<ReadGalleryBook>>([]);

        var works = await session.LoadAsync<LibraryBook>(entries.Select(entry => LibraryBook.DocumentId(entry.WorkId)).Distinct(), ct);
        var gallery = entries
            .Select(entry => works.GetValueOrDefault(LibraryBook.DocumentId(entry.WorkId)) is { } work
                ? entry.ToGallery(work)
                : null)
            .OfType<ReadGalleryBook>()
            .OrderBy(book => book.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(book => book.WorkId, StringComparer.Ordinal)
            .ToArray();
        return TypedResults.Ok<IReadOnlyList<ReadGalleryBook>>(gallery);
    }

    public static async Task<Results<Ok<ReadGalleryBook>, JsonHttpResult<ReadGalleryBook>, ProblemHttpResult>> MarkAsRead(
        MarkBookAsReadRequest input,
        ClaimsPrincipal user,
        IDocumentStore store,
        OpenLibraryClient catalog,
        ILogger<LibraryBook> logger,
        CancellationToken ct)
    {
        if (!input.TryNormalize(out var copy, out var copyError))
            return TypedResults.Problem(detail: copyError, statusCode: 400);

        var reviewComment = input.ReviewComment?.Trim();
        var finishDate = FinishDateOnCreate(input.State, input.FinishDate);
        if (ValidateState(input.State, input.Rating, reviewComment, input.StartDate, finishDate) is { } error)
            return TypedResults.Problem(detail: error, statusCode: 400);

        var workId = input.WorkId?.Trim();
        if (workId is null || !LibraryBook.IsValidWorkId(workId))
            return TypedResults.Problem(detail: "A valid Open Library work ID is required.", statusCode: 400);

        var ownerKey = LibraryAuthentication.OwnerKey(user);
        try
        {
            var saved = await BookStore.SaveAsync(workId, input.EditionId, ownerKey, store, catalog, logger, null,
                () =>
                {
                    var entry = new ReadingHistoryEntry
                    {
                        OwnerKey = ownerKey,
                        WorkId = workId,
                        State = input.State,
                        Rating = input.Rating,
                        ReviewComment = string.IsNullOrEmpty(reviewComment) ? null : reviewComment,
                        StartDate = input.StartDate,
                        FinishDate = finishDate
                    };
                    entry.SetCopy(copy);
                    return entry;
                }, ct);
            var result = saved.History!.ToGallery(saved.Work);
            if (saved.HistoryCreated) return TypedResults.Json(result, statusCode: StatusCodes.Status201Created);
            return TypedResults.Ok(result);
        }
        catch (BookWriteException ex) { return ex.ToProblem(); }
    }

    public static async Task<Results<NoContent, NotFound>> RemoveReadBook(
        string workId, ClaimsPrincipal user, IDocumentStore store, CancellationToken ct)
    {
        if (!LibraryBook.IsValidWorkId(workId)) return TypedResults.NotFound();

        using var session = store.OpenAsyncSession();
        session.Delete(ReadingHistoryEntry.DocumentId(LibraryAuthentication.OwnerKey(user), workId));
        await session.SaveChangesAsync(ct);
        return TypedResults.NoContent();
    }

    public static Task<Results<NoContent, NotFound, ProblemHttpResult>> UpdateReview(
        string workId, UpdateBookReviewRequest input, ClaimsPrincipal user, IDocumentStore store, CancellationToken ct) =>
        UpdateEntry(workId, input, null, user, store, ct);

    public static Task<Results<NoContent, NotFound, ProblemHttpResult>> UpdateReadingState(
        string workId, UpdateBookReadingStateRequest input, ClaimsPrincipal user, IDocumentStore store, CancellationToken ct) =>
        UpdateEntry(workId, input, input.State, user, store, ct);

    public static async Task<Results<Ok<ReadGalleryBook>, NotFound, ProblemHttpResult>> UpdateCopy(
        string workId, CopyDetails input, ClaimsPrincipal user, IDocumentStore store, CancellationToken ct)
    {
        if (!LibraryBook.IsValidWorkId(workId)) return TypedResults.NotFound();
        if (!input.TryNormalize(out var copy, out var copyError))
            return TypedResults.Problem(detail: copyError, statusCode: 400);

        var ownerKey = LibraryAuthentication.OwnerKey(user);
        using var session = store.OpenAsyncSession();
        session.Advanced.OptimisticConcurrencyMode = OptimisticConcurrencyMode.Writes;
        var entry = await session.LoadAsync<ReadingHistoryEntry>(ReadingHistoryEntry.DocumentId(ownerKey, workId), ct);
        if (entry is null) return TypedResults.NotFound();
        var work = await session.LoadAsync<LibraryBook>(LibraryBook.DocumentId(workId), ct);
        if (work is null) return TypedResults.NotFound();

        entry.SetCopy(copy);
        try { await session.SaveChangesAsync(ct); }
        catch (ConcurrencyException)
        {
            return TypedResults.Problem(detail: "This reading history entry changed. Reopen the book to see the latest details.", statusCode: 409);
        }
        return TypedResults.Ok(entry.ToGallery(work));
    }

    private static async Task<Results<NoContent, NotFound, ProblemHttpResult>> UpdateEntry(
        string workId, UpdateBookReviewRequest input, ReadingState? state,
        ClaimsPrincipal user, IDocumentStore store, CancellationToken ct)
    {
        if (!LibraryBook.IsValidWorkId(workId)) return TypedResults.NotFound();
        var reviewComment = input.ReviewComment?.Trim();
        var error = state is { } newState
            ? ValidateState(newState, input.Rating, reviewComment, input.StartDate, input.FinishDate)
            : ValidateReview(input.Rating, reviewComment, input.StartDate, input.FinishDate);
        if (error is not null) return TypedResults.Problem(detail: error, statusCode: 400);

        using var session = store.OpenAsyncSession();
        session.Advanced.OptimisticConcurrencyMode = OptimisticConcurrencyMode.Writes;
        var entry = await session.LoadAsync<ReadingHistoryEntry>(
            ReadingHistoryEntry.DocumentId(LibraryAuthentication.OwnerKey(user), workId), ct);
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

    internal static DateOnly? FinishDateOnCreate(ReadingState state, DateOnly? finishDate) =>
        finishDate ?? (AllowsReview(state) ? DateOnly.FromDateTime(DateTime.UtcNow) : null);

    internal static string? ValidateState(ReadingState state, decimal? rating, string? reviewComment,
        DateOnly? startDate, DateOnly? finishDate)
    {
        if (!AllowsReview(state) && (rating is not null || !string.IsNullOrEmpty(reviewComment) || finishDate is not null))
            return "Only Read and Did Not Finish entries can have a rating, review, or finish date.";
        if (state == ReadingState.ToBeRead && startDate is not null)
            return "To Be Read entries cannot have a start date.";
        return ValidateReview(rating, reviewComment, startDate, finishDate);
    }

    private static string? ValidateReview(decimal? rating, string? reviewComment, DateOnly? startDate, DateOnly? finishDate)
    {
        if (rating is { } stars && (stars is < 1 or > 5 || stars % 0.5m != 0))
            return "Choose a rating from 1 to 5 stars in half-star increments.";
        if (reviewComment?.Length > 2000)
            return "Keep your review comment to 2,000 characters or fewer.";
        if (startDate > finishDate)
            return "The finish date cannot be before the start date.";
        return null;
    }
}
