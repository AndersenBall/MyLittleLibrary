using Raven.Client.Documents;
using Raven.Client.Documents.Session;

// One instance per save: keep provider results across retries, never the RavenDB session.
internal sealed class CatalogStore(string workId, string? editionId, OpenLibraryClient openLibrary)
{
    private LibraryBook? importedWork;
    private Dictionary<string, LibraryEdition>? importedEditions;
    private LibraryEdition? importedEdition;

    public async Task<LibraryBook?> LoadStoredWorkAsync(IAsyncDocumentSession session, CancellationToken ct) =>
        await session.LoadAsync<LibraryBook>(LibraryBook.DocumentId(workId), ct);

    public async Task<LibraryBook> StageAsync(IAsyncDocumentSession session, LibraryBook? work, CancellationToken ct)
    {
        var workCreated = work is null;
        try
        {
            if (work is null)
            {
                importedWork ??= await openLibrary.FetchWorkMetadataAsync(workId, ct)
                    ?? throw new BookWriteException("Open Library could not find this work.", 404);
                work = importedWork;
                await session.StoreAsync(work, string.Empty, LibraryBook.DocumentId(workId), ct);
            }

            var selectedId = editionId is null ? null : LibraryEdition.DocumentId(editionId);
            var selectedInImport = false;
            if (workCreated || !work.EditionsImported)
            {
                importedEditions ??= await openLibrary.FetchAllEditionsAsync(workId, ct);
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
                    importedEdition ??= await openLibrary.FetchEditionAsync(workId, editionId, ct)
                        ?? throw new BookWriteException("This edition does not belong to the selected work.", 404);
                    await session.StoreAsync(importedEdition, string.Empty, selectedId, ct);
                }
            }

            return work;
        }
        catch (CatalogUnavailableException ex)
        {
            throw new BookWriteException(ex.Message, 503);
        }
    }

    public static async Task EnrichGenresAsync(string workId, IDocumentStore store, OpenLibraryClient openLibrary, ILogger logger)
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