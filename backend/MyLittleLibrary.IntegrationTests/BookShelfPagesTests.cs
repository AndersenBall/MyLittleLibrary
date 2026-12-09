using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace MyLittleLibrary.IntegrationTests;

public sealed class BookShelfPagesTests
{
    private const string PrimaryPath = "/api/book-shelf";
    private const string PagesPath = PrimaryPath + "/pages";
    private const string MainPageId = "main";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task LegacyPrimaryShelfSurvivesAdditionalPageCreateAndEditAndPrimaryCanStillBeUpdated()
    {
        await using var api = new ApiScenario();
        var legacyPlacements = new[]
        {
            new { Slot = 2, Kind = "cat" },
            new { Slot = 3, Kind = "mushroom" },
            new { Slot = 4, Kind = "candle" },
            new { Slot = 5, Kind = "plant" },
            new { Slot = 6, Kind = "cat" }
        };
        using (var session = api.Store.OpenAsyncSession())
        {
            await session.StoreAsync(
                new { Placements = legacyPlacements },
                BookShelfDocument.DocumentId(OwnerKey("Reader")), Ct);
            await session.SaveChangesAsync(Ct);
        }

        var beforePages = await GetJsonAsync(api.Client, PrimaryPath);
        AssertLayout(beforePages, saved: true,
            (2, "cat"), (3, "mushroom"), (4, "candle"), (5, "plant"), (6, "cat"));
        var primaryPlacements = beforePages.GetProperty("placements").GetRawText();

        var page = await CreatePageAsync(api.Client, MainPageId);
        Assert.Equal(0, page.PlacementCount);
        var newPage = await GetJsonAsync(api.Client, PagePath(page.Id));
        AssertLayout(newPage, saved: true);

        using (var edit = await api.Client.PutAsJsonAsync(PagePath(page.Id), new
        {
            placements = new object[]
            {
                new { slot = 4, kind = "candle" },
                new { slot = 5, kind = "plant" }
            }
        }, Ct))
        {
            Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
            AssertLayout(await ReadJsonAsync(edit), saved: true, (4, "candle"), (5, "plant"));
        }

        var primaryAfterPageEdit = await GetJsonAsync(api.Client, PrimaryPath);
        Assert.Equal(primaryPlacements, primaryAfterPageEdit.GetProperty("placements").GetRawText());

        using (var primaryUpdate = await api.Client.PutAsJsonAsync(PrimaryPath, new
        {
            placements = new[] { new { slot = 9, kind = "plant" } }
        }, Ct))
        {
            Assert.Equal(HttpStatusCode.OK, primaryUpdate.StatusCode);
        }

        using var reloadedPrimaryClient = api.CreateClient("Reader");
        var updatedPrimary = await GetJsonAsync(reloadedPrimaryClient, PrimaryPath);
        AssertLayout(updatedPrimary, saved: true, (9, "plant"));
        var reloadedPage = await GetJsonAsync(reloadedPrimaryClient, PagePath(page.Id));
        AssertLayout(reloadedPage, saved: true, (4, "candle"), (5, "plant"));
        Assert.Empty(api.Catalog.Requests);
    }

    [Fact]
    public async Task NewPageIsSavedEmptyAndSurvivesAClientReload()
    {
        await using var api = new ApiScenario();
        await SavePlacementsAsync(api.Client, PrimaryPath, FivePlacements());
        var page = await CreatePageAsync(api.Client, MainPageId);

        using var reloadedClient = api.CreateClient("Reader");
        var layout = await GetJsonAsync(reloadedClient, PagePath(page.Id));

        AssertLayout(layout, saved: true);
        AssertLayout(await GetJsonAsync(reloadedClient, PrimaryPath), saved: true, FivePlacements());
        AssertPageList(await GetJsonAsync(reloadedClient, PagesPath),
            (MainPageId, 5), (page.Id, 0));
        Assert.Empty(api.Catalog.Requests);
    }

    [Fact]
    public async Task PagesListStartsWithMainAndKeepsCreationOrderAcrossReload()
    {
        await using var api = new ApiScenario();
        await SavePlacementsAsync(api.Client, PrimaryPath, FivePlacements());

        var first = await CreatePageAsync(api.Client, MainPageId);
        await SavePlacementsAsync(api.Client, PagePath(first.Id), FivePlacements());
        var second = await CreatePageAsync(api.Client, first.Id);
        await SavePlacementsAsync(api.Client, PagePath(second.Id), FivePlacements());
        var third = await CreatePageAsync(api.Client, second.Id);

        using var reloadedClient = api.CreateClient("Reader");
        AssertPageList(await GetJsonAsync(reloadedClient, PagesPath),
            (MainPageId, 5), (first.Id, 5), (second.Id, 5), (third.Id, 0));
        Assert.Empty(api.Catalog.Requests);
    }

    [Fact]
    public async Task CreatePageRequiresMissingOrEmptyPreviousPageIdAndFiveSavedPlacements()
    {
        await using var api = new ApiScenario();
        AssertPageList(await GetJsonAsync(api.Client, PagesPath), (MainPageId, 0));

        using (var missing = await api.Client.PostAsJsonAsync(PagesPath, new { }, Ct))
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        AssertPageList(await GetJsonAsync(api.Client, PagesPath), (MainPageId, 0));

        using (var nullId = await api.Client.PostAsJsonAsync(PagesPath, new { previousPageId = (string?)null }, Ct))
            Assert.Equal(HttpStatusCode.BadRequest, nullId.StatusCode);
        AssertPageList(await GetJsonAsync(api.Client, PagesPath), (MainPageId, 0));

        using (var empty = await api.Client.PostAsJsonAsync(PagesPath, new { previousPageId = "" }, Ct))
            Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        AssertPageList(await GetJsonAsync(api.Client, PagesPath), (MainPageId, 0));

        using (var whitespace = await api.Client.PostAsJsonAsync(PagesPath, new { previousPageId = "  " }, Ct))
            Assert.Equal(HttpStatusCode.BadRequest, whitespace.StatusCode);
        AssertPageList(await GetJsonAsync(api.Client, PagesPath), (MainPageId, 0));

        await SavePlacementsAsync(api.Client, PrimaryPath, FourPlacements());
        using (var belowThreshold = await api.Client.PostAsJsonAsync(PagesPath, new { previousPageId = MainPageId }, Ct))
            Assert.Equal(HttpStatusCode.BadRequest, belowThreshold.StatusCode);
        AssertPageList(await GetJsonAsync(api.Client, PagesPath), (MainPageId, 4));

        await SavePlacementsAsync(api.Client, PrimaryPath, FivePlacements());
        var page = await CreatePageAsync(api.Client, MainPageId);
        AssertPageList(await GetJsonAsync(api.Client, PagesPath), (MainPageId, 5), (page.Id, 0));
    }

    [Fact]
    public async Task PageTwoRemainsLockedUntilItHasFivePlacementsAndOldMainCannotBeReused()
    {
        await using var api = new ApiScenario();
        await SavePlacementsAsync(api.Client, PrimaryPath, FivePlacements());
        var pageTwo = await CreatePageAsync(api.Client, MainPageId);
        await SavePlacementsAsync(api.Client, PagePath(pageTwo.Id), FourPlacements());

        using (var pageTwoBelowThreshold = await api.Client.PostAsJsonAsync(PagesPath,
                   new { previousPageId = pageTwo.Id }, Ct))
            Assert.Equal(HttpStatusCode.BadRequest, pageTwoBelowThreshold.StatusCode);
        AssertPageList(await GetJsonAsync(api.Client, PagesPath), (MainPageId, 5), (pageTwo.Id, 4));

        using (var oldQualifyingPage = await api.Client.PostAsJsonAsync(PagesPath,
                   new { previousPageId = MainPageId }, Ct))
            Assert.Equal(HttpStatusCode.Conflict, oldQualifyingPage.StatusCode);
        AssertPageList(await GetJsonAsync(api.Client, PagesPath), (MainPageId, 5), (pageTwo.Id, 4));

        await SavePlacementsAsync(api.Client, PagePath(pageTwo.Id), FivePlacements());
        var pageThree = await CreatePageAsync(api.Client, pageTwo.Id);
        AssertPageList(await GetJsonAsync(api.Client, PagesPath),
            (MainPageId, 5), (pageTwo.Id, 5), (pageThree.Id, 0));
    }

    [Fact]
    public async Task RejectedPreviousPageMismatchDoesNotCreateAPage()
    {
        await using var api = new ApiScenario();
        await SavePlacementsAsync(api.Client, PrimaryPath, FivePlacements());
        var before = await GetJsonAsync(api.Client, PagesPath);

        using (var mismatch = await api.Client.PostAsJsonAsync(PagesPath,
                   new { previousPageId = Guid.NewGuid().ToString("D") }, Ct))
            Assert.Equal(HttpStatusCode.Conflict, mismatch.StatusCode);

        var after = await GetJsonAsync(api.Client, PagesPath);
        Assert.Equal(before.GetRawText(), after.GetRawText());
    }

    [Fact]
    public async Task RemovingFromAnOlderPageDoesNotHideAnExistingNewPage()
    {
        await using var api = new ApiScenario();
        await SavePlacementsAsync(api.Client, PrimaryPath, FivePlacements());
        var page = await CreatePageAsync(api.Client, MainPageId);
        await SavePlacementsAsync(api.Client, PagePath(page.Id), FivePlacements());

        await SavePlacementsAsync(api.Client, PrimaryPath);

        AssertLayout(await GetJsonAsync(api.Client, PrimaryPath), saved: true);
        AssertLayout(await GetJsonAsync(api.Client, PagePath(page.Id)), saved: true, FivePlacements());
        AssertPageList(await GetJsonAsync(api.Client, PagesPath), (MainPageId, 0), (page.Id, 5));
    }

    [Fact]
    public async Task OtherUsersCannotReadOrWriteAnotherUsersPageOrAnUnknownPage()
    {
        await using var api = new ApiScenario();
        using var alice = api.CreateClient("Alice");
        using var bob = api.CreateClient("Bob");
        await SavePlacementsAsync(alice, PrimaryPath, FivePlacements());
        var page = await CreatePageAsync(alice, MainPageId);

        var bobPages = await GetJsonAsync(bob, PagesPath);
        AssertPageList(bobPages, (MainPageId, 0));

        using (var anotherUsersGet = await bob.GetAsync(PagePath(page.Id), Ct))
            Assert.Equal(HttpStatusCode.NotFound, anotherUsersGet.StatusCode);
        using (var anotherUsersPut = await bob.PutAsJsonAsync(PagePath(page.Id), new
        {
            placements = new[] { new { slot = 1, kind = "cat" } }
        }, Ct))
            Assert.Equal(HttpStatusCode.NotFound, anotherUsersPut.StatusCode);

        var unknownPageId = Guid.NewGuid().ToString("D");
        using (var unknownGet = await bob.GetAsync(PagePath(unknownPageId), Ct))
            Assert.Equal(HttpStatusCode.NotFound, unknownGet.StatusCode);
        using (var unknownPut = await bob.PutAsJsonAsync(PagePath(unknownPageId), new
        {
            placements = new[] { new { slot = 1, kind = "cat" } }
        }, Ct))
            Assert.Equal(HttpStatusCode.NotFound, unknownPut.StatusCode);

        var aliceLayout = await GetJsonAsync(alice, PagePath(page.Id));
        AssertLayout(aliceLayout, saved: true);
    }

    [Fact]
    public async Task AnonymousClientsCannotListCreateReadOrWritePages()
    {
        await using var api = new ApiScenario();
        await SavePlacementsAsync(api.Client, PrimaryPath, FivePlacements());
        var page = await CreatePageAsync(api.Client, MainPageId);
        using var anonymous = api.CreateClient(null);

        using (var list = await anonymous.GetAsync(PagesPath, Ct))
            Assert.Equal(HttpStatusCode.Unauthorized, list.StatusCode);
        using (var create = await anonymous.PostAsJsonAsync(PagesPath,
                   new { previousPageId = MainPageId }, Ct))
            Assert.Equal(HttpStatusCode.Unauthorized, create.StatusCode);
        using (var get = await anonymous.GetAsync(PagePath(page.Id), Ct))
            Assert.Equal(HttpStatusCode.Unauthorized, get.StatusCode);
        using (var put = await anonymous.PutAsJsonAsync(PagePath(page.Id), new
        {
            placements = new[] { new { slot = 1, kind = "cat" } }
        }, Ct))
            Assert.Equal(HttpStatusCode.Unauthorized, put.StatusCode);
    }

    [Fact]
    public async Task BookCanOnlyBePlacedOnceAcrossPagesUntilRemoved()
    {
        await using var api = new ApiScenario();
        const string workId = "OL123W";
        using (var session = api.Store.OpenAsyncSession())
        {
            await session.StoreAsync(new LibraryBook { WorkId = workId, Title = "Shelf book", Authors = [], Subjects = [], Series = [] }, LibraryBook.DocumentId(workId), Ct);
            await session.SaveChangesAsync(Ct);
        }
        await SavePlacementsAsync(api.Client, PrimaryPath, FivePlacements());
        var page = await CreatePageAsync(api.Client, MainPageId);
        var book = new BookShelfPlacement(0, "book", workId, "fern");
        async Task<HttpStatusCode> Save(HttpClient client, string path, params BookShelfPlacement[] placements)
        {
            using var response = await client.PutAsJsonAsync(path, new { placements }, Ct);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.BadRequest, await Save(api.Client, PrimaryPath, book, book with { Slot = 1 }));
        Assert.Equal(HttpStatusCode.OK, await Save(api.Client, PrimaryPath, book));
        Assert.Equal(HttpStatusCode.OK, await Save(api.Client, PrimaryPath, book with { Slot = 2 }));
        Assert.Equal(HttpStatusCode.BadRequest, await Save(api.Client, PagePath(page.Id), book));
        AssertLayout(await GetJsonAsync(api.Client, PagePath(page.Id)), saved: true);
        var pages = await GetJsonAsync(api.Client, PagesPath);
        Assert.Equal(workId, Assert.Single(pages[0].GetProperty("bookWorkIds").EnumerateArray()).GetString());
        Assert.Empty(pages[1].GetProperty("bookWorkIds").EnumerateArray());

        using var otherOwner = api.CreateClient("Other reader");
        Assert.Equal(HttpStatusCode.OK, await Save(otherOwner, PrimaryPath, book));
        await SavePlacementsAsync(api.Client, PrimaryPath);
        Assert.Equal(HttpStatusCode.OK, await Save(api.Client, PagePath(page.Id), book));
        Assert.Equal(HttpStatusCode.BadRequest, await Save(api.Client, PrimaryPath, book));
    }

    private static string PagePath(string pageId) => $"{PagesPath}/{pageId}";

    private static async Task<PageSummary> CreatePageAsync(HttpClient client, string previousPageId)
    {
        using var response = await client.PostAsJsonAsync(PagesPath, new { previousPageId }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var json = await ReadJsonAsync(response);
        var id = json.GetProperty("id").GetString();
        var placementCount = json.GetProperty("placementCount").GetInt32();
        Assert.NotNull(id);
        Assert.True(Guid.TryParseExact(id, "D", out _), $"Expected a D-format GUID but got '{id}'.");
        AssertSummary(json, id, placementCount);
        Assert.Equal(0, placementCount);
        return new PageSummary(id, placementCount);
    }

    private static async Task<JsonElement> SavePlacementsAsync(HttpClient client, string path,
        params (int Slot, string Kind)[] placements)
    {
        var payload = placements.Select(piece => new { slot = piece.Slot, kind = piece.Kind }).ToArray();
        using var response = await client.PutAsJsonAsync(path, new { placements = payload }, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await ReadJsonAsync(response);
    }

    private static (int Slot, string Kind)[] FourPlacements() =>
    [
        (2, "cat"),
        (3, "mushroom"),
        (4, "candle"),
        (5, "plant")
    ];

    private static (int Slot, string Kind)[] FivePlacements() =>
    [
        (2, "cat"),
        (3, "mushroom"),
        (4, "candle"),
        (5, "plant"),
        (6, "cat")
    ];

    private static async Task<JsonElement> GetJsonAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await ReadJsonAsync(response);
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync(Ct);
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static void AssertPageList(JsonElement value, params (string Id, int PlacementCount)[] expected)
    {
        var pages = value.EnumerateArray().ToArray();
        Assert.Equal(expected.Length, pages.Length);
        for (var index = 0; index < expected.Length; index++)
            AssertSummary(pages[index], expected[index].Id, expected[index].PlacementCount);
    }

    private static void AssertSummary(JsonElement value, string expectedId, int expectedPlacementCount)
    {
        Assert.Equal(expectedId, value.GetProperty("id").GetString());
        Assert.Equal(expectedPlacementCount, value.GetProperty("placementCount").GetInt32());
        Assert.Equal(new[] { "id", "placementCount", "bookWorkIds" },
            value.EnumerateObject().Select(property => property.Name));
    }

    private static void AssertLayout(JsonElement value, bool saved, params (int Slot, string Kind)[] expected)
    {
        Assert.Equal(saved, value.GetProperty("saved").GetBoolean());
        var placements = value.GetProperty("placements").EnumerateArray().ToArray();
        Assert.Equal(expected.Length, placements.Length);
        foreach (var (slot, kind) in expected)
        {
            var placement = Assert.Single(placements, piece => piece.GetProperty("slot").GetInt32() == slot);
            Assert.Equal(kind, placement.GetProperty("kind").GetString());
        }
    }

    private static string OwnerKey(string subject) => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new[] { "urn:mylittlelibrary:tests", subject })));

    private sealed record PageSummary(string Id, int PlacementCount);
}
