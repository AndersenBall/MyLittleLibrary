using System.Security.Claims;
using System.Globalization;
using Microsoft.AspNetCore.Http.HttpResults;
using Raven.Client.Documents;
using Raven.Client.Documents.Session;
using Raven.Client.Exceptions;

public static class ReadingHistoryHandler
{
    internal static async Task<(LibraryBook Work, ReadingHistoryEntry Entry, bool Created, bool LibraryAdded, bool HistoryAdded)> SaveBookAsync(
        ReadingHistoryEntry requested, string? editionId, IDocumentStore store, OpenLibraryClient openLibrary,
        ILogger logger, CancellationToken ct, bool inLibrary, DateOnly? libraryAddedDate = null)
    {
        var workId = requested.WorkId;
        if (!LibraryBook.IsValidWorkId(workId))
            throw new BookWriteException("A valid Open Library work ID is required.", 400);
        var entryId = ReadingHistoryEntry.DocumentId(requested.OwnerKey, workId);

        editionId = editionId?.Trim();
        if (editionId is not null && !LibraryEdition.IsValidEditionId(editionId))
            throw new BookWriteException("A valid Open Library edition ID is required when choosing an edition.", 400);

        using var session = store.OpenAsyncSession();
        session.Advanced.OptimisticConcurrencyMode = OptimisticConcurrencyMode.Writes;
        var work = await session.LoadAsync<LibraryBook>(LibraryBook.DocumentId(workId), ct);
        var entry = await session.LoadAsync<ReadingHistoryEntry>(entryId, ct);
        var libraryAdded = inLibrary && entry?.AddedToLibraryAt is null;
        var historyAdded = requested.State is not null && entry?.State is null;
        if (work is { EditionsImported: true } && entry is not null && !libraryAdded && !historyAdded)
            return (work, entry, false, false, false);

        var workCreated = work is null;
        work = await CatalogHandler.StageAsync(session, work, workId, editionId, openLibrary, ct);
        requested.AddedToLibraryAt = libraryAdded
            ? libraryAddedDate is { } date ? LibraryTimestamp(date) : DateTimeOffset.UtcNow
            : null;
        var created = entry is null;
        if (entry is null)
        {
            entry = requested;
            await session.StoreAsync(entry, string.Empty, entryId, ct);
        }
        else
        {
            if (libraryAdded) entry.AddedToLibraryAt = requested.AddedToLibraryAt;
            if (historyAdded) entry.SetReading(requested.State, requested.Rating, requested.ReviewComment,
                requested.StartDate, requested.FinishDate);
        }

        try
        {
            await session.SaveChangesAsync(ct);
        }
        catch (ConcurrencyException)
        {
            throw new BookWriteException("The book write conflicted. Please try again.", 409);
        }

        if (workCreated) _ = Task.Run(() => CatalogHandler.EnrichGenresAsync(workId, store, openLibrary, logger));
        return (work, entry, created, libraryAdded, historyAdded);
    }

    public static async Task<Results<Ok<BookDetails>, NotFound>> GetBookDetails(
        string workId, ClaimsPrincipal user, IDocumentStore store, CancellationToken ct)
    {
        if (!LibraryBook.IsValidWorkId(workId)) return TypedResults.NotFound();

        var ownerKey = LibraryAuthentication.OwnerKey(user);
        using var session = store.OpenAsyncSession();
        var entry = await session.LoadAsync<ReadingHistoryEntry>(ReadingHistoryEntry.DocumentId(ownerKey, workId), ct);
        if (entry is null) return TypedResults.NotFound();
        var work = await session.LoadAsync<LibraryBook>(LibraryBook.DocumentId(workId), ct);
        if (work is null) return TypedResults.NotFound();
        var editions = await LibraryEdition.LoadForWorksAsync(session, [workId], ct);
        return TypedResults.Ok(BookDetails.From(work, entry, editions));
    }

    public static async Task<Results<Ok<BookGalleryPage>, ProblemHttpResult>> ListBooks(
        string view, string? state, string? startedFrom, string? startedTo,
        string? finishedFrom, string? finishedTo, string? format, string? minRating, bool? unrated,
        string? addedFrom, string? addedTo, int? page, int? pageSize, ClaimsPrincipal user, IDocumentStore store, CancellationToken ct)
    {
        if (view is not ("library" or "history"))
            return TypedResults.Problem(detail: "The view must be library or history.", statusCode: 400);
        if (page is < 1 || pageSize is < 1 or > 100)
            return TypedResults.Problem(detail: "Page must be at least 1 and pageSize must be between 1 and 100.", statusCode: 400);
        var requestedPage = page ?? 1;
        var requestedPageSize = pageSize ?? 25;

        ReadingState? requestedState = null;
        if (state is not null)
        {
            if (!Enum.TryParse<ReadingState>(state, out var parsedState) || Enum.GetName(parsedState) != state)
                return TypedResults.Problem(detail: "Invalid reading state.", statusCode: 400);
            requestedState = parsedState;
        }

        EditionFormat? requestedFormat = null;
        if (format is not null)
        {
            if (!Enum.TryParse<EditionFormat>(format, out var parsedFormat) || Enum.GetName(parsedFormat) != format)
                return TypedResults.Problem(detail: "Invalid format.", statusCode: 400);
            requestedFormat = parsedFormat;
        }

        if (!TryDate(startedFrom, out var startFrom) || !TryDate(startedTo, out var startTo) ||
            !TryDate(finishedFrom, out var finishFrom) || !TryDate(finishedTo, out var finishTo) ||
            !TryDate(addedFrom, out var libraryFrom) || !TryDate(addedTo, out var libraryTo))
            return TypedResults.Problem(detail: "Dates must use ISO format YYYY-MM-DD.", statusCode: 400);
        if (startFrom > startTo || finishFrom > finishTo || libraryFrom > libraryTo)
            return TypedResults.Problem(detail: "Date range bounds cannot be reversed.", statusCode: 400);

        decimal? rating = null;
        if (minRating is not null)
        {
            if (!decimal.TryParse(minRating, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsedRating) ||
                parsedRating is < 1 or > 5 || parsedRating % 0.5m != 0)
                return TypedResults.Problem(detail: "minRating must be from 1 to 5 in half-star increments.", statusCode: 400);
            rating = parsedRating;
        }

        var offset = ((long)requestedPage - 1) * requestedPageSize;
        if (offset > int.MaxValue)
            return TypedResults.Problem(detail: "The requested page is out of range.", statusCode: 400);

        using var session = store.OpenAsyncSession();
        var ownerKey = LibraryAuthentication.OwnerKey(user);
        var query = session.Query<ReadingHistory_ByBook.Row, ReadingHistory_ByBook>()
            .Customize(query => query.WaitForNonStaleResults(TimeSpan.FromSeconds(10)))
            .Statistics(out var stats)
            .Where(entry => entry.OwnerKey == ownerKey);
        query = view == "library" ? query.Where(entry => entry.AddedToLibraryAt != null) : query.Where(entry => entry.State != null);
        if (requestedState is { } selectedState) query = query.Where(entry => entry.State == selectedState);
        if (startFrom is { } sf) query = query.Where(entry => entry.StartDate >= sf);
        if (startTo is { } st) query = query.Where(entry => entry.StartDate != null && entry.StartDate <= st);
        if (finishFrom is { } ff) query = query.Where(entry => entry.FinishDate >= ff);
        if (finishTo is { } ft) query = query.Where(entry => entry.FinishDate != null && entry.FinishDate <= ft);
        if (libraryFrom is { } lf) query = query.Where(entry => entry.AddedToLibraryAt >= LibraryTimestamp(lf));
        if (libraryTo is { } lt)
        {
            var endOfDay = new DateTimeOffset(lt.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero);
            query = query.Where(entry => entry.AddedToLibraryAt != null && entry.AddedToLibraryAt <= endOfDay);
        }
        if (requestedFormat is { } selectedFormat) query = query.Where(entry => entry.Format == selectedFormat);
        if (rating is { } minimumRating) query = query.Where(entry => entry.Rating >= minimumRating);
        if (unrated is true) query = query.Where(entry => entry.Rating == null);

        var ordered = view == "library"
            ? query.OrderByDescending(entry => entry.AddedToLibraryAt).ThenBy(entry => entry.WorkId)
            : query.OrderByDescending(entry => entry.LastReadDate).ThenBy(entry => entry.WorkId);
        var entries = await ordered.OfType<ReadingHistoryEntry>().Skip((int)offset).Take(requestedPageSize).ToListAsync(ct);
        var works = await session.LoadAsync<LibraryBook>(entries.Select(entry => LibraryBook.DocumentId(entry.WorkId)), ct);
        var items = entries.Select(entry =>
            works.GetValueOrDefault(LibraryBook.DocumentId(entry.WorkId)) is { } work ? entry.ToGallery(work) : null)
            .OfType<BookGalleryEntry>().ToArray();
        return TypedResults.Ok(new BookGalleryPage(items, requestedPage, requestedPageSize, stats.TotalResults));
    }

    private static bool TryDate(string? value, out DateOnly? date)
    {
        if (value is null) { date = null; return true; }
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            date = parsed;
            return true;
        }
        date = null;
        return false;
    }

    public static async Task<Results<Ok<BookGalleryEntry>, Created<BookGalleryEntry>, ProblemHttpResult>> SaveBook(
        SaveBookRequest input,
        ClaimsPrincipal user,
        IDocumentStore store,
        OpenLibraryClient catalog,
        ILogger<LibraryBook> logger,
        CancellationToken ct)
    {
        if (!input.TryNormalize(out var copy, out var copyError))
            return TypedResults.Problem(detail: copyError, statusCode: 400);
        if (!input.InLibrary && input.State is null)
            return TypedResults.Problem(detail: "Add the book to your library or choose a reading state.", statusCode: 400);
        if (!input.InLibrary && input.LibraryAddedDate is not null)
            return LibraryDateWithoutMembership();

        var reviewComment = input.ReviewComment?.Trim();
        var finishDate = input.State is { } state ? FinishDateOnCreate(state, input.FinishDate) : input.FinishDate;
        if (ValidateState(input.State, input.Rating, reviewComment, input.StartDate, finishDate) is { } error)
            return TypedResults.Problem(detail: error, statusCode: 400);

        var workId = input.WorkId?.Trim();
        if (workId is null || !LibraryBook.IsValidWorkId(workId))
            return TypedResults.Problem(detail: "A valid Open Library work ID is required.", statusCode: 400);

        var entry = new ReadingHistoryEntry
        {
            OwnerKey = LibraryAuthentication.OwnerKey(user),
            WorkId = workId
        };
        entry.SetCopy(copy);
        entry.SetReading(input.State, input.Rating, string.IsNullOrEmpty(reviewComment) ? null : reviewComment,
            input.StartDate, finishDate);
        try
        {
            var saved = await SaveBookAsync(entry, input.EditionId, store, catalog, logger, ct, input.InLibrary, input.LibraryAddedDate);
            var result = saved.Entry.ToGallery(saved.Work);
            return saved.Created ? TypedResults.Created($"/api/reading-history/books/{workId}", result) : TypedResults.Ok(result);
        }
        catch (BookWriteException ex) { return ex.ToProblem(); }
    }

    public static Task<Results<NoContent, NotFound, ProblemHttpResult>> RemoveFromLibrary(
        string workId, ClaimsPrincipal user, IDocumentStore store, CancellationToken ct) =>
        RemoveMembership(workId, fromLibrary: true, user, store, ct);

    public static Task<Results<NoContent, NotFound, ProblemHttpResult>> RemoveReadingState(
        string workId, ClaimsPrincipal user, IDocumentStore store, CancellationToken ct) =>
        RemoveMembership(workId, fromLibrary: false, user, store, ct);

    private static async Task<Results<NoContent, NotFound, ProblemHttpResult>> RemoveMembership(
        string workId, bool fromLibrary, ClaimsPrincipal user, IDocumentStore store, CancellationToken ct)
    {
        if (!LibraryBook.IsValidWorkId(workId)) return TypedResults.NotFound();

        using var session = store.OpenAsyncSession();
        session.Advanced.OptimisticConcurrencyMode = OptimisticConcurrencyMode.Writes;
        var entry = await session.LoadAsync<ReadingHistoryEntry>(
            ReadingHistoryEntry.DocumentId(LibraryAuthentication.OwnerKey(user), workId), ct);
        if (entry is null) return TypedResults.NoContent();

        if (fromLibrary) entry.AddedToLibraryAt = null;
        else entry.SetReading(null);
        if (entry.AddedToLibraryAt is null && entry.State is null) session.Delete(entry);

        try { await session.SaveChangesAsync(ct); }
        catch (ConcurrencyException) { return EntryChanged(); }
        return TypedResults.NoContent();
    }

    public static Task<Results<NoContent, NotFound, ProblemHttpResult>> UpdateReview(
        string workId, UpdateBookReviewRequest input, ClaimsPrincipal user, IDocumentStore store, CancellationToken ct) =>
        UpdateEntry(workId, input, null, user, store, ct);

    public static Task<Results<NoContent, NotFound, ProblemHttpResult>> UpdateReadingState(
        string workId, UpdateBookReadingStateRequest input, ClaimsPrincipal user, IDocumentStore store, CancellationToken ct) =>
        UpdateEntry(workId, input, input.State, user, store, ct);

    public static async Task<Results<Ok<BookGalleryEntry>, NotFound, ProblemHttpResult>> UpdateCopy(
        string workId, UpdateBookCopyRequest input, ClaimsPrincipal user, IDocumentStore store, CancellationToken ct)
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

        if (input.LibraryAddedDate is { } date)
        {
            if (entry.AddedToLibraryAt is not { } addedAt) return LibraryDateWithoutMembership();
            if (date != DateOnly.FromDateTime(addedAt.DateTime)) entry.AddedToLibraryAt = LibraryTimestamp(date);
        }
        entry.SetCopy(copy);
        try { await session.SaveChangesAsync(ct); }
        catch (ConcurrencyException) { return EntryChanged(); }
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
        if (entry?.State is not { } currentState) return TypedResults.NotFound();
        if (state is null && !AllowsReview(currentState))
            return TypedResults.Problem(detail: "Only Read and Did Not Finish entries can be reviewed.", statusCode: 400);

        entry.SetReading(state ?? currentState, input.Rating,
            string.IsNullOrEmpty(reviewComment) ? null : reviewComment, input.StartDate, input.FinishDate);
        try { await session.SaveChangesAsync(ct); }
        catch (ConcurrencyException) { return EntryChanged(); }
        return TypedResults.NoContent();
    }

    private static ProblemHttpResult EntryChanged() =>
        TypedResults.Problem(detail: "This book changed. Reopen it to see the latest details.", statusCode: 409);

    private static ProblemHttpResult LibraryDateWithoutMembership() =>
        TypedResults.Problem(detail: "Only books in your library have a date added.", statusCode: 400);

    private static DateTimeOffset LibraryTimestamp(DateOnly date) => new(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    private static bool AllowsReview(ReadingState? state) => state is ReadingState.Read or ReadingState.DidNotFinish;

    internal static DateOnly? FinishDateOnCreate(ReadingState state, DateOnly? finishDate) =>
        finishDate ?? (AllowsReview(state) ? DateOnly.FromDateTime(DateTime.UtcNow) : null);

    internal static string? ValidateState(ReadingState? state, decimal? rating, string? reviewComment,
        DateOnly? startDate, DateOnly? finishDate)
    {
        if (state is null)
            return rating is not null || !string.IsNullOrEmpty(reviewComment) || startDate is not null || finishDate is not null
                ? "Choose a reading state before recording dates, a rating, or a review." : null;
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

internal sealed class BookWriteException(string message, int statusCode) : Exception(message)
{
    public ProblemHttpResult ToProblem() => statusCode == 503
        ? TypedResults.Problem(title: Message, statusCode: statusCode)
        : TypedResults.Problem(detail: Message, statusCode: statusCode);
}
