using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Net.Http.Json;
using Xunit;

namespace MyLittleLibrary.IntegrationTests;

public sealed class GalleryFilteringTests
{
    private const string Path = "/api/reading-history/books";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ViewsUseTheRequestedMembershipAndIsolateOwners()
    {
        await using var api = new ApiScenario();
        await SeedAsync(api, ("OL1W", "Library only"), ("OL2W", "History only"), ("OL3W", "Both"), ("OL4W", "Bob"));
        await SeedEntryAsync(api, "Alice", "OL1W", library: true);
        await SeedEntryAsync(api, "Alice", "OL2W", state: ReadingState.Read, finish: new(2026, 1, 1));
        await SeedEntryAsync(api, "Alice", "OL3W", library: true, state: ReadingState.ToBeRead);
        await SeedEntryAsync(api, "Bob", "OL4W", library: true, state: ReadingState.Read);

        var library = await GetPageAsync(api.CreateClient("Alice"), "library");
        Assert.Equal(["OL3W", "OL1W"], library.Items.Select(x => x.WorkId));
        Assert.Equal(2, library.TotalCount);
        Assert.Null(Assert.Single(library.Items, x => x.WorkId == "OL1W").ReadingState);

        var history = await GetPageAsync(api.CreateClient("Alice"), "history");
        Assert.Equal(["OL2W", "OL3W"], history.Items.Select(x => x.WorkId));
        Assert.Equal(2, history.TotalCount);
        Assert.Equal(["OL4W"], (await GetPageAsync(api.CreateClient("Bob"), "history")).Items.Select(x => x.WorkId));
    }

    [Fact]
    public async Task FiltersAreInclusiveAndRequireExactPersonalFormat()
    {
        await using var api = new ApiScenario();
        await SeedAsync(api, ("OL1W", "One"), ("OL2W", "Two"), ("OL3W", "Three"), ("OL4W", "Four"), ("OL5W", "Five"));
        await SeedEntryAsync(api, "Reader", "OL1W", library: true, state: ReadingState.Read,
            format: EditionFormat.Audiobook, rating: 4.5m, start: new(2026, 1, 1), finish: new(2026, 1, 31));
        await SeedEntryAsync(api, "Reader", "OL2W", library: true, state: ReadingState.Read,
            format: EditionFormat.Print, rating: 5m, start: new(2026, 2, 1), finish: new(2026, 2, 28));
        await SeedEntryAsync(api, "Reader", "OL3W", library: true, state: ReadingState.ToBeRead);
        await SeedEntryAsync(api, "Reader", "OL4W", state: ReadingState.CurrentlyReading, format: EditionFormat.Ebook, start: new(2026, 3, 1));
        await SeedEntryAsync(api, "Reader", "OL5W", state: ReadingState.DidNotFinish, format: EditionFormat.Audiobook);

        var page = await GetPageAsync(api.Client, "library&state=Read&startedTo=2026-02-01&finishedFrom=2026-01-31&finishedTo=2026-02-28&format=Print&minRating=4.5");
        Assert.Equal(["OL2W"], page.Items.Select(x => x.WorkId));
        Assert.Equal(1, page.TotalCount);

        foreach (var (filter, expected) in new (string, string[])[]
        {
            ("state=Read", ["OL2W", "OL1W"]), ("state=ToBeRead", ["OL3W"]),
            ("state=CurrentlyReading", ["OL4W"]), ("state=DidNotFinish", ["OL5W"]),
            ("startedFrom=2026-03-01", ["OL4W"]), ("finishedTo=2026-01-31", ["OL1W"]),
            ("minRating=4.5", ["OL2W", "OL1W"]), ("minRating=5", ["OL2W"]),
            ("unrated=true", ["OL4W", "OL3W", "OL5W"]),
            ("format=Audiobook", ["OL1W", "OL5W"])
        })
            Assert.Equal(expected, (await GetPageAsync(api.Client, "history&" + filter)).Items.Select(x => x.WorkId));

        var nullUpper = await GetPageAsync(api.Client, "library&state=ToBeRead&startedTo=2026-12-31");
        Assert.Empty(nullUpper.Items); // Missing dates do not match a supplied bound.
        var raw = await GetRawAsync(api.Client, "library&state=ToBeRead");
        var item = Assert.Single(raw.GetProperty("items").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("startDate").ValueKind);
        Assert.Equal(JsonValueKind.Null, item.GetProperty("finishDate").ValueKind);
    }

    [Fact]
    public async Task LibraryAddDatesIncludeBothUtcDaysAndFilterBeforePaging()
    {
        await using var api = new ApiScenario();
        await SeedAsync(api, ("OL1W", "First day"), ("OL2W", "Last day"), ("OL3W", "Too early"),
            ("OL4W", "Too late"), ("OL5W", "Not owned"), ("OL6W", "Other owner"));
        var start = new DateTimeOffset(2024, 2, 1, 0, 0, 0, TimeSpan.Zero);
        var end = start.AddMonths(1);
        await SeedEntryAsync(api, "Reader", "OL1W", library: true, added: start);
        await SeedEntryAsync(api, "Reader", "OL2W", library: true, added: end.AddTicks(-1), state: ReadingState.ToBeRead);
        await SeedEntryAsync(api, "Reader", "OL3W", library: true, added: start.AddTicks(-1), state: ReadingState.Read, finish: new(2024, 2, 1));
        await SeedEntryAsync(api, "Reader", "OL4W", library: true, added: end);
        await SeedEntryAsync(api, "Reader", "OL5W", state: ReadingState.Read, finish: new(2024, 2, 29));
        await SeedEntryAsync(api, "Other", "OL6W", library: true, added: start);

        const string query = "library&addedFrom=2024-02-01&addedTo=2024-02-29&pageSize=1";
        var first = await GetPageAsync(api.Client, query);
        var second = await GetPageAsync(api.Client, query + "&page=2");
        Assert.Equal(2, first.TotalCount);
        Assert.Equal(2, second.TotalCount);
        Assert.Equal("OL2W", Assert.Single(first.Items).WorkId);
        Assert.Equal("OL1W", Assert.Single(second.Items).WorkId);
        Assert.Equal(["OL2W", "OL1W", "OL3W"],
            (await GetPageAsync(api.Client, "library&addedTo=2024-02-29")).Items.Select(x => x.WorkId));
    }

    [Fact]
    public async Task ViewsSortByTheirOwnDatesBeforePagingAndExcludeOrphans()
    {
        await using var api = new ApiScenario();
        await SeedAsync(api, ("OL1W", "zeta"), ("OL2W", "Alpha"), ("OL3W", "alpha"), ("OL4W", "beta"));
        var added = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        foreach (var id in new[] { "OL4W", "OL3W", "OL2W", "OL1W" })
            await SeedEntryAsync(api, "Reader", id, library: true, state: ReadingState.Read,
                added: id == "OL3W" ? added.AddDays(1) : added,
                start: id is "OL3W" or "OL4W" ? new(2026, 2, 1) : null,
                finish: id switch { "OL4W" => new(2026, 3, 1), "OL2W" => new(2026, 2, 1), _ => null });
        await SeedEntryAsync(api, "Reader", "OL404W", state: ReadingState.Read);

        var first = await GetPageAsync(api.Client, "history&state=Read&page=1&pageSize=2");
        var second = await GetPageAsync(api.Client, "history&state=Read&page=2&pageSize=2");
        Assert.Equal(4, first.TotalCount); // The orphan is excluded from both count and items.
        Assert.Equal(4, second.TotalCount);
        Assert.Equal(["OL4W", "OL2W"], first.Items.Select(x => x.WorkId));
        Assert.Equal(["OL3W", "OL1W"], second.Items.Select(x => x.WorkId));
        var beyond = await GetPageAsync(api.Client, "history&page=3&pageSize=2");
        Assert.Empty(beyond.Items);
        Assert.Equal(4, beyond.TotalCount);
        Assert.Equal(3, beyond.Page);
        Assert.Equal(2, beyond.PageSize);

        var libraryFirst = await GetPageAsync(api.Client, "library&pageSize=2");
        var librarySecond = await GetPageAsync(api.Client, "library&page=2&pageSize=2");
        Assert.Equal(4, libraryFirst.TotalCount);
        Assert.Equal(4, librarySecond.TotalCount);
        Assert.Equal(["OL3W", "OL1W"], libraryFirst.Items.Select(x => x.WorkId));
        Assert.Equal(["OL2W", "OL4W"], librarySecond.Items.Select(x => x.WorkId));

        using (var session = api.Store.OpenAsyncSession())
        {
            var entry = await session.LoadAsync<ReadingHistoryEntry>(ReadingHistoryEntry.DocumentId(OwnerKey("Reader"), "OL1W"), Ct);
            entry.FinishDate = new(2026, 4, 1);
            await session.SaveChangesAsync(Ct);
        }
        var moved = await GetPageAsync(api.Client, "history&page=1&pageSize=1");
        Assert.Equal("OL1W", Assert.Single(moved.Items).WorkId);
    }

    [Theory]
    [InlineData("")]
    [InlineData("view=sideways")]
    [InlineData("view=library&state=Unknown")]
    [InlineData("view=library&state=0")]
    [InlineData("view=library&format=0")]
    [InlineData("view=library&format=Hardcover")]
    [InlineData("view=library&startedFrom=2026-02-30")]
    [InlineData("view=library&startedFrom=2026-02-02&startedTo=2026-02-01")]
    [InlineData("view=library&finishedFrom=2026-02-02&finishedTo=2026-02-01")]
    [InlineData("view=library&addedFrom=2026-02-30")]
    [InlineData("view=library&addedFrom=2026-02-02&addedTo=2026-02-01")]
    [InlineData("view=library&minRating=4.2")]
    [InlineData("view=library&minRating=1,0")]
    [InlineData("view=library&minRating=5.5")]
    [InlineData("view=library&page=0")]
    [InlineData("view=library&page=no")]
    [InlineData("view=library&pageSize=101")]
    [InlineData("view=library&page=2147483647&pageSize=100")]
    public async Task InvalidGalleryQueriesReturnBadRequest(string query)
    {
        await using var api = new ApiScenario();
        using var response = await api.Client.GetAsync($"{Path}?{query}", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private static async Task SeedAsync(ApiScenario api, params (string Id, string Title)[] works)
    {
        using var session = api.Store.OpenAsyncSession();
        foreach (var (id, title) in works)
            await session.StoreAsync(new LibraryBook { WorkId = id, Title = title, Authors = ["Author"], Subjects = [], Series = [], EditionsImported = true }, LibraryBook.DocumentId(id), Ct);
        await session.SaveChangesAsync(Ct);
    }

    private static async Task SeedEntryAsync(ApiScenario api, string subject, string workId,
        bool library = false, ReadingState? state = null, EditionFormat? format = null, decimal? rating = null,
        DateOnly? start = null, DateOnly? finish = null, DateTimeOffset? added = null)
    {
        using var session = api.Store.OpenAsyncSession();
        await session.StoreAsync(new ReadingHistoryEntry
        {
            OwnerKey = OwnerKey(subject), WorkId = workId, AddedToLibraryAt = library ? added ?? DateTimeOffset.UtcNow : null,
            State = state, Format = format, Rating = rating, StartDate = start, FinishDate = finish
        }, string.Empty, ReadingHistoryEntry.DocumentId(OwnerKey(subject), workId), Ct);
        await session.SaveChangesAsync(Ct);
    }

    private static async Task<BookGalleryPage> GetPageAsync(HttpClient client, string query)
    {
        using var response = await client.GetAsync($"{Path}?view={query}", Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return Assert.IsType<BookGalleryPage>(await response.Content.ReadFromJsonAsync<BookGalleryPage>(Ct));
    }

    private static async Task<JsonElement> GetRawAsync(HttpClient client, string query)
    {
        using var response = await client.GetAsync($"{Path}?view={query}", Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.Clone();
    }

    private static string OwnerKey(string subject) => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new[] { "urn:mylittlelibrary:tests", subject })));
}
