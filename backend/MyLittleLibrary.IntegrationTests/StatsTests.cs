using System.Net;
using System.Net.Http.Json;
using Xunit;

namespace MyLittleLibrary.IntegrationTests;

public sealed class StatsTests
{
    private const string StatsPath = "/api/stats";
    private const string BooksPath = "/api/library/books";
    private const string ReadingPath = "/api/reading-history/books";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task StatsRequireAnOwnerAndReturnZerosForAnEmptyLibrary()
    {
        await using var api = new ApiScenario();
        using var anonymous = api.CreateClient(null);
        using var unauthorized = await anonymous.GetAsync(StatsPath, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        var stats = await GetStatsAsync(api.Client);
        Assert.Equal(DateTime.UtcNow.Year, stats.Year);
        Assert.Equal(0, stats.BooksRead);
        Assert.Equal(0, stats.BooksReadInPastYear);
        Assert.Equal(0, stats.PagesRead);
        Assert.Equal(0, stats.LibraryBooks);
        Assert.Equal(0, stats.BooksWithoutFinishDate);
        Assert.Equal(0, stats.BooksWithoutGenres);
        Assert.Empty(stats.Genres);
        Assert.Equal(new int[12], stats.BooksReadByMonth);
        Assert.Empty(api.Catalog.Requests);
    }

    [Fact]
    public async Task StatsUseHistorySnapshotsAndWorkGenresWithTheReadAndFinishDateRules()
    {
        await using var api = new ApiScenario();
        using var bob = api.CreateClient("Bob");
        await SeedWorksAsync(api);

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var firstOfYear = new DateOnly(today.Year, 1, 1);
        var pastYearStart = today.AddYears(-1);
        var future = today.AddDays(1);

        await CreateShelfAsync(api.Client, "OL1W", 250);
        await CreateShelfAsync(api.Client, "OL2W", 400);
        await CreateShelfAsync(bob, "OL2W", 999);

        await CreateHistoryAsync(api.Client, "OL1W", ReadingState.Read, 250, firstOfYear);
        await CreateHistoryAsync(api.Client, "OL2W", ReadingState.DidNotFinish, 400, today);
        await CreateHistoryAsync(api.Client, "OL3W", ReadingState.Read, 900, pastYearStart.AddDays(-1));
        await CreateHistoryAsync(api.Client, "OL4W", ReadingState.Read, 500, future);
        await CreateHistoryAsync(api.Client, "OL5W", ReadingState.Read, null, null);
        using var clearFinish = await api.Client.PutAsJsonAsync($"{ReadingPath}/OL5W", new { state = ReadingState.Read }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, clearFinish.StatusCode);
        await CreateHistoryAsync(bob, "OL2W", ReadingState.Read, 700, today);

        var stats = await GetStatsAsync(api.Client);
        Assert.Equal(today.Year, stats.Year);
        Assert.Equal(4, stats.BooksRead);
        Assert.Equal(1, stats.BooksReadInPastYear);
        Assert.Equal(250, stats.PagesRead);
        Assert.Equal(2, stats.LibraryBooks);
        Assert.Equal(1, stats.BooksWithoutFinishDate);
        Assert.Equal(1, stats.BooksReadByMonth[0]);
        Assert.Equal(1, stats.BooksReadByMonth.Sum());
        Assert.Equal(1, stats.BooksWithoutGenres);
        Assert.Equal(["Fantasy"], stats.Genres.Select(genre => genre.Name));
        Assert.Equal([1], stats.Genres.Select(genre => genre.Count));

        // Shelf copy edits do not change eligible pages; history copy edits do.
        using var shelfCopy = await api.Client.PutAsJsonAsync("/api/library/books/OL1W/copy", new
        {
            coverUrl = (string?)null,
            pageCount = 999,
            format = (EditionFormat?)null,
            isbn = (string?)null
        }, Ct);
        Assert.True(shelfCopy.IsSuccessStatusCode);
        Assert.Equal(250, (await GetStatsAsync(api.Client)).PagesRead);

        using var historyCopy = await api.Client.PutAsJsonAsync("/api/reading-history/books/OL1W/copy", new
        {
            coverUrl = (string?)null,
            pageCount = 260,
            format = (EditionFormat?)null,
            isbn = (string?)null
        }, Ct);
        Assert.True(historyCopy.IsSuccessStatusCode);
        Assert.Equal(260, (await GetStatsAsync(api.Client)).PagesRead);

        var otherStats = await GetStatsAsync(bob);
        Assert.Equal(1, otherStats.LibraryBooks);
        Assert.Equal(1, otherStats.BooksRead);
        Assert.Equal(1, otherStats.BooksReadInPastYear);
        Assert.Equal(700, otherStats.PagesRead);
        Assert.Equal(0, otherStats.BooksWithoutFinishDate);
        Assert.Equal(1, otherStats.BooksWithoutGenres);
        Assert.Empty(otherStats.Genres);
        Assert.Empty(api.Catalog.Requests);
    }

    [Fact]
    public async Task DatedDidNotFinishDoesNotEnterFinishedBooksOrPages()
    {
        await using var api = new ApiScenario();
        await SeedWorksAsync(api);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        await CreateHistoryAsync(api.Client, "OL1W", ReadingState.DidNotFinish, 700, today);
        await CreateHistoryAsync(api.Client, "OL2W", ReadingState.CurrentlyReading, 800, null);
        var stats = await GetStatsAsync(api.Client);

        Assert.Equal(0, stats.BooksRead);
        Assert.Equal(0, stats.BooksReadInPastYear);
        Assert.Equal(0, stats.PagesRead);
        Assert.Equal(0, stats.BooksWithoutFinishDate);
        Assert.Empty(stats.Genres);
    }

    private static async Task SeedWorksAsync(ApiScenario api)
    {
        using var session = api.Store.OpenAsyncSession();
        foreach (var (workId, title, genres) in new[]
        {
            ("OL1W", "Fantasy work", new[] { "Fantasy" }),
            ("OL2W", "Untagged work", Array.Empty<string>()),
            ("OL3W", "Old work", new[] { "Mystery" }),
            ("OL4W", "Future work", new[] { "Science Fiction" }),
            ("OL5W", "Undated work", new[] { "Fantasy" })
        })
        {
            await session.StoreAsync(new LibraryBook
            {
                WorkId = workId,
                Title = title,
                Authors = ["Author"],
                Subjects = [],
                Series = [],
                Genres = genres,
                EditionsImported = true
            }, LibraryBook.DocumentId(workId), Ct);
        }
        await session.SaveChangesAsync(Ct);
    }

    private static async Task CreateShelfAsync(HttpClient client, string workId, int pageCount)
    {
        using var response = await client.PostAsJsonAsync(BooksPath, new
        {
            workId,
            pageCount,
            coverUrl = (string?)null,
            format = EditionFormat.Print,
            isbn = (string?)null
        }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    private static async Task CreateHistoryAsync(HttpClient client, string workId, ReadingState state, int? pageCount, DateOnly? finishDate)
    {
        using var response = await client.PostAsJsonAsync(ReadingPath, new
        {
            workId,
            state,
            pageCount,
            finishDate,
            coverUrl = (string?)null,
            format = (EditionFormat?)null,
            isbn = (string?)null
        }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    private static async Task<LibraryStats> GetStatsAsync(HttpClient client)
    {
        using var response = await client.GetAsync(StatsPath, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.Private);
        Assert.True(response.Headers.CacheControl?.NoStore);
        return Assert.IsType<LibraryStats>(await response.Content.ReadFromJsonAsync<LibraryStats>(Ct));
    }
}
