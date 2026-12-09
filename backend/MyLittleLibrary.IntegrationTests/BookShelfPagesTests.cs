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
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task LegacyPrimaryShelfSurvivesAdditionalPageCreateAndEditAndPrimaryCanStillBeUpdated()
    {
        await using var api = new ApiScenario();
        var legacyPlacements = new[]
        {
            new { Slot = 2, Kind = "cat" },
            new { Slot = 3, Kind = "mushroom" }
        };
        using (var session = api.Store.OpenAsyncSession())
        {
            await session.StoreAsync(
                new { Placements = legacyPlacements },
                BookShelfDocument.DocumentId(OwnerKey("Reader")), Ct);
            await session.SaveChangesAsync(Ct);
        }

        var beforePages = await GetJsonAsync(api.Client, PrimaryPath);
        AssertLayout(beforePages, saved: true, (2, "cat"), (3, "mushroom"));
        var primaryPlacements = beforePages.GetProperty("placements").GetRawText();

        var page = await CreatePageAsync(api.Client, "Reading nook");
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
        var page = await CreatePageAsync(api.Client, "Empty page");

        using var reloadedClient = api.CreateClient("Reader");
        var layout = await GetJsonAsync(reloadedClient, PagePath(page.Id));

        AssertLayout(layout, saved: true);
        AssertLayout(await GetJsonAsync(reloadedClient, PrimaryPath), saved: false);
        Assert.Empty(api.Catalog.Requests);
    }

    [Fact]
    public async Task PagesListStartsWithMainAndKeepsCreationOrderAcrossReload()
    {
        await using var api = new ApiScenario();

        var initial = await GetJsonAsync(api.Client, PagesPath);
        AssertSummary(Assert.Single(initial.EnumerateArray()), "main", "Main shelf");

        var created = new[]
        {
            await CreatePageAsync(api.Client, "First page"),
            await CreatePageAsync(api.Client, "Second page"),
            await CreatePageAsync(api.Client, "Third page")
        };

        using var reloadedClient = api.CreateClient("Reader");
        var listed = (await GetJsonAsync(reloadedClient, PagesPath)).EnumerateArray().ToArray();
        Assert.Equal(4, listed.Length);
        AssertSummary(listed[0], "main", "Main shelf");
        for (var index = 0; index < created.Length; index++)
            AssertSummary(listed[index + 1], created[index].Id, created[index].Name);
    }

    [Fact]
    public async Task OtherUsersCannotReadOrWriteAnotherUsersPageOrAnUnknownPage()
    {
        await using var api = new ApiScenario();
        using var alice = api.CreateClient("Alice");
        using var bob = api.CreateClient("Bob");
        var page = await CreatePageAsync(alice, "Alice page");

        var bobPages = await GetJsonAsync(bob, PagesPath);
        var bobListed = bobPages.EnumerateArray().ToArray();
        Assert.Single(bobListed);
        AssertSummary(bobListed[0], "main", "Main shelf");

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
        var page = await CreatePageAsync(api.Client, "Private page");
        using var anonymous = api.CreateClient(null);

        using (var list = await anonymous.GetAsync(PagesPath, Ct))
            Assert.Equal(HttpStatusCode.Unauthorized, list.StatusCode);
        using (var create = await anonymous.PostAsJsonAsync(PagesPath, new { name = "No access" }, Ct))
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
    public async Task PageNamesAreTrimmedAndMustBeBetweenOneAndSixtyCharacters()
    {
        await using var api = new ApiScenario();
        var trimmed = await CreatePageAsync(api.Client, "  Reading nook  ");
        Assert.Equal("Reading nook", trimmed.Name);

        var maximum = new string('x', 60);
        var sixtyCharacters = await CreatePageAsync(api.Client, maximum);
        Assert.Equal(maximum, sixtyCharacters.Name);

        await AssertInvalidNameAsync(api.Client, null);
        await AssertInvalidNameAsync(api.Client, "");
        await AssertInvalidNameAsync(api.Client, "   \t\r\n");
        await AssertInvalidNameAsync(api.Client, new string('x', 61));

        var listed = (await GetJsonAsync(api.Client, PagesPath)).EnumerateArray().ToArray();
        Assert.Equal(3, listed.Length);
        AssertSummary(listed[0], "main", "Main shelf");
        AssertSummary(listed[1], trimmed.Id, "Reading nook");
        AssertSummary(listed[2], sixtyCharacters.Id, maximum);
    }

    private static string PagePath(string pageId) => $"{PagesPath}/{pageId}";

    private static async Task<PageSummary> CreatePageAsync(HttpClient client, string name)
    {
        using var response = await client.PostAsJsonAsync(PagesPath, new { name }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var json = await ReadJsonAsync(response);
        var id = json.GetProperty("id").GetString();
        var returnedName = json.GetProperty("name").GetString();
        Assert.NotNull(id);
        Assert.NotNull(returnedName);
        Assert.True(Guid.TryParseExact(id, "D", out _), $"Expected a D-format GUID but got '{id}'.");
        AssertSummary(json, id, returnedName);
        return new PageSummary(id, returnedName);
    }

    private static async Task AssertInvalidNameAsync(HttpClient client, string? name)
    {
        using var response = await client.PostAsJsonAsync(PagesPath, new { name }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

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

    private static void AssertSummary(JsonElement value, string expectedId, string expectedName)
    {
        Assert.Equal(expectedId, value.GetProperty("id").GetString());
        Assert.Equal(expectedName, value.GetProperty("name").GetString());
        Assert.Equal(new[] { "id", "name" }, value.EnumerateObject().Select(property => property.Name));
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

    private sealed record PageSummary(string Id, string Name);
}
