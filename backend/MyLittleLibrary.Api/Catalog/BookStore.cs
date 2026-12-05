using Microsoft.AspNetCore.Http.HttpResults;
using Raven.Client.Documents;
using Raven.Client.Documents.Session;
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
        Dictionary<string, LibraryEdition>? importedEditions = null;
        LibraryEdition? importedEdition = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            using var session = store.OpenAsyncSession();
            session.Advanced.OptimisticConcurrencyMode = OptimisticConcurrencyMode.Writes;
            var work = await session.LoadAsync<LibraryBook>(LibraryBook.DocumentId(workId), ct);
            var shelf = createShelf is null
                ? null
                : await session.LoadAsync<LibraryEntry>(LibraryEntry.DocumentId(ownerKey, workId), ct);
            var history = createHistory is null
                ? null
                : await session.LoadAsync<ReadingHistoryEntry>(ReadingHistoryEntry.DocumentId(ownerKey, workId), ct);

            if (work is { EditionsImported: true } &&
                (createShelf is null || shelf is not null) && (createHistory is null || history is not null))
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

            var selectedId = editionId is null ? null : LibraryEdition.DocumentId(editionId);
            var selectedInImport = false;
            if (workCreated || !work.EditionsImported)
            {
                importedEditions ??= await LoadAllEditionsAsync(workId, catalog, ct);
                var existing = await session.LoadAsync<LibraryEdition>(importedEditions.Keys, ct);
                foreach (var (id, edition) in importedEditions)
                {
                    if (existing[id] is not { } savedEdition)
                        await session.StoreAsync(edition, string.Empty, id, ct);
                    else if (savedEdition.WorkId != workId)
                        throw new BookWriteException("An Open Library edition is already stored for a different work.", 409);
                }
                selectedInImport = selectedId is not null && importedEditions.ContainsKey(selectedId);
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
                    importedEdition ??= await LoadEditionAsync(workId, editionId, catalog, ct);
                    await session.StoreAsync(importedEdition, string.Empty, selectedId, ct);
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
                // Reload winning documents before retrying; retain the fetched catalog pages.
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

    private static async Task<Dictionary<string, LibraryEdition>> LoadAllEditionsAsync(
        string workId, OpenLibraryClient catalog, CancellationToken ct)
    {
        try
        {
            return await catalog.FetchAllEditionsAsync(workId, ct);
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
