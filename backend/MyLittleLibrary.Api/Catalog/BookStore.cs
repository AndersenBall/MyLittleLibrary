using Microsoft.AspNetCore.Http.HttpResults;
using Raven.Client.Documents;
using Raven.Client.Exceptions;

internal static class BookStore
{
    // Missing catalog documents and the requested personal entries commit together.
    public static async Task<(LibraryBook Work, LibraryEntry? Shelf, ReadingHistoryEntry? History,
        bool ShelfCreated, bool HistoryCreated)> SaveAsync(
        string workId,
        string? editionId,
        string ownerKey,
        IDocumentStore store,
        OpenLibraryClient catalog,
        ILogger logger,
        Func<LibraryEntry>? createShelf,
        Func<ReadingHistoryEntry>? createHistory,
        CancellationToken ct)
    {
        workId = workId?.Trim() ?? string.Empty;
        if (!LibraryBook.IsValidWorkId(workId))
            throw new BookWriteException("A valid Open Library work ID is required.", 400);

        editionId = editionId?.Trim();
        if (editionId is not null && !LibraryEdition.IsValidEditionId(editionId))
            throw new BookWriteException("A valid Open Library edition ID is required when choosing an edition.", 400);

        LibraryBook? importedWork = null;
        LibraryEdition? importedEdition = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            using var session = store.OpenAsyncSession();
            var work = await session.LoadAsync<LibraryBook>(LibraryBook.DocumentId(workId), ct);
            var shelf = createShelf is null
                ? null
                : await session.LoadAsync<LibraryEntry>(LibraryEntry.DocumentId(ownerKey, workId), ct);
            var history = createHistory is null
                ? null
                : await session.LoadAsync<ReadingHistoryEntry>(ReadingHistoryEntry.DocumentId(ownerKey, workId), ct);

            if (work is not null && (createShelf is null || shelf is not null) && (createHistory is null || history is not null))
                return (work, shelf, history, false, false);

            var workCreated = false;
            var shelfCreated = false;
            var historyCreated = false;

            if (work is null)
            {
                importedWork ??= await LoadWorkAsync(workId, catalog, ct);
                work = importedWork;
                await session.StoreAsync(work, string.Empty, LibraryBook.DocumentId(workId), ct);
                workCreated = true;
            }

            if (editionId is not null)
            {
                var id = LibraryEdition.DocumentId(editionId);
                var edition = await session.LoadAsync<LibraryEdition>(id, ct);
                if (edition is not null && edition.WorkId != workId)
                    throw new BookWriteException("This edition does not belong to the selected work.", 404);
                if (edition is null)
                {
                    importedEdition ??= await LoadEditionAsync(workId, editionId, catalog, ct);
                    await session.StoreAsync(importedEdition, string.Empty, id, ct);
                }
            }
            if (createShelf is not null && shelf is null)
            {
                shelf = createShelf();
                await session.StoreAsync(shelf, string.Empty, LibraryEntry.DocumentId(ownerKey, workId), ct);
                shelfCreated = true;
            }

            if (createHistory is not null && history is null)
            {
                history = createHistory();
                await session.StoreAsync(history, string.Empty, ReadingHistoryEntry.DocumentId(ownerKey, workId), ct);
                historyCreated = true;
            }


            try
            {
                await session.SaveChangesAsync(ct);
                if (workCreated) _ = Task.Run(() => EnrichGenresAsync(workId, store, catalog, logger));
                return (work, shelf, history, shelfCreated, historyCreated);
            }
            catch (ConcurrencyException)
            {
                // Reopen the session and return the winning create-only documents on the next attempt.
            }
        }

        throw new BookWriteException("The book write conflicted and could not be read back.", 409);
    }

    private static async Task<LibraryBook> LoadWorkAsync(string workId, OpenLibraryClient catalog, CancellationToken ct)
    {
        try
        {
            return await catalog.FetchWorkMetadataAsync(workId, ct)
                ?? throw new BookWriteException("Open Library could not find this work.", 404);
        }
        catch (CatalogUnavailableException ex)
        {
            throw new BookWriteException(ex.Message, 503);
        }
    }

    private static async Task<LibraryEdition> LoadEditionAsync(string workId, string editionId, OpenLibraryClient catalog, CancellationToken ct)
    {
        try
        {
            return await catalog.FetchEditionAsync(workId, editionId, ct)
                ?? throw new BookWriteException("This edition does not belong to the selected work.", 404);
        }
        catch (CatalogUnavailableException ex)
        {
            throw new BookWriteException(ex.Message, 503);
        }
    }

    private static async Task EnrichGenresAsync(string workId, IDocumentStore store, OpenLibraryClient catalog, ILogger logger)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            var genres = await catalog.FetchGenresAsync(workId, timeout.Token);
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

internal sealed class BookWriteException(string message, int statusCode) : Exception(message)
{
    public ProblemHttpResult ToProblem() => statusCode == 503
        ? TypedResults.Problem(title: Message, statusCode: statusCode)
        : TypedResults.Problem(detail: Message, statusCode: statusCode);
}
