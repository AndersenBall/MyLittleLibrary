using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Raven.Client.Documents.Commands.Batches;
using Raven.Client.Documents.Operations;
using Xunit;

namespace MyLittleLibrary.IntegrationTests;

public sealed class BulkImportTests
{
    private const string BooksPath = "/api/library/books";
    private const string ReadPath = "/api/reading-history/books";
    private const string BulkPath = "/api/library/bulk-import";
    private const string CachedWork = "OL20000W";
    private const string OtherWork = "OL20001W";
    private const string ColdWork = "OL10000W";
    private const string Match = "9780547928227";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task IsbnMatchesByWorkAndWritesOnlyTheRequestedMissingMemberships()
    {
        await using var api = new ApiScenario();
        using (var seed = api.Store.OpenAsyncSession())
        {
            await seed.StoreAsync(Work(CachedWork), LibraryBook.DocumentId(CachedWork), Ct);
            await seed.StoreAsync(Work(OtherWork), LibraryBook.DocumentId(OtherWork), Ct);
            LibraryEdition[] editions =
            [
                Edition("OL200001M", CachedWork, [], ["054792822X"], 310, EditionFormat.Print),
                Edition("OL200002M", CachedWork, [Match], [], 320, EditionFormat.Print),
                Edition("OL200003M", CachedWork, ["9780553386790"], [], 336, EditionFormat.Print),
                Edition("OL200004M", CachedWork, ["9783000000003"], [], null, EditionFormat.Ebook),
                Edition("OL200005M", OtherWork, ["9783000000003"], [], 200, EditionFormat.Ebook),
                Edition("OL200006M", "OL29999W", ["9782000000006"], [], 250, EditionFormat.Print),
            ];
            foreach (var edition in editions)
                await seed.StoreAsync(edition, LibraryEdition.DocumentId(edition.EditionId), Ct);
            await seed.SaveChangesAsync(Ct);
        }
        var date = new DateOnly(2024, 2, 1);
        BulkImportRow[] rows =
        [
            new() { Isbn = "0-547-92822-X", IsOwned = false, State = ReadingState.Read, Rating = 3.5m, Format = EditionFormat.Audiobook, FinishDate = date },
            new() { Isbn = "9780553386790", IsOwned = true, State = ReadingState.ToBeRead, PersonalIsbn = "0-547-92822-X" },
            new() { Isbn = Match, IsOwned = true, State = ReadingState.Read, Rating = 5, PageCount = 999 },
            new() { Isbn = "9783000000003", IsOwned = true, State = ReadingState.ToBeRead },
            new() { Isbn = "9782000000006", IsOwned = true, State = ReadingState.Read },
            new() { Isbn = "uid-123", IsOwned = true, State = ReadingState.Read },
        ];
        var actual = await ImportAsync(api.Client, rows);
        Assert.Equal(["historyOnly", "libraryOnly", "existing", "existing", "needsLookup", "needsLookup"],
            actual.Select(result => result.Status));

        var shelf = Assert.Single(await GetAsync<GalleryBook[]>(api.Client, BooksPath));
        Assert.Equal(CachedWork, shelf.WorkId);
        Assert.Equal((336, EditionFormat.Print, Match), (shelf.PageCount, shelf.Format, shelf.Isbn));
        var read = Assert.Single(await GetAsync<ReadGalleryBook[]>(api.Client, ReadPath));
        Assert.Equal((CachedWork, ReadingState.Read, (decimal?)3.5m), (read.WorkId, read.State, read.Rating));
        Assert.Equal(EditionFormat.Audiobook, read.Format); // The CSV user's format wins.
        Assert.Null(read.PageCount); // Conflicting catalog counts are not copied.
        Assert.Null(read.Isbn); // Neither ISBN-10 nor ISBN-13 lookup identifiers are copied.
        Assert.Equal(date, (await GetAsync<BookDetails>(api.Client, $"{ReadPath}/{CachedWork}")).FinishDate);

        using var other = api.CreateClient("other reader");
        Assert.Empty(await GetAsync<GalleryBook[]>(other, BooksPath));
        Assert.Empty(await GetAsync<ReadGalleryBook[]>(other, ReadPath));
        Assert.Equal("libraryAndHistory", Assert.Single(await ImportAsync(other, [rows[1]])).Status);
        Assert.Equal(ReadingState.ToBeRead, Assert.Single(await GetAsync<ReadGalleryBook[]>(other, ReadPath)).State);
        Assert.Equal(ReadingState.Read, Assert.Single(await GetAsync<ReadGalleryBook[]>(api.Client, ReadPath)).State);
        Assert.Empty(api.Catalog.Requests);
    }

    [Fact]
    public async Task CachedIsbnSelectsTheFirstStoredWorkByIdEvenWhenAnotherWorkMatches()
    {
        await using var api = new ApiScenario();
        using (var seed = api.Store.OpenAsyncSession())
        {
            await seed.StoreAsync(Work(OtherWork), LibraryBook.DocumentId(OtherWork), Ct);
            await seed.StoreAsync(Work(CachedWork), LibraryBook.DocumentId(CachedWork), Ct);
            LibraryEdition[] editions =
            [
                Edition("OL200001M", OtherWork, [Match], [], 400, EditionFormat.Ebook),
                Edition("OL200002M", "OL19999W", [Match], [], 123, EditionFormat.Audiobook), // Missing work; not confirmed.
                Edition("OL200099M", CachedWork, [], ["054792822X"], 336, EditionFormat.Print),
            ];
            foreach (var edition in editions)
                await seed.StoreAsync(edition, LibraryEdition.DocumentId(edition.EditionId), Ct);
            await seed.SaveChangesAsync(Ct);
        }

        var first = await ImportAsync(api.Client, [new() { Isbn = Match, IsOwned = false, State = ReadingState.Read, Rating = 4 }]);
        Assert.Equal("historyOnly", Assert.Single(first).Status);
        var reimport = await ImportAsync(api.Client,
            [new() { Isbn = "0-547-92822-X", IsOwned = true, State = ReadingState.ToBeRead }]);
        Assert.Equal("libraryOnly", Assert.Single(reimport).Status);
        var shelf = Assert.Single(await GetAsync<GalleryBook[]>(api.Client, BooksPath));
        Assert.Equal((CachedWork, (int?)336, (EditionFormat?)EditionFormat.Print), (shelf.WorkId, shelf.PageCount, shelf.Format));
        var read = Assert.Single(await GetAsync<ReadGalleryBook[]>(api.Client, ReadPath));
        Assert.Equal((CachedWork, ReadingState.Read, (decimal?)4), (read.WorkId, read.State, read.Rating));
        Assert.Null(read.Isbn);
        Assert.Empty(api.Catalog.Requests);
    }

    [Fact]
    public async Task ResolvedCatalogRowCommitsAllEditionsAndBothCopiesAndReimportPreservesEdits()
    {
        await using var api = new ApiScenario();
        api.Catalog.EditionPages = [["OL100001M"], ["OL100004M"]];
        api.Catalog.FailEditionOffset = 1;
        BulkImportRow row = new()
        {
            WorkId = ColdWork, EditionId = "OL100001M", Isbn = "storygraph-uid", IsOwned = true, State = ReadingState.Read,
            PageCount = 336, Format = EditionFormat.Audiobook, CoverUrl = "https://example.test/cover.jpg", Rating = 4.5m,
            StartDate = new(2024, 6, 1), FinishDate = new(2024, 6, 10),
        };
        Assert.Equal("failed", Assert.Single(await ImportAsync(api.Client, [row])).Status);
        Assert.Equal(0, (await api.Store.Maintenance.SendAsync(new GetStatisticsOperation(), Ct)).CountOfDocuments);
        api.Catalog.FailEditionOffset = null;
        Assert.Equal("libraryAndHistory", Assert.Single(await ImportAsync(api.Client, [row])).Status);
        var shelf = await GetAsync<BookDetails>(api.Client, $"{BooksPath}/{ColdWork}");
        var history = await GetAsync<BookDetails>(api.Client, $"{ReadPath}/{ColdWork}");
        Assert.Equal("The Hobbit", shelf.Work.Title);
        Assert.Equal((row.PageCount, row.Format, row.CoverUrl), (shelf.PageCount, shelf.Format, shelf.CoverUrl));
        Assert.Equal((shelf.PageCount, shelf.Format, shelf.CoverUrl), (history.PageCount, history.Format, history.CoverUrl));
        foreach (var details in new[] { shelf, history })
        {
            Assert.Equal(new[] { "OL100001M", "OL100004M" }, details.Editions.Select(edition => edition.EditionId));
            Assert.Equal(300, details.Editions[0].PageCount);
            Assert.Equal("https://covers.openlibrary.org/b/id/1234-M.jpg?default=false", details.Editions[0].CoverUrl);
        }
        Assert.Null(shelf.Isbn);
        Assert.Null(history.Isbn);
        Assert.Equal((row.Rating, row.StartDate, row.FinishDate), (history.Rating, history.StartDate, history.FinishDate));
        using (var verify = api.Store.OpenAsyncSession())
        {
            var editions = await verify.Advanced.LoadStartingWithAsync<LibraryEdition>("LibraryEditions/", token: Ct);
            Assert.Equal(2, editions.Count());
            var edition = Assert.Single(editions, edition => edition.EditionId == row.EditionId);
            Assert.Equal(300, edition.PageCount);
            Assert.Contains(editions, edition => edition.EditionId == "OL100004M" && edition.WorkId == ColdWork);
        }
        using var edit = await api.Client.PutAsJsonAsync($"{BooksPath}/{ColdWork}/copy", new { pageCount = 340 }, Ct);
        Assert.True(edit.IsSuccessStatusCode);
        BulkImportRow changed = new() { WorkId = ColdWork, IsOwned = true, State = ReadingState.DidNotFinish, PageCount = 900 };
        Assert.Equal("existing", Assert.Single(await ImportAsync(api.Client, [changed])).Status);
        Assert.Equal(340, (await GetAsync<BookDetails>(api.Client, $"{BooksPath}/{ColdWork}")).PageCount);
        Assert.Equal(336, (await GetAsync<BookDetails>(api.Client, $"{ReadPath}/{ColdWork}")).PageCount);
        Assert.Equal(2, api.Catalog.Requests.Count(uri => uri.AbsolutePath == "/search.json"));
        Assert.Equal(4, api.Catalog.Requests.Count(uri => uri.AbsolutePath.EndsWith("/editions.json", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task FailedResolvedRowRollsBackWorkAndBothEntriesWithoutStoppingLaterRows()
    {
        await using var api = new ApiScenario();
        string? wrongChangeVector;
        using (var seed = api.Store.OpenAsyncSession())
        {
            var other = Work(OtherWork);
            await seed.StoreAsync(Work(CachedWork), LibraryBook.DocumentId(CachedWork), Ct);
            await seed.StoreAsync(other, LibraryBook.DocumentId(OtherWork), Ct);
            await seed.SaveChangesAsync(Ct);
            wrongChangeVector = seed.Advanced.GetChangeVectorFor(other);
        }
        var reject = true;
        var rejected = false;
        api.Store.OnBeforeStore += (_, args) =>
        {
            if (!reject || args.Entity is not ReadingHistoryEntry { WorkId: ColdWork }) return;
            rejected = true;
            args.Session.Defer(new DeleteCommandData(LibraryBook.DocumentId(CachedWork), wrongChangeVector));
        };

        BulkImportRow[] failingRows =
        [
            new() { WorkId = ColdWork, EditionId = "OL100001M", IsOwned = true, State = ReadingState.Read, Rating = 1 },
            new() { WorkId = OtherWork, IsOwned = true, State = ReadingState.ToBeRead, Rating = 4 },
            new() { WorkId = CachedWork, IsOwned = true, State = ReadingState.CurrentlyReading },
        ];
        var results = await ImportAsync(api.Client, failingRows);
        Assert.True(rejected);
        Assert.Equal(["failed", "failed", "libraryAndHistory"], results.Select(result => result.Status));
        Assert.Equal(CachedWork, Assert.Single(await GetAsync<GalleryBook[]>(api.Client, BooksPath)).WorkId);
        Assert.Equal(CachedWork, Assert.Single(await GetAsync<ReadGalleryBook[]>(api.Client, ReadPath)).WorkId);
        using (var verify = api.Store.OpenAsyncSession())
        {
            Assert.Null(await verify.LoadAsync<LibraryBook>(LibraryBook.DocumentId(ColdWork), Ct));
            Assert.Null(await verify.LoadAsync<LibraryEdition>(LibraryEdition.DocumentId("OL100001M"), Ct));
            Assert.NotNull(await verify.LoadAsync<LibraryBook>(LibraryBook.DocumentId(CachedWork), Ct));
        }

        reject = false;
        Assert.Equal("libraryAndHistory", Assert.Single(await ImportAsync(api.Client,
            [new() { WorkId = ColdWork, IsOwned = true, State = ReadingState.DidNotFinish, Rating = 4 }])).Status);
        var retried = await GetAsync<BookDetails>(api.Client, $"{ReadPath}/{ColdWork}");
        Assert.Equal((ReadingState.DidNotFinish, (decimal?)4), (retried.ReadingState, retried.Rating));
    }

    [Fact]
    public async Task ExistingShelfDoesNotPreventAHistoryOnlyImport()
    {
        await using var api = new ApiScenario();
        using (var seed = api.Store.OpenAsyncSession())
        {
            await seed.StoreAsync(Work(CachedWork), LibraryBook.DocumentId(CachedWork), Ct);
            await seed.SaveChangesAsync(Ct);
        }
        using var add = await api.Client.PostAsJsonAsync(BooksPath, new { workId = CachedWork, pageCount = 340 }, Ct);
        Assert.Equal(HttpStatusCode.Created, add.StatusCode);
        var imported = await ImportAsync(api.Client,
            [new() { WorkId = CachedWork, State = ReadingState.Read, IsOwned = false, PageCount = 336 }]);
        Assert.Equal("historyOnly", Assert.Single(imported).Status);
        Assert.Equal(340, Assert.Single(await GetAsync<GalleryBook[]>(api.Client, BooksPath)).PageCount);
        Assert.Equal(336, Assert.Single(await GetAsync<ReadGalleryBook[]>(api.Client, ReadPath)).PageCount);
        Assert.Empty(api.Catalog.Requests);
    }

    [Theory]
    [InlineData("\"isOwned\":true")]
    [InlineData("\"isOwned\":true,\"state\":null")]
    [InlineData("\"isOwned\":true,\"state\":0")]
    [InlineData("\"state\":\"Read\"")]
    public async Task BulkImportRequiresExplicitOwnershipAndStringReadingState(string fields)
    {
        await using var api = new ApiScenario();
        using var json = new StringContent($$"""{"rows":[{"workId":"OL10000W",{{fields}}}]}""", Encoding.UTF8, "application/json");
        using var response = await api.Client.PostAsync(BulkPath, json, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, (await api.Store.Maintenance.SendAsync(new GetStatisticsOperation(), Ct)).CountOfDocuments);
        Assert.Empty(api.Catalog.Requests);
    }

    [Fact]
    public async Task BulkImportSchemaRequiresStateAndOwnershipButNotLookupIdentifiers()
    {
        await using var api = new ApiScenario();
        using var response = await api.Client.GetAsync("/swagger/v1/swagger.json", Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        var schema = json.RootElement.GetProperty("components").GetProperty("schemas").GetProperty("BulkImportRow");
        Assert.Equal(["isOwned", "state"], schema.GetProperty("required").EnumerateArray().Select(property => property.GetString()).Order());
        var properties = schema.GetProperty("properties");
        Assert.Equal("#/components/schemas/ReadingState", properties.GetProperty("state").GetProperty("$ref").GetString());
        foreach (var name in new[] { "startDate", "finishDate" })
        {
            Assert.Equal("date", properties.GetProperty(name).GetProperty("format").GetString());
            Assert.True(properties.GetProperty(name).GetProperty("nullable").GetBoolean());
        }
    }

    private static LibraryBook Work(string id) => new()
    {
        WorkId = id, Title = id, Authors = ["Author"], Subjects = [], Series = [], EditionsImported = true
    };

    private static LibraryEdition Edition(string id, string workId, string[] isbn13, string[] isbn10, int? pages, EditionFormat format) => new()
    {
        EditionId = id, WorkId = workId, Title = id, Isbn10 = isbn10, Isbn13 = isbn13,
        Publishers = [], Format = format, PageCount = pages
    };

    private static async Task<BulkImportResult[]> ImportAsync(HttpClient client, BulkImportRow[] rows)
    {
        using var response = await client.PostAsJsonAsync(BulkPath, new BulkImportRequest { Rows = rows }, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return Assert.IsType<BulkImportResponse>(await response.Content.ReadFromJsonAsync<BulkImportResponse>(Ct)).Results;
    }

    private static async Task<T> GetAsync<T>(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return Assert.IsType<T>(await response.Content.ReadFromJsonAsync<T>(Ct));
    }
}
