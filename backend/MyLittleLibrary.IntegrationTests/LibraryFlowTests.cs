using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Raven.Client.Documents.Operations;
using Xunit;

namespace MyLittleLibrary.IntegrationTests;

public sealed class LibraryFlowTests
{
    private const string BooksPath = "/api/library/books";
    private const string ReadingPath = "/api/reading-history/books";
    private const string WorkId = "OL10000W";
    private const string EditionId = "OL100001M";
    private const string Isbn = "9780547928227";
    private const string Title = "The Hobbit";
    private const string Author = "J. R. R. Tolkien";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(Title)]
    [InlineData(Author)]
    public async Task TextSearchReturnsAllStoredOptionsByExactWorkIdForAnotherReader(string query)
    {
        await using var api = new ApiScenario(query);
        api.Catalog.EditionPages = [[EditionId], ["OL100004M"]];
        await CreateShelfAsync(api.Client, "https://example.test/personal.jpg", 999, null, null);
        using (var seed = api.Store.OpenAsyncSession())
        {
            // Same title and author, but not the work ID returned by the provider.
            await seed.StoreAsync(new LibraryBook
            {
                WorkId = "OL654W", Title = Title, Authors = [Author], Subjects = [], Series = []
            }, LibraryBook.DocumentId("OL654W"), Ct);
            await seed.StoreAsync(new LibraryEdition
            {
                WorkId = "OL654W", EditionId = "OL654M", Title = Title, Publishers = [], Isbn10 = [], Isbn13 = [], PageCount = 654
            }, LibraryEdition.DocumentId("OL654M"), Ct);
            await seed.SaveChangesAsync(Ct);
        }
        var before = await api.Store.Maintenance.SendAsync(new GetStatisticsOperation(), Ct);

        using var other = api.CreateClient("another reader");
        var results = (await GetJsonAsync(other, $"/api/catalog/search?q={Uri.EscapeDataString(query)}")).EnumerateArray().ToArray();
        var cached = Assert.Single(results, work => work.GetProperty("workId").GetString() == WorkId);
        Assert.True(cached.GetProperty("usesStoredEditions").GetBoolean());
        Assert.False(cached.GetProperty("inLibrary").GetBoolean());
        Assert.Equal(JsonValueKind.Null, cached.GetProperty("readingState").ValueKind);
        var editions = cached.GetProperty("editions").EnumerateArray().ToArray();
        Assert.Equal([EditionId, "OL100004M"], editions.Select(edition => edition.GetProperty("editionId").GetString()));
        Assert.Equal(300, editions[0].GetProperty("pageCount").GetInt32());
        Assert.Equal("https://covers.openlibrary.org/b/id/1234-M.jpg?default=false", editions[0].GetProperty("coverUrl").GetString());
        Assert.Equal(Isbn, editions[0].GetProperty("isbn13")[0].GetString());
        Assert.False(Assert.Single(results, work => work.GetProperty("workId").GetString() == "OL10001W")
            .GetProperty("usesStoredEditions").GetBoolean());
        Assert.DoesNotContain(api.Catalog.Requests, uri => uri.AbsolutePath.EndsWith("/editions.json", StringComparison.Ordinal) && uri.Query.Contains("limit=25"));

        var after = await api.Store.Maintenance.SendAsync(new GetStatisticsOperation(), Ct);
        Assert.Equal(before.CountOfDocuments, after.CountOfDocuments);
        Assert.Equal(before.Indexes.Select(index => index.Name).Order(), after.Indexes.Select(index => index.Name).Order());
    }

    [Fact]
    public async Task UnstoredTextSearchKeepsOpenLibraryEditionSuggestionsAndPaging()
    {
        await using var api = new ApiScenario(Title);
        api.Catalog.EditionPages = [[EditionId], ["OL100002M"]];
        var results = await GetJsonAsync(api.Client, $"/api/catalog/search?q={Uri.EscapeDataString(Title)}");
        var work = Assert.Single(results.EnumerateArray(), result => result.GetProperty("workId").GetString() == WorkId);
        Assert.False(work.GetProperty("usesStoredEditions").GetBoolean());
        Assert.Equal(2, work.GetProperty("editions").GetArrayLength());
        var page = await GetJsonAsync(api.Client, $"/api/catalog/works/{WorkId}/editions");
        Assert.Equal(1, page.GetProperty("nextOffset").GetInt32());
        Assert.Equal(300, Assert.Single(page.GetProperty("editions").EnumerateArray()).GetProperty("pageCount").GetInt32());
        Assert.Equal(0, await DocumentCountAsync(api));
    }

    [Fact]
    public async Task ColdWorkOnlySaveImportsEditionsAndShelfAndHistoryStayIndependent()
    {
        await using var api = new ApiScenario(Title);

        using var shelf = await api.Client.PostAsJsonAsync(BooksPath, new
        {
            workId = WorkId,
            coverUrl = "https://example.test/alice-cover.jpg",
            pageCount = 336,
            format = EditionFormat.Print,
            isbn = (string?)null
        }, Ct);
        Assert.Equal(HttpStatusCode.Created, shelf.StatusCode);

        using var history = await api.Client.PostAsJsonAsync(ReadingPath, new
        {
            workId = WorkId,
            state = ReadingState.Read,
            coverUrl = "https://example.test/read-cover.jpg",
            pageCount = 336,
            format = EditionFormat.Print,
            isbn = Isbn,
            rating = 4.5m,
            reviewComment = "A classic"
        }, Ct);
        Assert.Equal(HttpStatusCode.Created, history.StatusCode);

        using var shelfRetry = await api.Client.PostAsJsonAsync(BooksPath, new
        {
            workId = WorkId,
            coverUrl = "https://example.test/retry.jpg",
            pageCount = 999,
            format = EditionFormat.Ebook,
            isbn = Isbn
        }, Ct);
        Assert.Equal(HttpStatusCode.OK, shelfRetry.StatusCode);
        using var historyRetry = await api.Client.PostAsJsonAsync(ReadingPath, new
        {
            workId = WorkId,
            state = ReadingState.DidNotFinish,
            coverUrl = "https://example.test/retry-history.jpg",
            pageCount = 999,
            format = EditionFormat.Ebook,
            isbn = (string?)null,
            rating = 1m
        }, Ct);
        Assert.Equal(HttpStatusCode.OK, historyRetry.StatusCode);

        Assert.Single(api.Catalog.Requests, uri => uri.AbsolutePath == "/search.json");
        Assert.Single(api.Catalog.Requests, uri => uri.AbsolutePath.EndsWith("/editions.json", StringComparison.Ordinal));
        Assert.Equal(5, await DocumentCountAsync(api));

        var shelfItem = Assert.Single((await GetJsonAsync(api.Client, BooksPath)).EnumerateArray());
        Assert.Equal(WorkId, shelfItem.GetProperty("workId").GetString());
        Assert.Equal("https://example.test/alice-cover.jpg", shelfItem.GetProperty("coverUrl").GetString());
        Assert.Equal(336, shelfItem.GetProperty("pageCount").GetInt32());
        Assert.Equal("Print", shelfItem.GetProperty("format").GetString());
        Assert.Equal(JsonValueKind.Null, shelfItem.GetProperty("isbn").ValueKind);

        var readItem = Assert.Single((await GetJsonAsync(api.Client, ReadingPath)).EnumerateArray());
        Assert.Equal(WorkId, readItem.GetProperty("workId").GetString());
        Assert.Equal("Read", readItem.GetProperty("state").GetString());
        Assert.Equal(336, readItem.GetProperty("pageCount").GetInt32());
        Assert.Equal(Isbn, readItem.GetProperty("isbn").GetString());

        var work = await GetJsonAsync(api.Client, $"{BooksPath}/{WorkId}");
        Assert.Equal(WorkId, work.GetProperty("work").GetProperty("workId").GetString());
        Assert.Equal(Title, work.GetProperty("work").GetProperty("title").GetString());
        Assert.Equal(Author, Assert.Single(work.GetProperty("work").GetProperty("authors").EnumerateArray()).GetString());
        Assert.False(work.TryGetProperty("edition", out _));
        Assert.Equal(336, work.GetProperty("pageCount").GetInt32());

        var historyDetails = await GetJsonAsync(api.Client, $"{ReadingPath}/{WorkId}");
        Assert.Equal(336, historyDetails.GetProperty("pageCount").GetInt32());
        Assert.Equal("Read", historyDetails.GetProperty("readingState").GetString());
        Assert.Equal(4.5m, historyDetails.GetProperty("rating").GetDecimal());
    }

    [Fact]
    public async Task WarmWorkOnlyCreatesSucceedWhenCatalogIsUnavailableAndPreservePersonalValues()
    {
        await using var api = new ApiScenario();
        await SeedWorkAsync(api);
        api.Catalog.FailSearches = true;

        using var aliceResponse = await api.Client.PostAsJsonAsync(BooksPath, new
        {
            workId = WorkId,
            coverUrl = "https://example.test/alice.jpg",
            pageCount = 336,
            format = EditionFormat.Print,
            isbn = Isbn
        }, Ct);
        Assert.Equal(HttpStatusCode.Created, aliceResponse.StatusCode);

        using var bob = api.CreateClient("Bob");
        using var bobResponse = await bob.PostAsJsonAsync(BooksPath, new
        {
            workId = WorkId,
            coverUrl = "https://example.test/bob.jpg",
            pageCount = 310,
            format = EditionFormat.Ebook,
            isbn = (string?)null
        }, Ct);
        Assert.Equal(HttpStatusCode.Created, bobResponse.StatusCode);
        Assert.Empty(api.Catalog.Requests);

        var alice = Assert.Single((await GetJsonAsync(api.Client, BooksPath)).EnumerateArray());
        var bobs = Assert.Single((await GetJsonAsync(bob, BooksPath)).EnumerateArray());
        Assert.Equal(336, alice.GetProperty("pageCount").GetInt32());
        Assert.Equal("https://example.test/alice.jpg", alice.GetProperty("coverUrl").GetString());
        Assert.Equal(310, bobs.GetProperty("pageCount").GetInt32());
        Assert.Equal("https://example.test/bob.jpg", bobs.GetProperty("coverUrl").GetString());
        Assert.Equal("Ebook", bobs.GetProperty("format").GetString());
    }

    [Fact]
    public async Task OwnerSnapshotsSurviveCatalogLookupAndExplicitClears()
    {
        await using var api = new ApiScenario();
        await SeedWorkAsync(api);

        using var alice = await api.Client.PostAsJsonAsync(BooksPath, new
        {
            workId = WorkId,
            editionId = EditionId,
            coverUrl = "https://example.test/alice.jpg",
            pageCount = 336,
            format = EditionFormat.Print,
            isbn = (string?)null
        }, Ct);
        Assert.Equal(HttpStatusCode.Created, alice.StatusCode);
        using var searchResponse = await api.Client.GetAsync($"/api/catalog/search?q={Uri.EscapeDataString(Isbn)}", Ct);
        var search = Assert.Single((await ReadJsonAsync(searchResponse, HttpStatusCode.OK)).EnumerateArray());
        Assert.Equal(Isbn, search.GetProperty("editions")[0].GetProperty("isbn13")[0].GetString());
        Assert.DoesNotContain(api.Catalog.Requests, uri => uri.AbsolutePath == "/search.json");
        using var read = await api.Client.PostAsJsonAsync(ReadingPath, new
        {
            workId = WorkId,
            state = ReadingState.Read,
            coverUrl = "https://example.test/history.jpg",
            pageCount = 336,
            format = EditionFormat.Print,
            isbn = Isbn,
            rating = 4m,
            reviewComment = "Saved review"
        }, Ct);
        Assert.Equal(HttpStatusCode.Created, read.StatusCode);

        using var bob = api.CreateClient("Bob");
        using var bobResponse = await bob.PostAsJsonAsync(BooksPath, new
        {
            workId = WorkId,
            coverUrl = "https://example.test/bob.jpg",
            pageCount = 310,
            format = EditionFormat.Ebook,
            isbn = "9780553386790"
        }, Ct);
        Assert.Equal(HttpStatusCode.Created, bobResponse.StatusCode);

        using var clear = await api.Client.PutAsJsonAsync($"{BooksPath}/{WorkId}/copy", new
        {
            coverUrl = (string?)null,
            pageCount = (int?)null,
            format = (EditionFormat?)null,
            isbn = (string?)null
        }, Ct);
        Assert.True(clear.IsSuccessStatusCode);

        var shelf = Assert.Single((await GetJsonAsync(api.Client, BooksPath)).EnumerateArray());
        Assert.Equal(JsonValueKind.Null, shelf.GetProperty("coverUrl").ValueKind);
        Assert.Equal(JsonValueKind.Null, shelf.GetProperty("pageCount").ValueKind);
        Assert.Equal(JsonValueKind.Null, shelf.GetProperty("format").ValueKind);
        Assert.Equal(JsonValueKind.Null, shelf.GetProperty("isbn").ValueKind);

        var history = Assert.Single((await GetJsonAsync(api.Client, ReadingPath)).EnumerateArray());
        Assert.Equal("https://example.test/history.jpg", history.GetProperty("coverUrl").GetString());
        Assert.Equal(336, history.GetProperty("pageCount").GetInt32());
        Assert.Equal(Isbn, history.GetProperty("isbn").GetString());
        Assert.Equal("Saved review", history.GetProperty("reviewComment").GetString());

        var bobShelf = Assert.Single((await GetJsonAsync(bob, BooksPath)).EnumerateArray());
        Assert.Equal(310, bobShelf.GetProperty("pageCount").GetInt32());
        Assert.Equal("https://example.test/bob.jpg", bobShelf.GetProperty("coverUrl").GetString());
        Assert.Equal("9780553386790", bobShelf.GetProperty("isbn").GetString());

        var catalog = await GetJsonAsync(api.Client, $"/api/catalog/works/{WorkId}/editions");
        Assert.Equal(300, catalog.GetProperty("editions")[0].GetProperty("pageCount").GetInt32());
    }

    [Fact]
    public async Task CopyEditsStateEditsAndReviewsPreserveTheOtherFields()
    {
        await using var api = new ApiScenario();
        await SeedWorkAsync(api);
        await CreateShelfAsync(api.Client, "https://example.test/shelf.jpg", 340, EditionFormat.Print, null);
        await CreateHistoryAsync(api.Client, ReadingState.Read, "https://example.test/history.jpg", 336, EditionFormat.Print,
            Isbn, 4.5m, "Keep this review");

        using var shelfCopy = await api.Client.PutAsJsonAsync($"{BooksPath}/{WorkId}/copy", new
        {
            coverUrl = "https://example.test/shelf-new.jpg",
            pageCount = 340,
            format = EditionFormat.Ebook,
            isbn = Isbn
        }, Ct);
        Assert.True(shelfCopy.IsSuccessStatusCode);
        var shelfDetails = await GetJsonAsync(api.Client, $"{BooksPath}/{WorkId}");
        Assert.Equal(340, shelfDetails.GetProperty("pageCount").GetInt32());
        Assert.Equal("Ebook", shelfDetails.GetProperty("format").GetString());
        Assert.Equal("Read", shelfDetails.GetProperty("readingState").GetString());

        using var historyCopy = await api.Client.PutAsJsonAsync($"{ReadingPath}/{WorkId}/copy", new
        {
            coverUrl = "https://example.test/history-new.jpg",
            pageCount = 336,
            format = EditionFormat.Print,
            isbn = Isbn
        }, Ct);
        Assert.True(historyCopy.IsSuccessStatusCode);
        var historyDetails = await GetJsonAsync(api.Client, $"{ReadingPath}/{WorkId}");
        Assert.Equal("Read", historyDetails.GetProperty("readingState").GetString());
        Assert.Equal(4.5m, historyDetails.GetProperty("rating").GetDecimal());
        Assert.Equal("Keep this review", historyDetails.GetProperty("reviewComment").GetString());
        Assert.Equal(336, historyDetails.GetProperty("pageCount").GetInt32());

        using var state = await api.Client.PutAsJsonAsync($"{ReadingPath}/{WorkId}", new
        {
            state = ReadingState.DidNotFinish,
            startDate = new DateOnly(2026, 1, 10)
        }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, state.StatusCode);
        var changed = await GetJsonAsync(api.Client, $"{ReadingPath}/{WorkId}");
        Assert.Equal("DidNotFinish", changed.GetProperty("readingState").GetString());
        Assert.Equal(336, changed.GetProperty("pageCount").GetInt32());
        Assert.Equal(JsonValueKind.Null, changed.GetProperty("rating").ValueKind);
        Assert.Equal(JsonValueKind.Null, changed.GetProperty("reviewComment").ValueKind);

        using var review = await api.Client.PutAsJsonAsync($"{ReadingPath}/{WorkId}/review", new
        {
            rating = 3.5m,
            reviewComment = "Changed after state"
        }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, review.StatusCode);
        var reviewed = await GetJsonAsync(api.Client, $"{ReadingPath}/{WorkId}");
        Assert.Equal("DidNotFinish", reviewed.GetProperty("readingState").GetString());
        Assert.Equal(3.5m, reviewed.GetProperty("rating").GetDecimal());
        Assert.Equal("Changed after state", reviewed.GetProperty("reviewComment").GetString());
        Assert.Equal(336, reviewed.GetProperty("pageCount").GetInt32());
    }

    [Fact]
    public async Task MembershipsAreOwnerScopedAndCanBeDeletedIndependently()
    {
        await using var api = new ApiScenario(Title, Title);
        await SeedWorkAsync(api);
        using var bob = api.CreateClient("Bob");
        await CreateShelfAsync(api.Client, "https://example.test/alice.jpg", 336, EditionFormat.Print, null);
        await CreateHistoryAsync(api.Client, ReadingState.Read, "https://example.test/history.jpg", 336, EditionFormat.Print, Isbn, 5m, "Alice");
        await CreateShelfAsync(bob, "https://example.test/bob.jpg", 310, EditionFormat.Ebook, null);

        Assert.Single((await GetJsonAsync(api.Client, BooksPath)).EnumerateArray());
        Assert.Single((await GetJsonAsync(api.Client, ReadingPath)).EnumerateArray());
        Assert.Single((await GetJsonAsync(bob, BooksPath)).EnumerateArray());
        Assert.Empty((await GetJsonAsync(bob, ReadingPath)).EnumerateArray());

        var aliceWorks = await GetJsonAsync(api.Client, "/api/catalog/search?q=The%20Hobbit");
        var aliceCatalog = Assert.Single(aliceWorks.EnumerateArray(), work => work.GetProperty("workId").GetString() == WorkId);
        var noEditions = Assert.Single(aliceWorks.EnumerateArray(), work => work.GetProperty("workId").GetString() == "OL10001W");
        Assert.Empty(noEditions.GetProperty("editions").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, noEditions.GetProperty("readingState").ValueKind);
        Assert.True(aliceCatalog.GetProperty("inLibrary").GetBoolean());
        Assert.Equal("Read", aliceCatalog.GetProperty("readingState").GetString());
        var bobCatalog = Assert.Single((await GetJsonAsync(bob, "/api/catalog/search?q=The%20Hobbit")).EnumerateArray(),
            work => work.GetProperty("workId").GetString() == WorkId);
        Assert.True(bobCatalog.GetProperty("inLibrary").GetBoolean());
        Assert.Equal(JsonValueKind.Null, bobCatalog.GetProperty("readingState").ValueKind);

        using var noMembership = api.CreateClient("Charlie");
        using var hidden = await noMembership.GetAsync($"{BooksPath}/{WorkId}", Ct);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);

        using var removeShelf = await api.Client.DeleteAsync($"{BooksPath}/{WorkId}", Ct);
        Assert.Equal(HttpStatusCode.NoContent, removeShelf.StatusCode);
        Assert.Empty((await GetJsonAsync(api.Client, BooksPath)).EnumerateArray());
        Assert.Single((await GetJsonAsync(api.Client, ReadingPath)).EnumerateArray());
        Assert.Equal("Read", (await GetJsonAsync(api.Client, $"{ReadingPath}/{WorkId}")).GetProperty("readingState").GetString());
        Assert.Single((await GetJsonAsync(bob, BooksPath)).EnumerateArray());

        using var removeHistory = await api.Client.DeleteAsync($"{ReadingPath}/{WorkId}", Ct);
        Assert.Equal(HttpStatusCode.NoContent, removeHistory.StatusCode);
        Assert.Empty((await GetJsonAsync(api.Client, ReadingPath)).EnumerateArray());
        using var repeat = await api.Client.DeleteAsync($"{ReadingPath}/{WorkId}", Ct);
        Assert.Equal(HttpStatusCode.NoContent, repeat.StatusCode);
    }

    [Fact]
    public async Task RepeatedConcurrentCreatesReturnOneOwnerWorkEntryPerCollection()
    {
        await using var api = new ApiScenario();
        await SeedWorkAsync(api);

        var shelfWrites = await Task.WhenAll(
            CreateShelfResponseAsync(api.Client, "https://example.test/one.jpg", 336),
            CreateShelfResponseAsync(api.Client, "https://example.test/two.jpg", 337));
        Assert.Equal(new[] { HttpStatusCode.OK, HttpStatusCode.Created }, shelfWrites.Select(r => r.StatusCode).Order());
        foreach (var response in shelfWrites) response.Dispose();

        var historyWrites = await Task.WhenAll(
            CreateHistoryResponseAsync(api.Client, "https://example.test/read-one.jpg", 336),
            CreateHistoryResponseAsync(api.Client, "https://example.test/read-two.jpg", 337));
        Assert.Equal(new[] { HttpStatusCode.OK, HttpStatusCode.Created }, historyWrites.Select(r => r.StatusCode).Order());
        foreach (var response in historyWrites) response.Dispose();

        Assert.Single((await GetJsonAsync(api.Client, BooksPath)).EnumerateArray());
        Assert.Single((await GetJsonAsync(api.Client, ReadingPath)).EnumerateArray());
        var rawShelf = await RawDocumentsAsync(api, "LibraryEntries/");
        var rawHistory = await RawDocumentsAsync(api, "ReadingHistoryEntries/");
        Assert.Single(rawShelf);
        Assert.Single(rawHistory);
        AssertRawWorkDocument(rawShelf[0]);
        AssertRawWorkDocument(rawHistory[0]);
    }

    [Fact]
    public async Task CatalogBrowsePaginatesByProviderOffsetAndReturnsWorkMembershipFlags()
    {
        await using var api = new ApiScenario();
        api.Catalog.EditionPages = [[EditionId, "OL100004M"], ["OL100005M"], ["OL100002M"]];
        await SeedWorkAsync(api);
        await CreateShelfAsync(api.Client, null, null, null, null);
        await CreateHistoryAsync(api.Client, ReadingState.Read, null, null, null, null, null, null);

        var first = await GetJsonAsync(api.Client, $"/api/catalog/works/{WorkId}/editions");
        Assert.True(first.GetProperty("inLibrary").GetBoolean());
        Assert.Equal("Read", first.GetProperty("readingState").GetString());
        Assert.Single(first.GetProperty("editions").EnumerateArray());
        Assert.False(first.GetProperty("editions")[0].TryGetProperty("inLibrary", out _));
        Assert.False(first.GetProperty("editions")[0].TryGetProperty("readingState", out _));
        Assert.Equal(2, first.GetProperty("nextOffset").GetInt32());

        var second = await GetJsonAsync(api.Client, $"/api/catalog/works/{WorkId}/editions?offset=2");
        Assert.Empty(second.GetProperty("editions").EnumerateArray());
        Assert.Equal(3, second.GetProperty("nextOffset").GetInt32());
        var third = await GetJsonAsync(api.Client, $"/api/catalog/works/{WorkId}/editions?offset=3");
        Assert.Equal("OL100002M", third.GetProperty("editions")[0].GetProperty("editionId").GetString());
        Assert.True(third.GetProperty("inLibrary").GetBoolean());
        Assert.Equal("Read", third.GetProperty("readingState").GetString());
        Assert.Equal(JsonValueKind.Null, third.GetProperty("nextOffset").ValueKind);
    }

    [Fact]
    public async Task WorkDetailsUseWorkRoutesAndLegacyEditionDetailsAreGone()
    {
        await using var api = new ApiScenario();
        await SeedWorkAsync(api);
        await CreateShelfAsync(api.Client, null, 336, EditionFormat.Print, null);

        var details = await GetJsonAsync(api.Client, $"{BooksPath}/{WorkId}");
        Assert.Equal(WorkId, details.GetProperty("work").GetProperty("workId").GetString());
        Assert.Equal(336, details.GetProperty("pageCount").GetInt32());
        Assert.False(details.TryGetProperty("edition", out _));

        using var oldDetails = await api.Client.GetAsync($"/api/books/{EditionId}", Ct);
        Assert.Equal(HttpStatusCode.NotFound, oldDetails.StatusCode);
        using var oldShelfDelete = await api.Client.DeleteAsync($"{BooksPath}/{EditionId}", Ct);
        Assert.Equal(HttpStatusCode.NotFound, oldShelfDelete.StatusCode);
        using var invalidCreate = await api.Client.PostAsJsonAsync(BooksPath, new { pageCount = 1 }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalidCreate.StatusCode);
        Assert.Empty(api.Catalog.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CatalogReadsDoNotWriteAndSavingCommitsEveryEdition(bool markRead)
    {
        await using var api = new ApiScenario($"isbn:{Isbn}");
        api.Catalog.EditionPages = [[EditionId], ["OL100002M", "OL100004M", "OL100008M"]];
        var client = api.Client; // Start the host and register indexes before comparing database state.
        var before = await api.Store.Maintenance.SendAsync(new GetStatisticsOperation(), Ct);
        var search = await GetJsonAsync(client, $"/api/catalog/search?q={Isbn}");
        Assert.Contains(search.EnumerateArray(), work => work.GetProperty("workId").GetString() == WorkId);
        var first = await GetJsonAsync(client, $"/api/catalog/works/{WorkId}/editions");
        Assert.Equal(1, first.GetProperty("nextOffset").GetInt32());
        var second = await GetJsonAsync(client, $"/api/catalog/works/{WorkId}/editions?offset=1");
        Assert.Equal("OL100002M", Assert.Single(second.GetProperty("editions").EnumerateArray()).GetProperty("editionId").GetString());
        var after = await api.Store.Maintenance.SendAsync(new GetStatisticsOperation(), Ct);
        Assert.Equal(0, after.CountOfDocuments);
        Assert.Equal(before.Indexes.Select(index => index.Name).Order(), after.Indexes.Select(index => index.Name).Order());

        var path = markRead ? ReadingPath : BooksPath;
        var body = new Dictionary<string, object> { ["workId"] = WorkId, ["editionId"] = EditionId, ["pageCount"] = 336 };
        if (markRead) body["state"] = ReadingState.Read;
        using var save = await client.PostAsJsonAsync(path, body, Ct);
        Assert.Equal(HttpStatusCode.Created, save.StatusCode);
        var detail = await GetJsonAsync(client, $"{path}/{WorkId}");
        Assert.Equal(336, detail.GetProperty("pageCount").GetInt32());
        Assert.Equal(JsonValueKind.Null, detail.GetProperty("isbn").ValueKind);
        using var verify = api.Store.OpenAsyncSession();
        var editions = await verify.Advanced.LoadStartingWithAsync<LibraryEdition>("LibraryEditions/", token: Ct);
        Assert.Equal([EditionId, "OL100002M", "OL100004M", "OL100008M"], editions.Select(e => e.EditionId).Order(StringComparer.Ordinal));
        Assert.All(editions, e => Assert.Equal(WorkId, e.WorkId));
        var edition = Assert.Single(editions, e => e.EditionId == EditionId);
        Assert.Equal((WorkId, EditionId, (int?)300), (edition.WorkId, edition.EditionId, edition.PageCount));
        var work = await verify.LoadAsync<LibraryBook>(LibraryBook.DocumentId(WorkId), Ct);
        Assert.True(work.EditionsImported);
        Assert.False(detail.GetProperty("work").TryGetProperty("editionsImported", out _));

        using var repeat = await client.PostAsJsonAsync(path, body, Ct);
        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
        Assert.Equal(6, await DocumentCountAsync(api));
        Assert.Equal(["?limit=100&offset=0", "?limit=100&offset=1"], api.Catalog.Requests
            .Where(uri => uri.AbsolutePath.EndsWith("/editions.json", StringComparison.Ordinal) && uri.Query.Contains("limit=100", StringComparison.Ordinal))
            .Select(uri => uri.Query));
        Assert.DoesNotContain(api.Catalog.Requests, uri => uri.AbsolutePath.StartsWith("/books/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("OL100002M", HttpStatusCode.NotFound)]
    [InlineData("OL100006M", HttpStatusCode.ServiceUnavailable)]
    public async Task SelectedEditionMismatchOrOutageLeavesNoCatalogOrPersonalDocuments(string editionId, HttpStatusCode expected)
    {
        await using var api = new ApiScenario();
        api.Catalog.EditionPages = [[EditionId]];
        using var response = await api.Client.PostAsJsonAsync(BooksPath, new { workId = WorkId, editionId, pageCount = 336 }, Ct);
        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(0, await DocumentCountAsync(api));
        Assert.DoesNotContain(api.Catalog.Requests, uri => uri.AbsolutePath == $"/works/{WorkId}.json");
    }

    [Fact]
    public async Task FailedLaterEditionPageLeavesNoDocumentsOnAColdSave()
    {
        await using var api = new ApiScenario();
        api.Catalog.EditionPages = [[EditionId], ["OL100004M"]];
        api.Catalog.FailEditionOffset = 1;

        using var response = await CreateShelfResponseAsync(api.Client, null, null);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains(api.Catalog.Requests, uri => uri.Query == "?limit=100&offset=1");
        Assert.Equal(0, await DocumentCountAsync(api));
    }

    [Fact]
    public async Task LegacyPartialWorkIsCompletedOnSaveWithoutReplacingCatalogRecords()
    {
        await using var api = new ApiScenario();
        await SeedWorkAsync(api, editionsImported: false);
        using (var seed = api.Store.OpenAsyncSession())
        {
            await seed.StoreAsync(new LibraryEdition
            {
                WorkId = WorkId, EditionId = EditionId, Title = "Stored title", Isbn13 = [Isbn], Isbn10 = [], Publishers = []
            }, LibraryEdition.DocumentId(EditionId), Ct);
            await seed.SaveChangesAsync(Ct);
        }
        api.Catalog.EditionPages = [[EditionId], ["OL100004M"]];
        api.Catalog.FailEditionOffset = 1;
        using var failed = await CreateShelfResponseAsync(api.Client, null, null);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        using (var verify = api.Store.OpenAsyncSession())
        {
            Assert.False((await verify.LoadAsync<LibraryBook>(LibraryBook.DocumentId(WorkId), Ct)).EditionsImported);
            Assert.Equal(2, await DocumentCountAsync(api));
        }

        api.Catalog.FailEditionOffset = null;
        await CreateShelfAsync(api.Client, null, null, null, null);
        using var completed = api.Store.OpenAsyncSession();
        Assert.True((await completed.LoadAsync<LibraryBook>(LibraryBook.DocumentId(WorkId), Ct)).EditionsImported);
        Assert.Equal("Stored title", (await completed.LoadAsync<LibraryEdition>(LibraryEdition.DocumentId(EditionId), Ct)).Title);
        Assert.NotNull(await completed.LoadAsync<LibraryEdition>(LibraryEdition.DocumentId("OL100004M"), Ct));
        Assert.Equal(4, await DocumentCountAsync(api));
        Assert.DoesNotContain(api.Catalog.Requests, uri => uri.AbsolutePath == "/search.json");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IsbnLookupSkipsEditionsWithMissingWorksAndUsesProviderOnlyWithoutALocalMatch(bool hasLocalMatch)
    {
        await using var api = new ApiScenario($"isbn:{Isbn}");
        api.Catalog.FailSearches = true;
        if (hasLocalMatch) await SeedWorkAsync(api);
        using (var seed = api.Store.OpenAsyncSession())
        {
            foreach (var (workId, editionId) in new[] { (WorkId, EditionId), ("OL10001W", "OL100002M") })
                await seed.StoreAsync(new LibraryEdition
                {
                    WorkId = workId, EditionId = editionId, Title = Title, Isbn13 = [Isbn], Isbn10 = [], Publishers = []
                }, LibraryEdition.DocumentId(editionId), Ct);
            await seed.SaveChangesAsync(Ct);
        }

        using var search = await api.Client.GetAsync($"/api/catalog/search?q={Isbn}", Ct);
        if (hasLocalMatch)
        {
            var work = Assert.Single((await ReadJsonAsync(search, HttpStatusCode.OK)).EnumerateArray());
            Assert.Equal(WorkId, work.GetProperty("workId").GetString());
            Assert.Equal(EditionId, Assert.Single(work.GetProperty("editions").EnumerateArray()).GetProperty("editionId").GetString());
            Assert.Empty(api.Catalog.Requests);
        }
        else
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, search.StatusCode);
            Assert.Single(api.Catalog.Requests, uri => uri.AbsolutePath == "/search.json");
        }
        Assert.Equal(hasLocalMatch ? 3 : 2, await DocumentCountAsync(api));
    }

    [Fact]
    public async Task InvalidReadingCreateDoesNotCreateAnEntryOrCallTheProvider()
    {
        await using var api = new ApiScenario();
        using var missingState = await api.Client.PostAsJsonAsync(ReadingPath, new { workId = WorkId }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, missingState.StatusCode);
        using var invalidState = await api.Client.PostAsJsonAsync(ReadingPath, new { workId = WorkId, state = "Finished" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalidState.StatusCode);
        using var integerState = await api.Client.PostAsJsonAsync(ReadingPath, new { workId = WorkId, state = 1 }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, integerState.StatusCode);
        Assert.Empty(api.Catalog.Requests);
        Assert.Empty(await RawDocumentsAsync(api, "ReadingHistoryEntries/"));
        Assert.Equal(0, await DocumentCountAsync(api));
    }

    private static async Task SeedWorkAsync(ApiScenario api, bool editionsImported = true)
    {
        using var session = api.Store.OpenAsyncSession();
        await session.StoreAsync(new LibraryBook
        {
            WorkId = WorkId,
            Title = Title,
            Authors = [Author],
            Subjects = ["Fantasy"],
            Series = ["Middle-earth"],
            FirstPublicationYear = 1937,
            Description = "A description of the work.",
            EditionsImported = editionsImported
        }, LibraryBook.DocumentId(WorkId), Ct);
        await session.SaveChangesAsync(Ct);
    }

    private static async Task CreateShelfAsync(HttpClient client, string? coverUrl, int? pageCount, EditionFormat? format, string? isbn)
    {
        using var response = await CreateShelfResponseAsync(client, coverUrl, pageCount, format, isbn);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    private static Task<HttpResponseMessage> CreateShelfResponseAsync(HttpClient client, string? coverUrl, int? pageCount,
        EditionFormat? format = EditionFormat.Print, string? isbn = null)
    {
        var body = new Dictionary<string, object?> { ["workId"] = WorkId };
        if (coverUrl is not null) body["coverUrl"] = coverUrl;
        if (pageCount is not null) body["pageCount"] = pageCount;
        if (format is not null) body["format"] = format;
        if (isbn is not null) body["isbn"] = isbn;
        return client.PostAsJsonAsync(BooksPath, body, Ct);
    }

    private static async Task CreateHistoryAsync(HttpClient client, ReadingState state, string? coverUrl, int? pageCount,
        EditionFormat? format, string? isbn, decimal? rating, string? review)
    {
        using var response = await CreateHistoryResponseAsync(client, coverUrl, pageCount, format, isbn, state, rating, review);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    private static Task<HttpResponseMessage> CreateHistoryResponseAsync(HttpClient client, string? coverUrl, int? pageCount,
        EditionFormat? format = EditionFormat.Print, string? isbn = null, ReadingState state = ReadingState.Read,
        decimal? rating = null, string? review = null)
    {
        var body = new Dictionary<string, object?> { ["workId"] = WorkId, ["state"] = state };
        if (coverUrl is not null) body["coverUrl"] = coverUrl;
        if (pageCount is not null) body["pageCount"] = pageCount;
        if (format is not null) body["format"] = format;
        if (isbn is not null) body["isbn"] = isbn;
        if (rating is not null) body["rating"] = rating;
        if (review is not null) body["reviewComment"] = review;
        return client.PostAsJsonAsync(ReadingPath, body, Ct);
    }

    private static async Task<JsonElement> GetJsonAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path, Ct);
        return await ReadJsonAsync(response, HttpStatusCode.OK);
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        Assert.Equal(expected, response.StatusCode);
        return Assert.IsType<JsonElement>(await response.Content.ReadFromJsonAsync<JsonElement>(Ct));
    }

    private static async Task<Dictionary<string, object?>[]> RawDocumentsAsync(ApiScenario api, string prefix)
    {
        using var session = api.Store.OpenAsyncSession();
        return (await session.Advanced.LoadStartingWithAsync<Dictionary<string, object?>>(prefix, token: Ct)).ToArray();
    }

    private static void AssertRawWorkDocument(Dictionary<string, object?> document)
    {
        Assert.Contains(document.Keys, key => key.Equals("WorkId", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(document.Keys, key => key.Equals("EditionId", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<long> DocumentCountAsync(ApiScenario api) =>
        (await api.Store.Maintenance.SendAsync(new GetStatisticsOperation(), Ct)).CountOfDocuments;
}
