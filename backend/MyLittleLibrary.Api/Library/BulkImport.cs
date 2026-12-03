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
    public required string Isbn { get; init; }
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
}

public static class BulkImportHandler
{
    public static async Task<Ok<BulkImportResponse>> Import(
        BulkImportRequest input, ClaimsPrincipal user, IDocumentStore store, ILogger<BulkImportRequest> logger, CancellationToken ct)
    {
        var rows = input.Rows ?? [];
        var results = new BulkImportResult[rows.Length];
        var ownerKey = LibraryAuthentication.OwnerKey(user);

        using var session = store.OpenAsyncSession();
        var requestedIsbns = rows.Select(row => Isbn13(row?.Isbn)).OfType<string>().Distinct().ToArray();
        var isbn10s = requestedIsbns.Where(isbn => isbn.StartsWith("978", StringComparison.Ordinal))
            .Select(Isbn10).ToArray();
        var editions = requestedIsbns.Length == 0 ? [] : await session.Advanced.AsyncDocumentQuery<LibraryEdition>()
            .OpenSubclause().WhereIn(nameof(LibraryEdition.Isbn13), requestedIsbns)
            .OrElse().WhereIn(nameof(LibraryEdition.Isbn10), isbn10s).CloseSubclause()
            .WaitForNonStaleResults(TimeSpan.FromSeconds(10)).Take(int.MaxValue).ToListAsync(ct);
        var workIds = editions.Select(edition => edition.WorkId).Distinct(StringComparer.Ordinal).ToArray();
        var works = workIds.Length == 0
            ? new Dictionary<string, LibraryBook>(StringComparer.Ordinal)
            : await session.LoadAsync<LibraryBook>(workIds.Select(LibraryBook.DocumentId), ct);

        var candidatesByIsbn = new Dictionary<string, List<StoredEdition>>(StringComparer.Ordinal);
        foreach (var edition in editions)
        {
            var canonicalIsbns = edition.Isbn10.Concat(edition.Isbn13)
                .Select(Isbn13)
                .OfType<string>()
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (canonicalIsbns.Length == 0) continue;

            var stored = new StoredEdition(edition, works.TryGetValue(LibraryBook.DocumentId(edition.WorkId), out var work) ? work : null);
            foreach (var isbn in canonicalIsbns)
            {
                if (!candidatesByIsbn.TryGetValue(isbn, out var candidates))
                    candidatesByIsbn.Add(isbn, candidates = []);
                candidates.Add(stored);
            }
        }

        var ownerEditionIds = editions
            .Select(edition => edition.EditionId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var libraryEntries = ownerEditionIds.Length == 0
            ? new Dictionary<string, LibraryEntry>(StringComparer.Ordinal)
            : await session.LoadAsync<LibraryEntry>(ownerEditionIds.Select(editionId => LibraryEntry.DocumentId(ownerKey, editionId)), ct);
        var readEntries = ownerEditionIds.Length == 0
            ? new Dictionary<string, ReadingHistoryEntry>(StringComparer.Ordinal)
            : await session.LoadAsync<ReadingHistoryEntry>(ownerEditionIds.Select(editionId => ReadingHistoryEntry.DocumentId(ownerKey, editionId)), ct);

        var savedEditions = new HashSet<string>(StringComparer.Ordinal);
        var now = DateTimeOffset.UtcNow;

        for (var index = 0; index < rows.Length; index++)
        {
            ct.ThrowIfCancellationRequested();
            var row = rows[index];
            var isbn = Isbn13(row?.Isbn);
            if (row is null || isbn is null)
            {
                results[index] = Failed("A valid ISBN-13 is required.");
                continue;
            }
            var finishDate = ReadingHistoryHandler.FinishDateOnCreate(row.State, row.FinishDate);
            if (ReadingHistoryHandler.ValidateState(row.State, row.Rating, null, row.StartDate, finishDate) is { } error)
            {
                results[index] = Failed(error);
                continue;
            }

            if (!candidatesByIsbn.TryGetValue(isbn, out var candidates))
            {
                results[index] = new() { Status = "needsLookup" };
                continue;
            }
            var distinctCandidates = candidates
                .GroupBy(candidate => candidate.Edition.EditionId, StringComparer.Ordinal)
                .Select(group => group.First())
                .ToArray();
            if (distinctCandidates.Length != 1)
            {
                results[index] = Failed("More than one stored edition matched this ISBN.");
                continue;
            }

            var match = distinctCandidates[0];
            if (match.Work is null)
            {
                results[index] = new() { Status = "needsLookup" };
                continue;
            }

            var editionId = match.Edition.EditionId;
            var libraryId = LibraryEntry.DocumentId(ownerKey, editionId);
            var historyId = ReadingHistoryEntry.DocumentId(ownerKey, editionId);
            if (savedEditions.Contains(editionId) || libraryEntries.GetValueOrDefault(libraryId) is not null ||
                readEntries.GetValueOrDefault(historyId) is not null)
            {
                results[index] = new() { Status = "existing" };
                continue;
            }

            try
            {
                // One transaction per book. Empty change vectors make both writes create-only.
                using var writeSession = store.OpenAsyncSession();
                if (row.IsOwned)
                    await writeSession.StoreAsync(new LibraryEntry
                    {
                        OwnerKey = ownerKey,
                        EditionId = LibraryEdition.DocumentId(editionId),
                        AddedAt = now
                    }, string.Empty, libraryId, ct);

                await writeSession.StoreAsync(new ReadingHistoryEntry
                {
                    OwnerKey = ownerKey,
                    WorkId = match.Edition.WorkId,
                    EditionId = editionId,
                    State = row.State,
                    Rating = row.Rating,
                    StartDate = row.StartDate,
                    FinishDate = finishDate
                }, string.Empty, historyId, ct);
                await writeSession.SaveChangesAsync(ct);
                savedEditions.Add(editionId);
                results[index] = new() { Status = row.IsOwned ? "libraryAndHistory" : "historyOnly" };
            }
            catch (ConcurrencyException)
            {
                results[index] = Failed("The library changed while this book was being imported.");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is (RavenException or HttpRequestException or TimeoutException))
            {
                logger.LogWarning(ex, "Could not save bulk import row for edition {EditionId}", editionId);
                results[index] = Failed("Could not save this book to your lists.");
            }
        }

        return TypedResults.Ok(new BulkImportResponse { Results = results });
    }

    private static BulkImportResult Failed(string message) => new() { Status = "failed", Message = message };

    private static string? Isbn13(string? value)
    {
        if (value is null) return null;
        var isbn = string.Concat(value.Where(c => !char.IsWhiteSpace(c) && c != '-')).ToUpperInvariant();
        string digits;
        if (isbn.Length == 10 && isbn.All(c => c is >= '0' and <= '9' || c == 'X'))
        {
            if (isbn[..9].Any(c => c == 'X')) return null;
            var sum10 = isbn.Select((character, index) => (character == 'X' ? 10 : character - '0') * (10 - index)).Sum();
            if (sum10 % 11 != 0) return null;
            digits = "978" + isbn[..9];
        }
        else if (isbn.Length == 13 && (isbn.StartsWith("978", StringComparison.Ordinal) || isbn.StartsWith("979", StringComparison.Ordinal)) && isbn.All(c => c is >= '0' and <= '9'))
        {
            digits = isbn;
        }
        else return null;

        var sum13 = digits[..12].Select((character, index) => (character - '0') * (index % 2 == 0 ? 1 : 3)).Sum();
        var check = (10 - sum13 % 10) % 10;
        if (digits.Length == 12) return digits + check;
        return digits[^1] - '0' == check ? digits : null;
    }

    private static string Isbn10(string isbn13)
    {
        var digits = isbn13.Substring(3, 9);
        var sum = digits.Select((digit, index) => (digit - '0') * (10 - index)).Sum();
        var check = (11 - sum % 11) % 11;
        return digits + (check == 10 ? "X" : check.ToString());
    }

    private sealed record StoredEdition(LibraryEdition Edition, LibraryBook? Work);
}
