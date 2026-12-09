using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace MyLittleLibrary.IntegrationTests;

public sealed class BookShelfTests
{
    private const string Path = "/api/book-shelf";
    private const string WorkId = "OL123W";
    private const string OtherWorkId = "OL456W";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AnonymousClientsCannotReadOrWriteTheShelf()
    {
        await using var api = new ApiScenario();
        using var anonymous = api.CreateClient(null);

        using var get = await anonymous.GetAsync(Path, Ct);
        using var put = await anonymous.PutAsJsonAsync(Path, new { placements = Array.Empty<object>() }, Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, get.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, put.StatusCode);
        Assert.Empty(api.Catalog.Requests);
    }

    [Fact]
    public async Task EmptyShelfReturnsSavedFalseAndEmptyPlacements()
    {
        await using var api = new ApiScenario();

        using var response = await api.Client.GetAsync(Path, Ct);
        var json = await ReadJsonAsync(response);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(json.GetProperty("saved").GetBoolean());
        Assert.Empty(json.GetProperty("placements").EnumerateArray());
        Assert.True(response.Headers.CacheControl?.Private);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Empty(api.Catalog.Requests);
    }

    [Fact]
    public async Task PutReturnsAndReadsBackACompleteShelfWithHydratedCatalogMetadata()
    {
        await using var api = new ApiScenario();
        await SeedWorksAsync(api);

        var body = new
        {
            placements = new object[]
            {
                new { slot = 0, kind = "book", workId = WorkId, color = "fern" },
                new { slot = 1, kind = "dawn", side = "left" },
                new { slot = 2, kind = "plant" },
                new { slot = 3, kind = "candle" },
                new { slot = 4, kind = "cat" },
                new { slot = 5, kind = "mushroom" },
                new { slot = 6, kind = "dawn", side = "right" },
                new { slot = 7, kind = "dusk", side = "left" },
                new { slot = 27, kind = "book", workId = OtherWorkId, color = "dusty-rose" }
            }
        };

        using var put = await api.Client.PutAsJsonAsync(Path, body, Ct);
        var saved = await ReadJsonAsync(put);
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.True(saved.GetProperty("saved").GetBoolean());
        Assert.Equal(9, saved.GetProperty("placements").GetArrayLength());
        AssertPlacement(saved, 0, "book", WorkId, "fern", null, "The Shelf Book", ["Shelf Author"]);
        AssertPlacement(saved, 1, "dawn", null, null, "left", null, null);
        AssertPlacement(saved, 7, "dusk", null, null, "left", null, null);
        AssertPlacement(saved, 27, "book", OtherWorkId, "dusty-rose", null, "Another Shelf Book", ["Other Author"]);

        using var get = await api.Client.GetAsync(Path, Ct);
        var readBack = await ReadJsonAsync(get);
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        Assert.True(readBack.GetProperty("saved").GetBoolean());
        Assert.Equal(saved.GetProperty("placements").GetRawText(), readBack.GetProperty("placements").GetRawText());
        var stored = await LoadAsync<BookShelfDocument>(api, BookShelfDocument.DocumentId(OwnerKey("Reader")));
        Assert.NotNull(stored);
        Assert.NotNull(stored.Placements);
        Assert.Contains(new BookShelfPlacement(27, "book", OtherWorkId, "dusty-rose"), stored.Placements);

        using var update = await api.Client.PutAsJsonAsync(Path, new { placements = new[] { new { slot = 9, kind = "cat" } } }, Ct);
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        using var reopened = api.CreateClient("Reader");
        var replacement = await GetJsonAsync(reopened);
        Assert.Equal(9, Assert.Single(replacement.GetProperty("placements").EnumerateArray()).GetProperty("slot").GetInt32());
        AssertPlacement(replacement, 9, "cat", null, null, null, null, null);
        Assert.Empty(api.Catalog.Requests);
    }

    [Fact]
    public async Task EverySupportedBookSpineColorIsAccepted()
    {
        await using var api = new ApiScenario();
        await SeedWorksAsync(api);
        var colors = new[]
        {
            "fern", "moon", "honey", "navy", "teal", "burgundy", "plum", "ochre", "olive", "walnut",
            "cranberry", "indigo", "charcoal", "copper", "sage", "dusty-rose", "lavender", "sky", "marigold", "parchment"
        };
        foreach (var color in colors)
        {
            using var response = await api.Client.PutAsJsonAsync(Path, new
            {
                placements = new[] { new BookShelfPlacement(0, "book", WorkId, color) }
            }, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var json = await ReadJsonAsync(response);
            Assert.Equal(color, json.GetProperty("placements")[0].GetProperty("color").GetString());
        }
    }

    [Fact]
    public async Task SavedEmptyShelfReturnsSavedTrueAndSurvivesAnewClient()
    {
        await using var api = new ApiScenario();
        using var initial = await api.Client.PutAsJsonAsync(Path, new { placements = Array.Empty<object>() }, Ct);
        Assert.Equal(HttpStatusCode.OK, initial.StatusCode);

        using var reloaded = api.CreateClient("Reader");
        var json = await GetJsonAsync(reloaded);
        Assert.True(json.GetProperty("saved").GetBoolean());
        Assert.Empty(json.GetProperty("placements").EnumerateArray());
    }

    [Fact]
    public async Task ShelvesAreSeparatedByExactAuthenticatedOwnerClaim()
    {
        await using var api = new ApiScenario();
        await SeedWorksAsync(api);
        using var alice = api.CreateClient("Alice");
        using var lowerCaseAlice = api.CreateClient("alice");
        using var bob = api.CreateClient("Bob");

        using var alicePut = await alice.PutAsJsonAsync(Path, new
        {
            placements = new[] { new { slot = 4, kind = "book", workId = WorkId, color = "navy" } }
        }, Ct);
        Assert.Equal(HttpStatusCode.OK, alicePut.StatusCode);

        Assert.False((await GetJsonAsync(lowerCaseAlice)).GetProperty("saved").GetBoolean());
        Assert.False((await GetJsonAsync(bob)).GetProperty("saved").GetBoolean());

        using var bobPut = await bob.PutAsJsonAsync(Path, new
        {
            placements = new[] { new { slot = 8, kind = "plant" } }
        }, Ct);
        Assert.Equal(HttpStatusCode.OK, bobPut.StatusCode);
        Assert.Equal(4, Assert.Single((await GetJsonAsync(alice)).GetProperty("placements").EnumerateArray()).GetProperty("slot").GetInt32());
        Assert.Equal(8, Assert.Single((await GetJsonAsync(bob)).GetProperty("placements").EnumerateArray()).GetProperty("slot").GetInt32());
    }

    [Theory]
    [InlineData("missing slot", "[{\"kind\":\"plant\"}]")]
    [InlineData("duplicate slot", "[{\"slot\":1,\"kind\":\"plant\"},{\"slot\":1,\"kind\":\"cat\"}]")]
    [InlineData("out of range", "[{\"slot\":28,\"kind\":\"plant\"}]")]
    [InlineData("unknown kind", "[{\"slot\":1,\"kind\":\"bookcase\"}]")]
    [InlineData("book without work", "[{\"slot\":1,\"kind\":\"book\",\"color\":\"fern\"}]")]
    [InlineData("book with side", "[{\"slot\":1,\"kind\":\"book\",\"workId\":\"OL123W\",\"color\":\"fern\",\"side\":\"left\"}]")]
    [InlineData("bookend without side", "[{\"slot\":1,\"kind\":\"dawn\"}]")]
    [InlineData("bookend with color", "[{\"slot\":1,\"kind\":\"dawn\",\"side\":\"left\",\"color\":\"fern\"}]")]
    [InlineData("ornament with work", "[{\"slot\":1,\"kind\":\"plant\",\"workId\":\"OL123W\"}]")]
    [InlineData("unsupported color", "[{\"slot\":1,\"kind\":\"book\",\"workId\":\"OL123W\",\"color\":\"red\"}]")]
    public async Task InvalidRequestsReturn400(string _, string placements)
    {
        await using var api = new ApiScenario();
        await SeedWorksAsync(api);
        using var response = await api.Client.PutAsync(Path, Json(placements), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task NonexistentWorkIsRejectedAndAnInvalidUpdateIsAtomic()
    {
        await using var api = new ApiScenario();
        await SeedWorksAsync(api);
        using var first = await api.Client.PutAsJsonAsync(Path, new
        {
            placements = new[] { new { slot = 2, kind = "book", workId = WorkId, color = "sage" } }
        }, Ct);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var before = (await GetJsonAsync(api.Client)).GetProperty("placements").GetRawText();

        using var invalid = await api.Client.PutAsJsonAsync(Path, new
        {
            placements = new[] { new { slot = 2, kind = "book", workId = "OL999999W", color = "sage" } }
        }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(before, (await GetJsonAsync(api.Client)).GetProperty("placements").GetRawText());
        Assert.Empty(api.Catalog.Requests);
    }

    [Fact]
    public async Task ShelfWritesDoNotChangeUnrelatedCatalogOrReadingHistoryDocuments()
    {
        await using var api = new ApiScenario();
        await SeedWorksAsync(api);
        var ownerKey = OwnerKey("Reader");
        var historyId = ReadingHistoryEntry.DocumentId(ownerKey, WorkId);
        using (var session = api.Store.OpenAsyncSession())
        {
            await session.StoreAsync(new ReadingHistoryEntry
            {
                OwnerKey = ownerKey, WorkId = WorkId, State = ReadingState.Read,
                Rating = 4, ReviewComment = "unchanged", PageCount = 321
            }, historyId, Ct);
            await session.SaveChangesAsync(Ct);
        }
        var beforeWork = await LoadAsync<LibraryBook>(api, LibraryBook.DocumentId(WorkId));
        var beforeHistory = await LoadAsync<ReadingHistoryEntry>(api, historyId);

        using var response = await api.Client.PutAsJsonAsync(Path, new
        {
            placements = new[] { new { slot = 0, kind = "book", workId = WorkId, color = "copper" } }
        }, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var afterWork = await LoadAsync<LibraryBook>(api, LibraryBook.DocumentId(WorkId));
        var afterHistory = await LoadAsync<ReadingHistoryEntry>(api, historyId);
        Assert.Equal(JsonSerializer.Serialize(beforeWork), JsonSerializer.Serialize(afterWork));
        Assert.Equal(JsonSerializer.Serialize(beforeHistory), JsonSerializer.Serialize(afterHistory));
        Assert.Empty(api.Catalog.Requests);
    }

    private static async Task SeedWorksAsync(ApiScenario api)
    {
        using var session = api.Store.OpenAsyncSession();
        await session.StoreAsync(new LibraryBook
        {
            WorkId = WorkId, Title = "The Shelf Book", Authors = ["Shelf Author"], Subjects = ["Fantasy"],
            Series = [], Genres = ["Fantasy"], FirstPublicationYear = 2020, Description = "Shelf description"
        }, LibraryBook.DocumentId(WorkId), Ct);
        await session.StoreAsync(new LibraryBook
        {
            WorkId = OtherWorkId, Title = "Another Shelf Book", Authors = ["Other Author"], Subjects = [],
            Series = [], Genres = [], FirstPublicationYear = 2021, Description = "Other description"
        }, LibraryBook.DocumentId(OtherWorkId), Ct);
        await session.SaveChangesAsync(Ct);
    }

    private static async Task<JsonElement> GetJsonAsync(HttpClient client)
    {
        using var response = await client.GetAsync(Path, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await ReadJsonAsync(response);
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync(Ct);
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static string OwnerKey(string subject) => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new[] { "urn:mylittlelibrary:tests", subject })));

    private static StringContent Json(string placements) =>
        new($"{{\"placements\":{placements}}}", Encoding.UTF8, "application/json");

    private static async Task<T?> LoadAsync<T>(ApiScenario api, string id) where T : class
    {
        using var session = api.Store.OpenAsyncSession();
        return await session.LoadAsync<T>(id, Ct);
    }

    private static void AssertPlacement(JsonElement shelf, int slot, string kind, string? workId,
        string? color, string? side, string? title, string[]? authors)
    {
        var placement = Assert.Single(shelf.GetProperty("placements").EnumerateArray(), p => p.GetProperty("slot").GetInt32() == slot);
        Assert.Equal(kind, placement.GetProperty("kind").GetString());
        AssertOptional(placement, "workId", workId);
        AssertOptional(placement, "color", color);
        AssertOptional(placement, "side", side);
        AssertOptional(placement, "title", title);
        if (authors is null) AssertOptional(placement, "authors", null);
        else Assert.Equal(authors, placement.GetProperty("authors").EnumerateArray().Select(a => a.GetString()).ToArray());
    }

    private static void AssertOptional(JsonElement value, string name, string? expected)
    {
        Assert.True(value.TryGetProperty(name, out var property), $"Missing JSON property '{name}'.");
        if (expected is null) Assert.Equal(JsonValueKind.Null, property.ValueKind);
        else Assert.Equal(expected, property.GetString());
    }
}
