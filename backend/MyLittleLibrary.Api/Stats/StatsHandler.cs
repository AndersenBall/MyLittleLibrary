using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Raven.Client.Documents;

public static class StatsHandler
{
    public static async Task<Results<Ok<LibraryStats>, ValidationProblem>> GetStats(
        int? year, int? month, ClaimsPrincipal user, IDocumentStore store, CancellationToken ct)
    {
        if (year is < 1 or > 9999)
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { [nameof(year)] = ["Year must be between 1 and 9999."] });
        if (month is < 1 or > 12)
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { [nameof(month)] = ["Month must be between 1 and 12."] });

        var ownerKey = LibraryAuthentication.OwnerKey(user);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var selectedYear = year ?? today.Year;
        var pastYearStart = today.AddYears(-1);
        using var session = store.OpenAsyncSession();
        var entries = await session.Query<ReadingHistoryEntry>()
            .Customize(query => query.WaitForNonStaleResults(TimeSpan.FromSeconds(10)))
            .Where(entry => entry.OwnerKey == ownerKey)
            .Select(entry => new { entry.WorkId, entry.AddedToLibraryAt, entry.State, entry.PageCount, entry.FinishDate })
            .ToListAsync(ct);
        var history = entries.Where(entry => entry.State == ReadingState.Read).ToArray();
        var datedReads = history.Where(entry => entry.FinishDate is { } end && end <= today).ToArray();
        var finishedInYear = datedReads.Where(entry => entry.FinishDate!.Value.Year == selectedYear).ToArray();
        var finished = finishedInYear.Where(entry => month is null || entry.FinishDate!.Value.Month == month).ToArray();
        var monthlyCounts = new int[12];
        foreach (var entry in finishedInYear)
            monthlyCounts[entry.FinishDate!.Value.Month - 1]++;

        var shelf = entries.Where(entry => entry.AddedToLibraryAt is not null).ToArray();
        var addedDates = shelf.Select(entry => DateOnly.FromDateTime(entry.AddedToLibraryAt!.Value.UtcDateTime))
            .Where(date => date <= today).ToArray();
        var booksAdded = addedDates.Count(date => date.Year == selectedYear && (month is null || date.Month == month));
        var availableYears = datedReads.Select(entry => entry.FinishDate!.Value.Year)
            .Concat(addedDates.Select(date => date.Year)).Append(today.Year).Distinct().OrderDescending().ToArray();

        var shelfWorkIds = shelf.Select(entry => entry.WorkId).ToArray();
        var finishedWorkIds = finished.Select(entry => entry.WorkId).ToArray();
        var workIds = shelfWorkIds.Union(finishedWorkIds, StringComparer.Ordinal).Select(LibraryBook.DocumentId).ToArray();
        var works = workIds.Length == 0
            ? new Dictionary<string, LibraryBook>(StringComparer.Ordinal)
            : await session.LoadAsync<LibraryBook>(workIds, ct);
        var (shelfGenres, shelfBooksWithoutGenres) = CountGenres(shelfWorkIds, works);
        var (genresRead, finishedBooksWithoutGenres) = CountGenres(finishedWorkIds, works);

        var pagesRead = finished.Sum(entry => (long)Math.Max(0, entry.PageCount ?? 0));
        return TypedResults.Ok(new LibraryStats(selectedYear, history.Length,
            datedReads.Count(entry => entry.FinishDate!.Value >= pastYearStart),
            pagesRead, shelfWorkIds.Length, history.Count(entry => entry.FinishDate is null), monthlyCounts, shelfBooksWithoutGenres,
            shelfGenres, availableYears, booksAdded, genresRead, finishedBooksWithoutGenres));
    }

    private static (GenreCount[] Counts, int BooksWithoutGenres) CountGenres(
        IEnumerable<string> workIds, Dictionary<string, LibraryBook> works)
    {
        var genreCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var booksWithoutGenres = 0;
        foreach (var workId in workIds)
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

        return (genreCounts.OrderByDescending(genre => genre.Value).ThenBy(genre => genre.Key, StringComparer.OrdinalIgnoreCase)
            .Select(genre => new GenreCount(genre.Key, genre.Value)).ToArray(), booksWithoutGenres);
    }
}

public sealed record LibraryStats(int Year, int BooksRead, int BooksReadInPastYear, long PagesRead, int LibraryBooks,
    int BooksWithoutFinishDate, int[] BooksReadByMonth, int BooksWithoutGenres, GenreCount[] Genres,
    int[] AvailableYears, int BooksAddedToLibrary, GenreCount[] GenresRead, int FinishedBooksWithoutGenres);

public sealed record GenreCount(string Name, int Count);
