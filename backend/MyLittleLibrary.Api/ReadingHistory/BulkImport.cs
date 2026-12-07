using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Raven.Client.Documents;
using Raven.Client.Exceptions;

public static class BulkImportHandler
{
    public static async Task<Ok<BulkImportResponse>> Import(
        BulkImportRequest input, ClaimsPrincipal user, IDocumentStore store, OpenLibraryClient catalog,
        ILogger<BulkImportRequest> logger, CancellationToken ct)
    {
        var rows = input.Rows ?? [];
        var results = new BulkImportResult[rows.Length];
        var ownerKey = LibraryAuthentication.OwnerKey(user);
        var lookupIsbns = rows.Select(row => row?.WorkId is null ? Isbn.Normalize(row?.Isbn) : null).ToArray();

        using var session = store.OpenAsyncSession();
        var editions = await LibraryEdition.LoadByIsbnsAsync(session, lookupIsbns.OfType<string>(), ct);
        var workDocumentIds = editions.Select(edition => LibraryBook.DocumentId(edition.WorkId)).Distinct().ToArray();
        var works = workDocumentIds.Length == 0 ? [] : await session.LoadAsync<LibraryBook>(workDocumentIds, ct);
        var candidatesByIsbn = editions.SelectMany(edition => edition.Isbn10.Concat(edition.Isbn13)
                .Select(Isbn.Normalize).OfType<string>().Distinct().Select(isbn => (isbn, edition)))
            .ToLookup(match => match.isbn, match => match.edition, StringComparer.Ordinal);
        var pageFallbackWorkIds = lookupIsbns.Where((isbn, index) => isbn is not null && rows[index]?.PageCount is null)
            .OfType<string>().Distinct().SelectMany(isbn => candidatesByIsbn[isbn])
            .Where(edition => edition.PageCount is null or <= 0).Select(edition => edition.WorkId).Distinct().ToArray();
        var siblingPages = (pageFallbackWorkIds.Length == 0 ? [] : await LibraryEdition.LoadForWorksAsync(session, pageFallbackWorkIds, ct))
            .Where(edition => edition.PageCount > 0).ToLookup(edition => edition.WorkId, edition => edition.PageCount, StringComparer.Ordinal);

        for (var index = 0; index < rows.Length; index++)
        {
            ct.ThrowIfCancellationRequested();
            var row = rows[index];
            if (row is null)
            {
                results[index] = Failed("The import row is missing.");
                continue;
            }
            var finishDate = ReadingHistoryHandler.FinishDateOnCreate(row.State, row.FinishDate);
            if (ReadingHistoryHandler.ValidateState(row.State, row.Rating, null, row.StartDate, finishDate) is { } readingError)
            {
                results[index] = Failed(readingError);
                continue;
            }
            var supplied = new CopyDetails
            {
                CoverUrl = row.CoverUrl, PageCount = row.PageCount, Format = row.Format, Isbn = row.PersonalIsbn
            };
            if (!supplied.TryNormalize(out var copy, out var copyError))
            {
                results[index] = Failed(copyError!);
                continue;
            }

            var workId = row.WorkId?.Trim();
            if (workId is null)
            {
                if (lookupIsbns[index] is not { } isbn)
                {
                    results[index] = new() { Status = "needsLookup" };
                    continue;
                }
                // Use work ID order, not RavenDB's unspecified order for matching editions.
                var match = candidatesByIsbn[isbn]
                    .Where(edition => works.GetValueOrDefault(LibraryBook.DocumentId(edition.WorkId)) is not null)
                    .GroupBy(edition => edition.WorkId, StringComparer.Ordinal)
                    .OrderBy(group => group.Key, StringComparer.Ordinal)
                    .FirstOrDefault();
                if (match is null)
                {
                    results[index] = new() { Status = "needsLookup" };
                    continue;
                }
                workId = match.Key;
                var cover = new CopyDetails { CoverUrl = Agreed(match.Select(edition => edition.CoverUrl)) };
                var suggestedCover = cover.TryNormalize(out var normalizedCover, out _) ? normalizedCover.CoverUrl : null;
                var matchPages = match.Select(edition => edition.PageCount).Where(count => count > 0).ToArray();
                var pages = matchPages.Length == 0 ? siblingPages[workId].FirstOrDefault() : Agreed(matchPages);
                copy = new CopyDetails
                {
                    CoverUrl = copy.CoverUrl ?? suggestedCover,
                    PageCount = copy.PageCount ?? (pages > 0 ? pages : null),
                    Format = copy.Format ?? Agreed(match.Select(edition => edition.Format)),
                    Isbn = copy.Isbn
                };
            }

            try
            {
                var entry = new ReadingHistoryEntry
                {
                    OwnerKey = ownerKey,
                    WorkId = workId,
                    AddedToLibraryAt = row.IsOwned ? DateTimeOffset.UtcNow : null
                };
                entry.SetCopy(copy);
                entry.SetReading(row.State, row.Rating, startDate: row.StartDate, finishDate: finishDate);
                var saved = await ReadingHistoryHandler.SaveBookAsync(entry, row.EditionId, store, catalog, logger, ct);
                results[index] = new()
                {
                    Status = (saved.LibraryAdded, saved.HistoryAdded) switch
                    {
                        (true, true) => "libraryAndHistory",
                        (true, false) => "libraryOnly",
                        (false, true) => "historyOnly",
                        _ => "existing"
                    }
                };
            }
            catch (BookWriteException ex)
            {
                results[index] = Failed(ex.Message);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is (RavenException or HttpRequestException or TimeoutException))
            {
                logger.LogWarning(ex, "Could not save bulk import row for work {WorkId}", workId);
                results[index] = Failed("Could not save this work to your lists.");
            }
        }

        return TypedResults.Ok(new BulkImportResponse { Results = results });
    }

    private static T? Agreed<T>(IEnumerable<T> values)
    {
        var distinct = values.Distinct().Take(2).ToArray();
        return distinct.Length == 1 ? distinct[0] : default;
    }

    private static BulkImportResult Failed(string message) => new() { Status = "failed", Message = message };
}
