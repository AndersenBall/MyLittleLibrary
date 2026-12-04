using System.Security.Claims;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.HttpResults;
using Raven.Client.Documents;
using Raven.Client.Exceptions;

public sealed class BulkImportRequest
{
    public required BulkImportRow[] Rows { get; init; }
}

public sealed class BulkImportRow
{
    public string? Isbn { get; init; } // Lookup only, not a personal copy field.
    public string? WorkId { get; init; } // Set when the browser resolved the work from the catalog.
    public string? EditionId { get; init; } // A single resolved catalog suggestion, not a personal field.
    public string? PersonalIsbn { get; init; }
    public string? CoverUrl { get; init; }
    public int? PageCount { get; init; }
    public EditionFormat? Format { get; init; }
    public required bool IsOwned { get; init; }
    public required ReadingState State { get; init; }
    public decimal? Rating { get; init; }
    public DateOnly? StartDate { get; init; }
    public DateOnly? FinishDate { get; init; }
}

public sealed class BulkImportResponse
{
    public required BulkImportResult[] Results { get; init; }
}

public sealed class BulkImportResult
{
    public required string Status { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? RequiresTitleAuthor { get; init; }
}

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
        var editions = await Isbn.FindEditionsAsync(session, lookupIsbns.OfType<string>(), ct);
        var workDocumentIds = editions.Select(edition => LibraryBook.DocumentId(edition.WorkId)).Distinct().ToArray();
        var works = workDocumentIds.Length == 0 ? [] : await session.LoadAsync<LibraryBook>(workDocumentIds, ct);
        var candidatesByIsbn = editions.SelectMany(edition => edition.Isbn10.Concat(edition.Isbn13)
                .Select(Isbn.Normalize).OfType<string>().Distinct().Select(isbn => (isbn, edition)))
            .ToLookup(match => match.isbn, match => match.edition, StringComparer.Ordinal);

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
                var candidates = candidatesByIsbn[isbn].ToArray();
                var candidateWorks = candidates.Select(edition => edition.WorkId).Distinct(StringComparer.Ordinal).ToArray();
                if (candidateWorks.Length > 1)
                {
                    results[index] = new()
                    {
                        Status = "needsLookup", RequiresTitleAuthor = true,
                        Message = "This ISBN matches more than one stored work."
                    };
                    continue;
                }
                if (candidateWorks.Length == 0 || works.GetValueOrDefault(LibraryBook.DocumentId(candidateWorks[0])) is null)
                {
                    results[index] = new() { Status = "needsLookup" };
                    continue;
                }
                workId = candidateWorks[0];
                var cover = new CopyDetails { CoverUrl = Agreed(candidates.Select(edition => edition.CoverUrl)) };
                var suggestedCover = cover.TryNormalize(out var normalizedCover, out _) ? normalizedCover.CoverUrl : null;
                var pages = Agreed(candidates.Select(edition => edition.PageCount));
                copy = new CopyDetails
                {
                    CoverUrl = copy.CoverUrl ?? suggestedCover,
                    PageCount = copy.PageCount ?? (pages > 0 ? pages : null),
                    Format = copy.Format ?? Agreed(candidates.Select(edition => (EditionFormat?)edition.Format)),
                    Isbn = copy.Isbn
                };
            }

            try
            {
                // The same create-only transaction handles both cached matches and resolved catalog rows.
                var saved = await BookStore.SaveAsync(workId, row.EditionId, ownerKey, store, catalog, logger,
                    row.IsOwned ? () =>
                    {
                        var entry = new LibraryEntry { OwnerKey = ownerKey, WorkId = workId, AddedAt = DateTimeOffset.UtcNow };
                        entry.SetCopy(copy);
                        return entry;
                    } : null,
                    () =>
                    {
                        var entry = new ReadingHistoryEntry
                        {
                            OwnerKey = ownerKey, WorkId = workId, State = row.State,
                            Rating = row.Rating, StartDate = row.StartDate, FinishDate = finishDate
                        };
                        entry.SetCopy(copy);
                        return entry;
                    }, ct);
                results[index] = new()
                {
                    Status = (saved.ShelfCreated, saved.HistoryCreated) switch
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
