using System.Security.Claims;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.HttpResults;
using Raven.Client.Documents;
using Raven.Client.Documents.Session;
using Raven.Client.Exceptions;

public sealed class BulkImportRequest
{
    public required BulkImportRow[] Rows { get; init; }
}

public sealed class BulkImportRow
{
    public required string Isbn { get; init; }
    public required bool IsOwned { get; init; }
    public bool IsRead { get; init; }
    // Required on the wire. Null is reserved for legacy no-history rows;
    // new StoryGraph imports always send the mapped state.
    public required ReadingState? State { get; init; }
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
        BulkImportRequest input, ClaimsPrincipal user, IDocumentStore store, CancellationToken ct)
    {
        var rows = input.Rows ?? [];
        var results = new BulkImportResult[rows.Length];
        var ownerKey = LibraryAuthentication.OwnerKey(user);

        using var session = store.OpenAsyncSession();
        var requestedIsbns = rows.Select(row => Isbn13(row.Isbn)).OfType<string>().Distinct().ToArray();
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

        var pendingWrites = new List<int>();
        var pendingLibraryEntries = new HashSet<string>(StringComparer.Ordinal);
        var pendingReadEntries = new HashSet<string>(StringComparer.Ordinal);
        var now = DateTimeOffset.UtcNow;

        for (var index = 0; index < rows.Length; index++)
        {
            var row = rows[index];
            var isbn = Isbn13(row.Isbn);
            if (isbn is null)
            {
                results[index] = Failed("A valid ISBN-13 is required.");
                continue;
            }
            if (!IsValidRating(row.Rating))
            {
                results[index] = Failed("Choose a rating from 1 to 5 stars in half-star increments.");
                continue;
            }
            var state = row.State ?? (row.IsRead ? ReadingState.Read : (ReadingState?)null);
            if (state is ReadingState.ToBeRead && (row.StartDate is not null || row.FinishDate is not null || row.Rating is not null))
            {
                results[index] = Failed("To Be Read entries cannot have review metadata.");
                continue;
            }
            if (state is ReadingState.CurrentlyReading && (row.FinishDate is not null || row.Rating is not null))
            {
                results[index] = Failed("Currently Reading entries cannot have a rating or finish date.");
                continue;
            }
            if ((state is ReadingState.DidNotFinish or ReadingState.Read) && row.StartDate > (row.FinishDate ?? DateOnly.FromDateTime(now.UtcDateTime)))
            {
                results[index] = Failed("The finish date cannot be before the start date.");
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
            var hasLibraryEntry = libraryEntries.GetValueOrDefault(LibraryEntry.DocumentId(ownerKey, editionId)) is not null;
            var hasReadEntry = readEntries.GetValueOrDefault(ReadingHistoryEntry.DocumentId(ownerKey, editionId)) is not null;
            var hasPendingLibraryEntry = pendingLibraryEntries.Contains(editionId);
            var hasPendingReadEntry = pendingReadEntries.Contains(editionId);
            if (hasLibraryEntry || hasReadEntry || hasPendingLibraryEntry || hasPendingReadEntry)
            {
                // A duplicate that depends on this request's pending write must be
                // reported as failed if the batch's create-only save conflicts.
                if (hasPendingLibraryEntry || hasPendingReadEntry) pendingWrites.Add(index);
                results[index] = Existing();
                continue;
            }

            if (!row.IsOwned)
            {
                if (state is null)
                {
                    results[index] = new() { Status = "notOwned" };
                    continue;
                }

                await session.StoreAsync(new ReadingHistoryEntry
                {
                    OwnerKey = ownerKey,
                    WorkId = match.Edition.WorkId,
                    EditionId = editionId,
                    State = state ?? ReadingState.Read,
                    Rating = row.Rating,
                    StartDate = row.StartDate,
                    FinishDate = state is ReadingState.Read or ReadingState.DidNotFinish
                        ? row.FinishDate ?? DateOnly.FromDateTime(now.UtcDateTime)
                        : row.FinishDate
                }, string.Empty, ReadingHistoryEntry.DocumentId(ownerKey, editionId), ct);
                pendingReadEntries.Add(editionId);
                pendingWrites.Add(index);
                results[index] = new() { Status = "readOnly" };
                continue;
            }

            await session.StoreAsync(new LibraryEntry
            {
                OwnerKey = ownerKey,
                EditionId = LibraryEdition.DocumentId(editionId),
                AddedAt = now
            }, string.Empty, LibraryEntry.DocumentId(ownerKey, editionId), ct);
            pendingLibraryEntries.Add(editionId);

            if (state is not null)
            {
                await session.StoreAsync(new ReadingHistoryEntry
                {
                    OwnerKey = ownerKey,
                    WorkId = match.Edition.WorkId,
                    EditionId = editionId,
                    State = state.Value,
                    Rating = row.Rating,
                    StartDate = row.StartDate,
                    FinishDate = state is ReadingState.Read or ReadingState.DidNotFinish
                        ? row.FinishDate ?? DateOnly.FromDateTime(now.UtcDateTime)
                        : row.FinishDate
                }, string.Empty, ReadingHistoryEntry.DocumentId(ownerKey, editionId), ct);
                pendingReadEntries.Add(editionId);
                results[index] = new() { Status = state == ReadingState.Read ? "markedRead" : "added" };
            }
            else
            {
                results[index] = new() { Status = "added" };
            }
            pendingWrites.Add(index);
        }

        try
        {
            await session.SaveChangesAsync(ct);
        }
        catch (ConcurrencyException)
        {
            foreach (var index in pendingWrites)
                results[index] = Failed("The library changed while this import was running.");
        }

        return TypedResults.Ok(new BulkImportResponse { Results = results });
    }

    private static BulkImportResult Existing() => new() { Status = "existing" };
    private static BulkImportResult Failed(string message) => new() { Status = "failed", Message = message };

    private static bool IsValidRating(decimal? rating) => rating is null || rating is >= 1 and <= 5 && rating % 0.5m == 0;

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
