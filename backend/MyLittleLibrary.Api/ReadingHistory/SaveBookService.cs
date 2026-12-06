using Microsoft.AspNetCore.Http.HttpResults;
using Raven.Client.Documents;
using Raven.Client.Documents.Session;
using Raven.Client.Exceptions;

internal static class SaveBookService
{
    // Catalog documents and the personal book commit together.
    public static async Task<(LibraryBook Work, ReadingHistoryEntry Entry, bool Created, bool LibraryAdded, bool HistoryAdded)> SaveAsync(
        ReadingHistoryEntry requested, string? editionId, IDocumentStore store, OpenLibraryClient openLibrary,
        ILogger logger, CancellationToken ct)
    {
        var workId = requested.WorkId;
        if (!LibraryBook.IsValidWorkId(workId))
            throw new BookWriteException("A valid Open Library work ID is required.", 400);
        var entryId = ReadingHistoryEntry.DocumentId(requested.OwnerKey, workId);

        editionId = editionId?.Trim();
        if (editionId is not null && !LibraryEdition.IsValidEditionId(editionId))
            throw new BookWriteException("A valid Open Library edition ID is required when choosing an edition.", 400);

        var catalog = new CatalogStore(workId, editionId, openLibrary);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            using var session = store.OpenAsyncSession();
            session.Advanced.OptimisticConcurrencyMode = OptimisticConcurrencyMode.Writes;
            var work = await catalog.LoadStoredWorkAsync(session, ct);
            var entry = await session.LoadAsync<ReadingHistoryEntry>(entryId, ct);
            var libraryAdded = requested.AddedToLibraryAt is not null && entry?.AddedToLibraryAt is null;
            var historyAdded = requested.State is not null && entry?.State is null;
            if (work is { EditionsImported: true } && entry is not null && !libraryAdded && !historyAdded)
                return (work, entry, false, false, false);

            var workCreated = work is null;
            work = await catalog.StageAsync(session, work, ct);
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
                if (workCreated) _ = Task.Run(() => CatalogStore.EnrichGenresAsync(workId, store, openLibrary, logger));
                return (work, entry, created, libraryAdded, historyAdded);
            }
            catch (ConcurrencyException)
            {
                // Reload winning documents before retrying; retain the fetched catalog pages.
            }
        }

        throw new BookWriteException("The book write conflicted and could not be read back.", 409);
    }
}

internal sealed class BookWriteException(string message, int statusCode) : Exception(message)
{
    public ProblemHttpResult ToProblem() => statusCode == 503
        ? TypedResults.Problem(title: Message, statusCode: statusCode)
        : TypedResults.Problem(detail: Message, statusCode: statusCode);
}
