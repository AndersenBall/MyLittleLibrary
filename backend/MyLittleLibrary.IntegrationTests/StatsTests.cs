using System.Net;
using System.Net.Http.Json;
using Xunit;

namespace MyLittleLibrary.IntegrationTests;

public sealed class StatsTests
{
    private const string StatsPath = "/api/stats";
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
    public async Task StatsCountDefaultedReadFinishDateButNotDidNotFinish()
    {
        await using var api = new ApiScenario();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var work = new LibraryBook { WorkId = "OL10W", Title = "States", Authors = [], Subjects = [], Series = [] };
        using (var session = api.Store.OpenAsyncSession())
        {
            await session.StoreAsync(work, LibraryBook.DocumentId(work.WorkId), Ct);
            foreach (var (editionId, pages) in new[] { ("OL10M", 300), ("OL11M", 400), ("OL12M", 500), ("OL13M", 600) })
                await session.StoreAsync(new LibraryEdition
                {
                    EditionId = editionId, WorkId = work.WorkId, Title = work.Title, PageCount = pages,
                    Publishers = [], Isbn10 = [], Isbn13 = [], Format = EditionFormat.Print
                }, LibraryEdition.DocumentId(editionId), Ct);
            await session.SaveChangesAsync(Ct);
        }

        await MarkStateAsync(api.Client, work.WorkId, "OL10M", ReadingState.Read);
        await MarkStateAsync(api.Client, work.WorkId, "OL11M", ReadingState.DidNotFinish, today);
        await MarkStateAsync(api.Client, work.WorkId, "OL12M", ReadingState.CurrentlyReading);
        await MarkStateAsync(api.Client, work.WorkId, "OL13M", ReadingState.ToBeRead);

        var stats = await GetStatsAsync(api.Client);
        Assert.Equal(1, stats.BooksRead);
        Assert.Equal(1, stats.BooksReadInPastYear);
        Assert.Equal(300, stats.PagesRead);
        Assert.Equal(0, stats.LibraryBooks);
        Assert.Equal(0, stats.BooksWithoutFinishDate);
        Assert.Equal(1, stats.BooksReadByMonth[today.Month - 1]);
        Assert.Equal(1, stats.BooksReadByMonth.Sum());
        Assert.Equal(0, stats.BooksWithoutGenres);
        Assert.Empty(stats.Genres);
        Assert.Empty(api.Catalog.Requests);
    }

    [Fact]
    public async Task StatsUseTheOwnersFinishDatesEditionPageCountsAndShelfGenres()
    {
        await using var api = new ApiScenario();
        using var other = api.CreateClient("OtherReader");
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var firstOfYear = new DateOnly(today.Year, 1, 1);
        var pastYearStart = today.AddYears(-1);
        var fantasy = new LibraryBook { WorkId = "OL1W", Title = "Before the Gates", Authors = [], Subjects = [], Series = [], Genres = [" Fantasy ", "fantasy", "Adventure"] };
        var untagged = new LibraryBook { WorkId = "OL2W", Title = "An Untagged Book", Authors = [], Subjects = ["Not a genre"], Series = [] };
        var mystery = new LibraryBook { WorkId = "OL3W", Title = "An Unsolved Case", Authors = [], Subjects = [], Series = [], Genres = ["Mystery", "FANTASY"] };
        using (var session = api.Store.OpenAsyncSession())
        {
            foreach (var work in new[] { fantasy, untagged, mystery })
                await session.StoreAsync(work, LibraryBook.DocumentId(work.WorkId), Ct);
            foreach (var (editionId, work, pages) in new (string, LibraryBook, int?)[]
                     { ("OL1M", fantasy, 250), ("OL2M", untagged, null), ("OL3M", mystery, 900), ("OL4M", fantasy, 500),
                         ("OL5M", mystery, 800), ("OL6M", mystery, 700), ("OL7M", fantasy, null), ("OL8M", fantasy, null) })
            {
                await session.StoreAsync(new LibraryEdition { EditionId = editionId, WorkId = work.WorkId, Title = work.Title,
                    PageCount = pages, Publishers = [], Isbn10 = [], Isbn13 = [], Format = EditionFormat.Print }, LibraryEdition.DocumentId(editionId), Ct);
            }
            await session.SaveChangesAsync(Ct);
        }

        await AddAsync(api.Client, fantasy, "OL1M");
        await AddAsync(api.Client, untagged, "OL2M");
        await AddAsync(api.Client, mystery, "OL3M");
        await AddAsync(other, mystery, "OL6M");
        await MarkReadAsync(api.Client, fantasy, "OL1M", firstOfYear);
        await MarkReadAsync(api.Client, untagged, "OL2M", today);
        await MarkReadAsync(api.Client, mystery, "OL3M", firstOfYear.AddDays(-1));
        await MarkReadAsync(api.Client, fantasy, "OL4M", null, today);
        using var clearFinishDate = await api.Client.PutAsJsonAsync("/api/reading-history/books/OL4M/review",
            new UpdateBookReviewRequest { Rating = 5, StartDate = today }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, clearFinishDate.StatusCode);
        await MarkReadAsync(api.Client, mystery, "OL5M", today.AddDays(1));
        await MarkReadAsync(other, mystery, "OL6M", today);
        await MarkReadAsync(api.Client, fantasy, "OL7M", pastYearStart);
        await MarkReadAsync(api.Client, fantasy, "OL8M", pastYearStart.AddDays(-1));

        // Add a read-only edition: it contributes pages but does not add a shelf genre occurrence.
        await MarkReadAsync(api.Client, mystery, "OL6M", today);

        var stats = await GetStatsAsync(api.Client);
        Assert.Equal(today.Year, stats.Year);
        Assert.Equal(8, stats.BooksRead);
        Assert.Equal(5, stats.BooksReadInPastYear);
        Assert.Equal(950, stats.PagesRead);
        Assert.Equal(3, stats.LibraryBooks);
        Assert.Equal(1, stats.BooksWithoutFinishDate);
        Assert.Equal(1, stats.BooksWithoutGenres);
        var expectedMonths = new int[12];
        expectedMonths[0]++;
        expectedMonths[today.Month - 1] += 2;
        Assert.Equal(expectedMonths, stats.BooksReadByMonth);
        Assert.Equal(["Fantasy", "Adventure", "Mystery"], stats.Genres.Select(genre => genre.Name), StringComparer.OrdinalIgnoreCase);
        Assert.Equal([2, 1, 1], stats.Genres.Select(genre => genre.Count));

        var otherStats = await GetStatsAsync(other);
        Assert.Equal(1, otherStats.LibraryBooks);
        Assert.Equal(1, otherStats.BooksRead);
        Assert.Equal(1, otherStats.BooksReadInPastYear);
        Assert.Equal(700, otherStats.PagesRead);
        Assert.Equal(0, otherStats.BooksWithoutFinishDate);
        Assert.Equal(0, otherStats.BooksWithoutGenres);
        Assert.Equal(2, otherStats.Genres.Length);
        Assert.Empty(api.Catalog.Requests);
    }

    private static async Task<LibraryStats> GetStatsAsync(HttpClient client)
    {
        using var response = await client.GetAsync(StatsPath, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.Private);
        Assert.True(response.Headers.CacheControl?.NoStore);
        return Assert.IsType<LibraryStats>(await response.Content.ReadFromJsonAsync<LibraryStats>(Ct));
    }

    private static async Task AddAsync(HttpClient client, LibraryBook work, string editionId)
    {
        using var response = await client.PostAsJsonAsync("/api/library/books", new { work.WorkId, EditionId = editionId }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    private static async Task MarkReadAsync(HttpClient client, LibraryBook work, string editionId, DateOnly? finishDate, DateOnly? startDate = null)
    {
        using var response = await client.PostAsJsonAsync("/api/reading-history/books",
            new MarkBookAsReadRequest { WorkId = work.WorkId, EditionId = editionId, State = ReadingState.Read, Rating = 5, StartDate = startDate, FinishDate = finishDate }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    private static async Task MarkStateAsync(HttpClient client, string workId, string editionId, ReadingState state, DateOnly? finishDate = null)
    {
        using var response = await client.PostAsJsonAsync("/api/reading-history/books",
            new MarkBookAsReadRequest { WorkId = workId, EditionId = editionId, State = state, FinishDate = finishDate }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }
}
