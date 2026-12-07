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
    private const string ReadingPath = "/api/reading-history/books";
    private const string BulkPath = "/api/reading-history/bulk-import";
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

        var entry = Assert.Single(await GetGalleryAsync(api.Client, "library"));
        Assert.NotNull(entry.AddedToLibraryAt);
        Assert.Equal((CachedWork, (ReadingState?)ReadingState.Read, (decimal?)3.5m), (entry.WorkId, entry.ReadingState, entry.Rating));
        Assert.Equal(EditionFormat.Audiobook, entry.Format); // The first CSV user's format wins.
        Assert.Null(entry.PageCount); // Conflicting catalog counts are not copied.
        Assert.Null(entry.Isbn); // Lookup ISBNs do not set the personal ISBN.
        Assert.Equal(date, (await GetAsync<BookDetails>(api.Client, $"{ReadingPath}/{CachedWork}")).FinishDate);

        using var other = api.CreateClient("other reader");
        Assert.Empty(await GetGalleryAsync(other, "library"));
        Assert.Equal("libraryAndHistory", Assert.Single(await ImportAsync(other, [rows[1]])).Status);
        var otherEntry = Assert.Single(await GetGalleryAsync(other, "library"));
        Assert.NotNull(otherEntry.AddedToLibraryAt);
        Assert.Equal((ReadingState?)ReadingState.ToBeRead, otherEntry.ReadingState);
        Assert.Equal((ReadingState?)ReadingState.Read, Assert.Single(await GetGalleryAsync(api.Client, "library")).ReadingState);
        using var fallbackReader = api.CreateClient("page fallback reader");
        Assert.Equal("libraryAndHistory", Assert.Single(await ImportAsync(fallbackReader, [rows[3]])).Status);
        Assert.Equal(310, Assert.Single(await GetGalleryAsync(fallbackReader, "library")).PageCount);
        Assert.Null(Assert.Single(await GetGalleryAsync(api.Client, "library")).PageCount);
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
        var entry = Assert.Single(await GetGalleryAsync(api.Client, "library"));
        Assert.True(entry.AddedToLibraryAt is not null);
        Assert.Equal((CachedWork, (ReadingState?)ReadingState.Read, (int?)336, (EditionFormat?)EditionFormat.Print),
            (entry.WorkId, entry.ReadingState, entry.PageCount, entry.Format));
        Assert.Null(entry.Isbn);
        Assert.Empty(api.Catalog.Requests);
    }

    [Fact]
    public async Task ResolvedCatalogRowCommitsAllEditionsAndOneUnifiedEntryAndReimportPreservesEdits()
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
        var details = await GetAsync<BookDetails>(api.Client, $"{ReadingPath}/{ColdWork}");
        Assert.Equal("The Hobbit", details.Work.Title);
        Assert.Equal((row.PageCount, row.Format, row.CoverUrl), (details.PageCount, details.Format, details.CoverUrl));
        Assert.True(details.InLibrary);
        Assert.Equal((ReadingState?)ReadingState.Read, details.ReadingState);
        Assert.Null(details.Isbn);
        Assert.Equal((row.Rating, row.StartDate, row.FinishDate), (details.Rating, details.StartDate, details.FinishDate));
        using (var verify = api.Store.OpenAsyncSession())
        {
            var editions = await verify.Advanced.LoadStartingWithAsync<LibraryEdition>("LibraryEditions/", token: Ct);
            Assert.Equal(2, editions.Count());
            var edition = Assert.Single(editions, edition => edition.EditionId == row.EditionId);
            Assert.Equal(300, edition.PageCount);
            Assert.Contains(editions, edition => edition.EditionId == "OL100004M" && edition.WorkId == ColdWork);
        }
        using var edit = await api.Client.PutAsJsonAsync($"{ReadingPath}/{ColdWork}/copy", new { pageCount = 340 }, Ct);
        Assert.True(edit.IsSuccessStatusCode);
        BulkImportRow changed = new() { WorkId = ColdWork, IsOwned = true, State = ReadingState.DidNotFinish, PageCount = 900 };
        Assert.Equal("existing", Assert.Single(await ImportAsync(api.Client, [changed])).Status);
        Assert.Equal(340, (await GetAsync<BookDetails>(api.Client, $"{ReadingPath}/{ColdWork}")).PageCount);
        Assert.Equal(2, api.Catalog.Requests.Count(uri => uri.AbsolutePath == "/search.json"));
        Assert.Equal(4, api.Catalog.Requests.Count(uri => uri.AbsolutePath.EndsWith("/editions.json", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task FailedResolvedRowRollsBackWorkAndEntryWithoutStoppingLaterRows()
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
        var surviving = await GetGalleryAsync(api.Client, "library");
        Assert.Single(surviving);
        Assert.Equal(CachedWork, surviving[0].WorkId);
        Assert.True(surviving[0].AddedToLibraryAt is not null);
        Assert.Equal((ReadingState?)ReadingState.CurrentlyReading, surviving[0].ReadingState);
        using (var verify = api.Store.OpenAsyncSession())
        {
            Assert.Null(await verify.LoadAsync<LibraryBook>(LibraryBook.DocumentId(ColdWork), Ct));
            Assert.Null(await verify.LoadAsync<LibraryEdition>(LibraryEdition.DocumentId("OL100001M"), Ct));
            Assert.NotNull(await verify.LoadAsync<LibraryBook>(LibraryBook.DocumentId(CachedWork), Ct));
        }

        reject = false;
        Assert.Equal("libraryAndHistory", Assert.Single(await ImportAsync(api.Client,
            [new() { WorkId = ColdWork, IsOwned = true, State = ReadingState.DidNotFinish, Rating = 4 }])).Status);
        var retried = await GetAsync<BookDetails>(api.Client, $"{ReadingPath}/{ColdWork}");
        Assert.Equal(((ReadingState?)ReadingState.DidNotFinish, (decimal?)4), (retried.ReadingState, retried.Rating));
    }

    [Fact]
    public async Task ExistingUnifiedEntryDoesNotPreventAHistoryOnlyImport()
    {
        await using var api = new ApiScenario();
        using (var seed = api.Store.OpenAsyncSession())
        {
            await seed.StoreAsync(Work(CachedWork), LibraryBook.DocumentId(CachedWork), Ct);
            await seed.SaveChangesAsync(Ct);
        }
        using var add = await api.Client.PostAsJsonAsync(ReadingPath, new { workId = CachedWork, inLibrary = true, state = (ReadingState?)null, pageCount = 340 }, Ct);
        Assert.Equal(HttpStatusCode.Created, add.StatusCode);
        var imported = await ImportAsync(api.Client,
            [new() { WorkId = CachedWork, State = ReadingState.Read, IsOwned = false, PageCount = 336 }]);
        Assert.Equal("historyOnly", Assert.Single(imported).Status);
        var entry = Assert.Single(await GetGalleryAsync(api.Client, "library"));
        Assert.NotNull(entry.AddedToLibraryAt);
        Assert.Equal((ReadingState?)ReadingState.Read, entry.ReadingState);
        Assert.Equal(340, entry.PageCount); // Adding history never replaces an existing shared copy.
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

    private static async Task<T> GetAsync<T>(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return Assert.IsType<T>(await response.Content.ReadFromJsonAsync<T>(Ct));
    }

    private static async Task<BookGalleryEntry[]> GetGalleryAsync(HttpClient client, string view)
    {
        using var response = await client.GetAsync($"{ReadingPath}?view={view}", Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = Assert.IsType<BookGalleryPage>(await response.Content.ReadFromJsonAsync<BookGalleryPage>(Ct));
        return page.Items.ToArray();
    }

    private static async Task<BulkImportResult[]> ImportAsync(HttpClient client, BulkImportRow[] rows)
    {
        using var response = await client.PostAsJsonAsync(BulkPath, new BulkImportRequest { Rows = rows }, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return Assert.IsType<BulkImportResponse>(await response.Content.ReadFromJsonAsync<BulkImportResponse>(Ct)).Results;
    }
}
