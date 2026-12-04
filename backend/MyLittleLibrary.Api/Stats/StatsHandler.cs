using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Raven.Client.Documents;

public static class StatsHandler
{
    public static async Task<Ok<LibraryStats>> GetStats(ClaimsPrincipal user, IDocumentStore store, CancellationToken ct)
    {
        var ownerKey = LibraryAuthentication.OwnerKey(user);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var pastYearStart = today.AddYears(-1);
        using var session = store.OpenAsyncSession();
        var history = await session.Query<ReadingHistoryEntry>()
            .Customize(query => query.WaitForNonStaleResults(TimeSpan.FromSeconds(10)))
            .Where(entry => entry.OwnerKey == ownerKey && entry.State == ReadingState.Read)
            .Select(entry => new { entry.PageCount, entry.FinishDate })
            .ToListAsync(ct);
        var finished = history.Where(entry => entry.FinishDate is { } end && end.Year == today.Year && end <= today).ToArray();
        var monthlyCounts = new int[12];
        foreach (var entry in finished)
            monthlyCounts[entry.FinishDate!.Value.Month - 1]++;

        var shelf = await session.Query<LibraryEntry>()
            .Customize(query => query.WaitForNonStaleResults(TimeSpan.FromSeconds(10)))
            .Where(entry => entry.OwnerKey == ownerKey)
            .Select(entry => new { entry.WorkId })
            .ToListAsync(ct);
        var shelfWorkIds = shelf.Select(entry => entry.WorkId).Distinct(StringComparer.Ordinal).ToArray();
        var works = shelfWorkIds.Length == 0
            ? new Dictionary<string, LibraryBook>(StringComparer.Ordinal)
            : await session.LoadAsync<LibraryBook>(shelfWorkIds.Select(LibraryBook.DocumentId), ct);

        var genreCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var booksWithoutGenres = 0;
        foreach (var workId in shelf.Select(entry => entry.WorkId))
        {
            var genres = (works.GetValueOrDefault(LibraryBook.DocumentId(workId))?.Genres ?? [])
                .Where(label => !string.IsNullOrWhiteSpace(label))
                .Select(label => label.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (genres.Length == 0) booksWithoutGenres++;
            foreach (var genre in genres)
                genreCounts[genre] = genreCounts.GetValueOrDefault(genre) + 1;
        }

        var pagesRead = finished.Sum(entry => (long)Math.Max(0, entry.PageCount ?? 0));
        return TypedResults.Ok(new LibraryStats(today.Year, history.Count,
            history.Count(entry => entry.FinishDate is { } end && end >= pastYearStart && end <= today),
            pagesRead, shelf.Count, history.Count(entry => entry.FinishDate is null), monthlyCounts, booksWithoutGenres,
            genreCounts.OrderByDescending(genre => genre.Value).ThenBy(genre => genre.Key, StringComparer.OrdinalIgnoreCase)
                .Select(genre => new GenreCount(genre.Key, genre.Value)).ToArray()));
    }
}

public sealed record LibraryStats(int Year, int BooksRead, int BooksReadInPastYear, long PagesRead, int LibraryBooks,
    int BooksWithoutFinishDate, int[] BooksReadByMonth, int BooksWithoutGenres, GenreCount[] Genres);

public sealed record GenreCount(string Name, int Count);
