using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Raven.Client.Documents.Operations;
using Xunit;

namespace MyLittleLibrary.IntegrationTests;

public sealed class LibraryFlowTests
{
    private const string BooksPath = "/api/library/books";
    private const string BookDetailsPath = "/api/books";
    private const string ReadingHistoryPath = "/api/reading-history/books";
    private const string WorkId = "OL10000W";
    private const string EditionsPath = $"/api/catalog/works/{WorkId}/editions";
    private const string EditionId = "OL100001M";
    private const string IllustratedId = "OL100002M";
    private const string PaperbackId = "OL100003M";
    private const string Isbn = "9780547928227";
    private const string Title = "The Hobbit";
    private const string Author = "J. R. R. Tolkien";
    private const string CatalogCoverUrl = "https://covers.openlibrary.org/b/id/1234-M.jpg?default=false";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FirstAddFromASearchMatchImportsBothPagesAndThenReusesAnUnsearchedSibling()
    {
        await using var api = new ApiScenario(Title, $"isbn:{Isbn}");
        api.Catalog.EditionPages = [[EditionId, IllustratedId], [PaperbackId]];
        var titleSearch = Assert.Single(await SearchAsync(api.Client, Title));
        Assert.All(titleSearch.Editions, e => Assert.Null(e.PageCount));
        Assert.Single(api.Catalog.Requests);

        var search = Assert.Single(await SearchAsync(api.Client, "978-0-547-92822-7"));
        Assert.Equal(WorkId, search.WorkId);
        Assert.Equal(Title, search.Title);
        Assert.Equal(Author, Assert.Single(search.Authors));
        Assert.Equal(1937, search.FirstPublicationYear);
        Assert.Equal([EditionId, IllustratedId], search.Editions.Select(e => e.EditionId));
        Assert.Equal([EditionFormat.Audiobook, EditionFormat.Ebook], search.Editions.Select(e => e.Format));
        Assert.Equal(Isbn, Assert.Single(search.Editions[0].Isbn13));
        Assert.All(search.Editions, e => Assert.Null(e.PageCount));
        Assert.All(search.Editions, e => Assert.False(e.AlreadyAdded));
        Assert.Equal(["/search.json", "/search.json"], api.Catalog.Requests.Select(uri => uri.AbsolutePath));
        Assert.Equal(0, await DocumentCountAsync(api));

        // This is the second nested match, not a browsed edition.
        var added = await AddAsync(api.Client, IllustratedId);
        var saved = Assert.Single(await ShelfAsync(api.Client));
        Assert.Equal(IllustratedId, saved.EditionId);
        Assert.Equal(EditionFormat.Ebook, saved.Format);
        Assert.Equal(EditionFormat.Ebook, added.Format);
        Assert.Null(saved.CoverUrl);
        Assert.Equal(Author, Assert.Single(added.Authors));
        AssertImportRequests(api.Catalog.Requests.Skip(2));
        Assert.Equal(5, await DocumentCountAsync(api));
        using (var session = api.Store.OpenAsyncSession())
        {
            var work = Assert.IsType<LibraryBook>(await session.LoadAsync<LibraryBook>($"LibraryBooks/{WorkId}", Ct));
            Assert.Equal(Title, work.Title);
            Assert.Equal(1937, work.FirstPublicationYear);
            Assert.Equal(Author, Assert.Single(work.Authors));
            Assert.Equal(["Adventure", "Fantasy"], work.Subjects.Order(StringComparer.Ordinal));
            Assert.Null(work.Genres);
            Assert.Equal("Middle-earth", Assert.Single(work.Series));
            Assert.Equal("A description of the work.", work.Description);
            var editions = await session.Advanced.LoadStartingWithAsync<LibraryEdition>("LibraryEditions/", token: Ct);
            Assert.Equal([EditionId, IllustratedId, PaperbackId], editions.Select(e => e.EditionId).Order(StringComparer.Ordinal));
            Assert.All(editions, e => Assert.Equal(WorkId, e.WorkId));
            var original = Assert.Single(editions, e => e.EditionId == EditionId);
            Assert.Equal(EditionFormat.Audiobook, original.Format);
            Assert.Equal("054792822X", Assert.Single(original.Isbn10));
            Assert.Equal(Isbn, Assert.Single(original.Isbn13));
            Assert.Equal("2012", original.PublicationDate);
            Assert.Equal(300, original.PageCount);
            Assert.Equal("A description of this edition.", original.Description);
            var illustrated = Assert.Single(editions, e => e.EditionId == IllustratedId);
            Assert.Equal(EditionFormat.Ebook, illustrated.Format);
            Assert.Equal("May 2015", illustrated.PublicationDate);
            Assert.Equal(352, illustrated.PageCount);
            Assert.Equal("An illustrated description.", illustrated.Description);
            var sparse = Assert.Single(editions, e => e.EditionId == PaperbackId);
            Assert.Equal(EditionFormat.Print, sparse.Format);
            Assert.Empty(sparse.Isbn10);
            Assert.Empty(sparse.Isbn13);
            Assert.Null(sparse.CoverUrl);
            Assert.Null(sparse.PublicationDate);
            Assert.Null(sparse.PageCount);
            Assert.Null(sparse.Description);
        }

        // The sibling was never returned to the browser.
        await AddAsync(api.Client, PaperbackId);
        Assert.Equal([IllustratedId, PaperbackId], (await ShelfAsync(api.Client)).Select(e => e.EditionId).Order(StringComparer.Ordinal));
        using var mismatch = await PostAsync(api.Client, PaperbackId, workId: "OL999W");
        Assert.Equal(HttpStatusCode.NotFound, mismatch.StatusCode);
        Assert.Equal(6, await DocumentCountAsync(api));
        Assert.Equal(5, ImportAndSearchRequests(api).Count());
    }

    [Fact]
    public async Task BrowseRequestsOnePageAtATimeWithoutAPriorSearch()
    {
        await using var api = new ApiScenario();
        api.Catalog.EditionPages = [[EditionId, "OL100004M"], [PaperbackId, "OL100005M"], [IllustratedId]];

        using var firstResponse = await api.Client.GetAsync(EditionsPath, Ct);
        var firstJson = await ReadAsync<JsonElement>(firstResponse, HttpStatusCode.OK);
        var first = Assert.IsType<CatalogEditionPage>(firstJson.Deserialize<CatalogEditionPage>(JsonSerializerOptions.Web));
        Assert.Equal(JsonValueKind.Null, firstJson.GetProperty("editions")[0].GetProperty("readingState").ValueKind);
        Assert.Equal("Audiobook", firstJson.GetProperty("editions")[0].GetProperty("format").GetString());
        Assert.Equal(EditionId, Assert.Single(first.Editions).EditionId);
        Assert.Equal(300, first.Editions[0].PageCount);
        Assert.False(first.Editions[0].AlreadyAdded);
        Assert.Equal(2, first.NextOffset);
        Assert.Equal("?limit=25&offset=0", api.Catalog.Requests.Last().Query);
        Assert.Single(api.Catalog.Requests);
        using var secondResponse = await api.Client.GetAsync($"{EditionsPath}?offset={first.NextOffset}", Ct);
        var second = await ReadAsync<CatalogEditionPage>(secondResponse, HttpStatusCode.OK);
        Assert.Empty(second.Editions);
        Assert.Equal(4, second.NextOffset);
        Assert.Equal("?limit=25&offset=2", api.Catalog.Requests.Last().Query);
        using var thirdResponse = await api.Client.GetAsync($"{EditionsPath}?offset={second.NextOffset}", Ct);
        var third = await ReadAsync<CatalogEditionPage>(thirdResponse, HttpStatusCode.OK);
        Assert.Equal(IllustratedId, Assert.Single(third.Editions).EditionId);
        Assert.Equal(EditionFormat.Ebook, third.Editions[0].Format);
        Assert.Equal(352, third.Editions[0].PageCount);
        Assert.Null(third.NextOffset);
        Assert.Equal("?limit=25&offset=4", api.Catalog.Requests.Last().Query);
        Assert.Equal(3, api.Catalog.Requests.Count);
        Assert.Equal(0, await DocumentCountAsync(api));

        await AddAsync(api.Client, EditionId);
        Assert.Collection(ImportAndSearchRequests(api).Skip(3),
            uri => Assert.Equal("/search.json", uri.AbsolutePath),
            uri => Assert.Equal("/works/OL10000W/editions.json?limit=100&offset=0", uri.PathAndQuery),
            uri => Assert.Equal("/works/OL10000W/editions.json?limit=100&offset=2", uri.PathAndQuery),
            uri => Assert.Equal("/works/OL10000W/editions.json?limit=100&offset=4", uri.PathAndQuery));
        Assert.Equal(EditionId, Assert.Single(await ShelfAsync(api.Client)).EditionId);
        using (var session = api.Store.OpenAsyncSession())
        {
            var imported = await session.Advanced.LoadStartingWithAsync<LibraryEdition>("LibraryEditions/", token: Ct);
            Assert.Equal(5, imported.Count());
            Assert.Contains(imported, e => e.EditionId == PaperbackId);
            Assert.Contains(imported, e => e.EditionId == "OL100004M");
        }
        using var addedResponse = await api.Client.GetAsync(EditionsPath, Ct);
        var addedPage = await ReadAsync<CatalogEditionPage>(addedResponse, HttpStatusCode.OK);
        Assert.True(Assert.Single(addedPage.Editions).AlreadyAdded);
        using var other = api.CreateClient("another-reader");
        using var otherResponse = await other.GetAsync(EditionsPath, Ct);
        var otherPage = await ReadAsync<CatalogEditionPage>(otherResponse, HttpStatusCode.OK);
        Assert.False(Assert.Single(otherPage.Editions).AlreadyAdded);
    }

    [Fact]
    public async Task SavedEditionFormatIsSerializedInDetailsAndBothGalleries()
    {
        await using var api = new ApiScenario();
        using var marked = await MarkReadAsync(api.Client, EditionId);
        Assert.Equal(HttpStatusCode.NoContent, marked.StatusCode);
        using var added = await PostAsync(api.Client, EditionId);
        Assert.Equal("Audiobook", (await ReadAsync<JsonElement>(added, HttpStatusCode.Created)).GetProperty("format").GetString());

        using var details = await api.Client.GetAsync(DetailsPath(EditionId), Ct);
        Assert.Equal("Audiobook", (await ReadAsync<JsonElement>(details, HttpStatusCode.OK)).GetProperty("edition").GetProperty("format").GetString());

        foreach (var path in new[] { BooksPath, ReadingHistoryPath })
        {
            using var gallery = await api.Client.GetAsync(path, Ct);
            var book = Assert.Single((await ReadAsync<JsonElement>(gallery, HttpStatusCode.OK)).EnumerateArray());
            Assert.Equal("Audiobook", book.GetProperty("format").GetString());
        }
    }

    [Fact]
    public async Task MissingWorksReturnNotFoundAndInvalidRequestsDoNotReachTheProvider()
    {
        await using var api = new ApiScenario();
        using var invalidWork = await PostAsync(api.Client, EditionId, workId: "invalid");
        Assert.Equal(HttpStatusCode.BadRequest, invalidWork.StatusCode);
        using var missingEdition = await api.Client.PostAsJsonAsync(BooksPath, new { workId = WorkId }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, missingEdition.StatusCode);
        using var nullEdition = await api.Client.PostAsJsonAsync(BooksPath, new { workId = WorkId, editionId = (string?)null }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, nullEdition.StatusCode);
        using var invalidOffset = await api.Client.GetAsync($"{EditionsPath}?offset=-1", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalidOffset.StatusCode);
        Assert.Empty(api.Catalog.Requests);
        using var missingWork = await PostAsync(api.Client, EditionId, workId: "OL999W");
        Assert.Equal(HttpStatusCode.NotFound, missingWork.StatusCode);
        Assert.Equal("/search.json", Assert.Single(api.Catalog.Requests).AbsolutePath);
        using var missingEditions = await api.Client.GetAsync("/api/catalog/works/OL999W/editions", Ct);
        Assert.Equal(HttpStatusCode.NotFound, missingEditions.StatusCode);
        Assert.Equal(2, api.Catalog.Requests.Count);
        Assert.Equal(0, await DocumentCountAsync(api));
    }

    [Fact]
    public async Task FailedEditionPageLeavesNoWritesAndCanBeRetried()
    {
        await using var api = new ApiScenario();
        api.Catalog.EditionPages = [[EditionId, IllustratedId], [PaperbackId]];
        api.Catalog.FailEditionOffset = 2;
        using var failed = await PostAsync(api.Client, EditionId);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.Equal("?limit=100&offset=2", api.Catalog.Requests.Last().Query);
        Assert.Equal(0, await DocumentCountAsync(api));
        Assert.Empty(await ShelfAsync(api.Client));

        api.Catalog.FailEditionOffset = null;
        var added = await AddAsync(api.Client, EditionId);
        AssertImportRequests(api.Catalog.Requests.Skip(3));
        Assert.Equal(5, await DocumentCountAsync(api));
        Assert.Equal(CatalogCoverUrl, added.CoverUrl);
        Assert.Equal(CatalogCoverUrl, Assert.Single(await ShelfAsync(api.Client)).CoverUrl);
    }


    [Fact]
    public async Task SuccessfulEditionListThatOmitsTheSelectedMatchLeavesNoWrites()
    {
        await using var api = new ApiScenario(Title);
        api.Catalog.EditionPages = [[IllustratedId]];
        await SearchAsync(api.Client, Title);
        using var rejected = await PostAsync(api.Client, EditionId);
        Assert.Equal(HttpStatusCode.NotFound, rejected.StatusCode);
        Assert.Equal(0, await DocumentCountAsync(api));
        Assert.Equal(3, api.Catalog.Requests.Count);
    }

    [Fact]
    public async Task ConcurrentAddsByTheSameOwnerReturnOneEntry()
    {
        await using var api = new ApiScenario(Title);
        await SearchAsync(api.Client, Title);
        var responses = await Task.WhenAll(PostAsync(api.Client, EditionId), PostAsync(api.Client, EditionId));
        using var first = responses[0];
        using var second = responses[1];
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Created], responses.Select(r => r.StatusCode).Order());
        var created = await ReadAsync<GalleryBook>(Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Created), HttpStatusCode.Created);
        var repeated = await ReadAsync<GalleryBook>(Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK), HttpStatusCode.OK);
        Assert.Equal(created.EditionId, repeated.EditionId);
        Assert.Equal(created.AddedAt, repeated.AddedAt);
        Assert.Equal(4, await DocumentCountAsync(api));
        Assert.Equal(EditionId, Assert.Single(await ShelfAsync(api.Client)).EditionId);
    }

    [Fact]
    public async Task OwnersShareImportedMetadataButNotShelfState()
    {
        await using var api = new ApiScenario(Title, Title, Title);
        using var other = api.CreateClient("reader"); // Differs from the first owner's claim only by case.
        await SearchAsync(api.Client, Title);
        await AddAsync(api.Client, EditionId);
        await AddAsync(other, EditionId);
        await AddAsync(api.Client, IllustratedId);
        Assert.Equal(6, await DocumentCountAsync(api));
        Assert.All(Assert.Single(await SearchAsync(api.Client, Title)).Editions, e => Assert.True(e.AlreadyAdded));
        Assert.All(Assert.Single(await SearchAsync(other, Title)).Editions, e => Assert.Equal(e.EditionId == EditionId, e.AlreadyAdded));
        Assert.Equal(EditionId, Assert.Single(await ShelfAsync(other)).EditionId);
    }

    [Fact]
    public async Task CatalogOutageDoesNotPreventReadingShelfOrRepeatingAnAdd()
    {
        await using var api = new ApiScenario(Title, Title);
        await SearchAsync(api.Client, Title);
        var added = await AddAsync(api.Client, EditionId);
        api.Catalog.FailSearches = true;
        using var unavailable = await api.Client.GetAsync(SearchPath(Title), Ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
        var calls = ImportAndSearchRequests(api).Count();
        var saved = Assert.Single(await ShelfAsync(api.Client));
        Assert.Equal(added.AddedAt, saved.AddedAt);
        using var repeated = await PostAsync(api.Client, EditionId);
        var duplicate = await ReadAsync<GalleryBook>(repeated, HttpStatusCode.OK);
        Assert.Equal(added.AddedAt, duplicate.AddedAt);
        Assert.Equal(calls, ImportAndSearchRequests(api).Count());
    }

    [Fact]
    public async Task LegacyCoverRouteAndMultipartAddsAreNotSupported()
    {
        await using var api = new ApiScenario();
        using var form = new MultipartFormDataContent { { new StringContent(WorkId), "workId" }, { new StringContent(EditionId), "editionId" } };
        using var add = await api.Client.PostAsync(BooksPath, form, Ct);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, add.StatusCode);
        using var cover = await api.Client.GetAsync($"{BooksPath}/{EditionId}/cover", Ct);
        Assert.Equal(HttpStatusCode.NotFound, cover.StatusCode);
        Assert.Empty(api.Catalog.Requests);
        Assert.Equal(0, await DocumentCountAsync(api));
    }

    [Fact]
    public async Task MarkingAnUnshelvedEditionImportsTheWholeWorkAndKeepsReadStatePrivate()
    {
        await using var api = new ApiScenario(Title, Title);
        api.Catalog.EditionPages = [[EditionId, IllustratedId], [PaperbackId]];
        Assert.Empty(await ReadBooksAsync(api.Client));
        using var marked = await MarkReadAsync(api.Client, EditionId, 3.5m);
        Assert.Equal(HttpStatusCode.NoContent, marked.StatusCode);
        AssertImportRequests(api.Catalog.Requests);
        Assert.Equal(5, await DocumentCountAsync(api));
        Assert.Empty(await ShelfAsync(api.Client));
        using (var session = api.Store.OpenAsyncSession())
        {
            var work = Assert.IsType<LibraryBook>(await session.LoadAsync<LibraryBook>(LibraryBook.DocumentId(WorkId), Ct));
            Assert.Equal(Title, work.Title);
            var editions = await session.Advanced.LoadStartingWithAsync<LibraryEdition>("LibraryEditions/", token: Ct);
            Assert.Equal([EditionId, IllustratedId, PaperbackId], editions.Select(e => e.EditionId).Order(StringComparer.Ordinal));
            Assert.All(editions, edition => Assert.Equal(WorkId, edition.WorkId));
            var entry = Assert.Single(await session.Advanced.LoadStartingWithAsync<ReadingHistoryEntry>("ReadingHistoryEntries/", token: Ct));
            Assert.Equal((WorkId, EditionId, ReadingState.Read, (decimal?)3.5m),
                (entry.WorkId, entry.EditionId, entry.State, entry.Rating));
        }

        var ownerResults = Assert.Single(await SearchAsync(api.Client, Title)).Editions;
        Assert.All(ownerResults, e =>
        {
            Assert.Equal(e.EditionId == EditionId ? ReadingState.Read : null, e.ReadingState);
            Assert.False(e.AlreadyAdded);
        });
        using var other = api.CreateClient("reader");
        Assert.All(Assert.Single(await SearchAsync(other, Title)).Editions, e => Assert.Null(e.ReadingState));
        Assert.Empty(await ReadBooksAsync(other));
        var book = Assert.Single(await ReadBooksAsync(api.Client));
        Assert.Equal((EditionId, Title, CatalogCoverUrl, ReadingState.Read, (decimal?)3.5m),
            (book.EditionId, book.Title, book.CoverUrl, book.State, book.Rating));
        Assert.Equal("J. R. R. Tolkien", Assert.Single(book.Authors));

        var calls = ImportAndSearchRequests(api).Count();
        using var repeated = await MarkReadAsync(api.Client, EditionId, 5);
        Assert.Equal(HttpStatusCode.NoContent, repeated.StatusCode);
        Assert.Equal(5, await DocumentCountAsync(api));
        await AddAsync(api.Client, EditionId);
        await AddAsync(api.Client, IllustratedId);
        using var alreadyShelved = await MarkReadAsync(api.Client, IllustratedId, 1);
        Assert.Equal(HttpStatusCode.NoContent, alreadyShelved.StatusCode);
        Assert.Equal(calls, ImportAndSearchRequests(api).Count());
        Assert.Equal(8, await DocumentCountAsync(api));
        Assert.Collection(await ReadBooksAsync(api.Client),
            first => Assert.Equal((EditionId, ReadingState.Read, (decimal?)3.5m), (first.EditionId, first.State, first.Rating)),
            second => Assert.Equal((IllustratedId, ReadingState.Read, (decimal?)1), (second.EditionId, second.State, second.Rating)));

        using var browsed = await api.Client.GetAsync(EditionsPath, Ct);
        Assert.Collection((await ReadAsync<CatalogEditionPage>(browsed, HttpStatusCode.OK)).Editions,
            e =>
            {
                Assert.Equal(ReadingState.Read, e.ReadingState);
                Assert.True(e.AlreadyAdded);
            },
            e =>
            {
                Assert.Equal(ReadingState.Read, e.ReadingState);
                Assert.True(e.AlreadyAdded);
            });
        using var otherBrowsed = await other.GetAsync(EditionsPath, Ct);
        var otherEditions = (await ReadAsync<CatalogEditionPage>(otherBrowsed, HttpStatusCode.OK)).Editions;
        Assert.Equal([EditionId, IllustratedId], otherEditions.Select(e => e.EditionId));
        Assert.All(otherEditions, e =>
        {
            Assert.Null(e.ReadingState);
            Assert.False(e.AlreadyAdded);
        });
    }

    [Fact]
    public async Task ReadingHistorySupportsAllStatesAndReturnsStateAcrossResponses()
    {
        const string readId = "OL100006M";
        const string didNotFinishId = "OL100007M";
        await using var api = new ApiScenario();
        api.Catalog.EditionPages = [[EditionId, IllustratedId, readId, didNotFinishId]];
        var startDate = new DateOnly(2026, 1, 10);
        var finishDate = new DateOnly(2026, 1, 20);

        using var toBeReadResponse = await MarkStateAsync(api.Client, EditionId, ReadingState.ToBeRead);
        using var currentlyReadingResponse = await MarkStateAsync(api.Client, IllustratedId, ReadingState.CurrentlyReading, startDate: startDate);
        using var readResponse = await MarkStateAsync(api.Client, readId, ReadingState.Read, 4.5m, "Finished it", startDate, finishDate);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        using var didNotFinishResponse = await MarkStateAsync(api.Client, didNotFinishId, ReadingState.DidNotFinish, 2m, "Not for me", startDate);
        Assert.All(new[] { toBeReadResponse, currentlyReadingResponse, readResponse, didNotFinishResponse },
            response => Assert.Equal(HttpStatusCode.NoContent, response.StatusCode));

        using (var session = api.Store.OpenAsyncSession())
        {
            var entries = (await session.Advanced.LoadStartingWithAsync<ReadingHistoryEntry>("ReadingHistoryEntries/", token: Ct))
                .OrderBy(entry => entry.EditionId, StringComparer.Ordinal).ToArray();
            Assert.Equal([EditionId, IllustratedId, readId, didNotFinishId], entries.Select(entry => entry.EditionId));
            Assert.Equal(
                [ReadingState.ToBeRead, ReadingState.CurrentlyReading, ReadingState.Read, ReadingState.DidNotFinish],
                entries.Select(entry => entry.State));
            Assert.Null(entries[0].Rating);
            Assert.Null(entries[0].ReviewComment);
            Assert.Null(entries[0].StartDate);
            Assert.Null(entries[0].FinishDate);
            Assert.Equal(((DateOnly?)startDate, (DateOnly?)null), (entries[1].StartDate, entries[1].FinishDate));
            Assert.Equal(((decimal?)4.5m, (string?)"Finished it", (DateOnly?)startDate, (DateOnly?)finishDate),
                (entries[2].Rating, entries[2].ReviewComment, entries[2].StartDate, entries[2].FinishDate));
            Assert.Equal(((decimal?)2m, (string?)"Not for me", (DateOnly?)startDate, (DateOnly?)today),
                (entries[3].Rating, entries[3].ReviewComment, entries[3].StartDate, entries[3].FinishDate));
        }

        using (var rawGallery = await api.Client.GetAsync(ReadingHistoryPath, Ct))
        {
            var json = await rawGallery.Content.ReadAsStringAsync(Ct);
            Assert.Contains("\"state\":\"ToBeRead\"", json, StringComparison.Ordinal);
            Assert.Contains("\"state\":\"CurrentlyReading\"", json, StringComparison.Ordinal);
            Assert.Contains("\"state\":\"Read\"", json, StringComparison.Ordinal);
            Assert.Contains("\"state\":\"DidNotFinish\"", json, StringComparison.Ordinal);
            Assert.DoesNotContain("isRead", json, StringComparison.OrdinalIgnoreCase);
        }
        var gallery = await ReadBooksAsync(api.Client);
        Assert.Equal(
            new Dictionary<string, ReadingState>
            {
                [EditionId] = ReadingState.ToBeRead,
                [IllustratedId] = ReadingState.CurrentlyReading,
                [readId] = ReadingState.Read,
                [didNotFinishId] = ReadingState.DidNotFinish
            },
            gallery.OrderBy(book => book.EditionId, StringComparer.Ordinal).ToDictionary(book => book.EditionId, book => book.State));

        Assert.Equal((ReadingState?)ReadingState.ToBeRead, (await DetailsAsync(api.Client, EditionId)).ReadingState);
        Assert.Equal((ReadingState?)ReadingState.CurrentlyReading, (await DetailsAsync(api.Client, IllustratedId)).ReadingState);
        Assert.Equal(ReadingState.Read, (await DetailsAsync(api.Client, readId)).ReadingState);
        Assert.Equal(ReadingState.DidNotFinish, (await DetailsAsync(api.Client, didNotFinishId)).ReadingState);

        using var rawCatalog = await api.Client.GetAsync(EditionsPath, Ct);
        var catalogJson = await rawCatalog.Content.ReadAsStringAsync(Ct);
        Assert.Contains("\"readingState\":\"ToBeRead\"", catalogJson, StringComparison.Ordinal);
        Assert.Contains("\"readingState\":\"CurrentlyReading\"", catalogJson, StringComparison.Ordinal);
        Assert.Contains("\"readingState\":\"Read\"", catalogJson, StringComparison.Ordinal);
        Assert.Contains("\"readingState\":\"DidNotFinish\"", catalogJson, StringComparison.Ordinal);
        Assert.DoesNotContain("alreadyRead", catalogJson, StringComparison.OrdinalIgnoreCase);
        var catalog = await ReadAsync<CatalogEditionPage>(rawCatalog, HttpStatusCode.OK);
        Assert.Equal(
            new Dictionary<string, ReadingState?>
            {
                [EditionId] = ReadingState.ToBeRead,
                [IllustratedId] = ReadingState.CurrentlyReading,
                [readId] = ReadingState.Read,
                [didNotFinishId] = ReadingState.DidNotFinish
            },
            catalog.Editions.OrderBy(edition => edition.EditionId, StringComparer.Ordinal).ToDictionary(edition => edition.EditionId, edition => edition.ReadingState));
    }

    [Fact]
    public async Task ReadingHistoryRejectsMissingInvalidAndStateIncompatibleMetadata()
    {
        await using var api = new ApiScenario();
        var startDate = new DateOnly(2026, 1, 10);
        var finishDate = new DateOnly(2026, 1, 20);

        using var missingState = await api.Client.PostAsJsonAsync(ReadingHistoryPath,
            new { workId = WorkId, editionId = EditionId }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, missingState.StatusCode);
        using var invalidState = await api.Client.PostAsJsonAsync(ReadingHistoryPath,
            new { workId = WorkId, editionId = EditionId, state = "Finished" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalidState.StatusCode);
        using var integerState = await api.Client.PostAsJsonAsync(ReadingHistoryPath,
            new { workId = WorkId, editionId = EditionId, state = 1 }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, integerState.StatusCode);
        Assert.Empty(api.Catalog.Requests);

        using var toBeReadRating = await MarkStateAsync(api.Client, EditionId, ReadingState.ToBeRead, 4m);
        using var toBeReadReview = await MarkStateAsync(api.Client, EditionId, ReadingState.ToBeRead, reviewComment: "review");
        using var toBeReadStart = await MarkStateAsync(api.Client, EditionId, ReadingState.ToBeRead, startDate: startDate);
        using var currentlyRating = await MarkStateAsync(api.Client, EditionId, ReadingState.CurrentlyReading, 4m);
        using var currentlyReview = await MarkStateAsync(api.Client, EditionId, ReadingState.CurrentlyReading, reviewComment: "review");
        using var currentlyEnd = await MarkStateAsync(api.Client, EditionId, ReadingState.CurrentlyReading, finishDate: finishDate);
        Assert.All(new[] { toBeReadRating, toBeReadReview, toBeReadStart, currentlyRating, currentlyReview, currentlyEnd },
            response => Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode));
        Assert.Equal(0, await DocumentCountAsync(api));

        using var toBeRead = await MarkStateAsync(api.Client, EditionId, ReadingState.ToBeRead);
        using var currentlyReading = await MarkStateAsync(api.Client, IllustratedId, ReadingState.CurrentlyReading, startDate: startDate);
        Assert.Equal(HttpStatusCode.NoContent, toBeRead.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, currentlyReading.StatusCode);

        using var toBeReadReviewUpdate = await UpdateReviewAsync(api.Client, EditionId, null, "not allowed");
        using var currentlyReviewUpdate = await UpdateReviewAsync(api.Client, IllustratedId, null, "not allowed");
        Assert.Equal(HttpStatusCode.BadRequest, toBeReadReviewUpdate.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, currentlyReviewUpdate.StatusCode);
    }

    [Fact]
    public async Task ReadingStateUpdatePersistsTransitionsWithoutChangingLibraryMembership()
    {
        await using var api = new ApiScenario();
        using var other = api.CreateClient("another-reader");
        await AddAsync(api.Client, EditionId);
        var path = $"{ReadingHistoryPath}/{EditionId}";
        var startDate = new DateOnly(2026, 1, 10);
        var finishDate = new DateOnly(2026, 1, 20);
        using var marked = await MarkStateAsync(api.Client, EditionId, ReadingState.ToBeRead);
        Assert.Equal(HttpStatusCode.NoContent, marked.StatusCode);
        var catalogCalls = ImportAndSearchRequests(api).Count();

        using var notOwned = await other.PutAsJsonAsync(path, new { state = ReadingState.Read }, Ct);
        Assert.Equal(HttpStatusCode.NotFound, notOwned.StatusCode);
        Assert.Empty(await ReadBooksAsync(other));

        using var started = await api.Client.PutAsJsonAsync(path, new { state = ReadingState.CurrentlyReading, startDate }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, started.StatusCode);
        var details = await DetailsAsync(api.Client, EditionId);
        Assert.Equal(ReadingState.CurrentlyReading, details.ReadingState);
        Assert.Equal(startDate, details.StartDate);
        Assert.Null(details.FinishDate);

        using var finished = await api.Client.PutAsJsonAsync(path,
            new { state = ReadingState.Read, startDate, finishDate, rating = 4.5m, reviewComment = "  Finished it  " }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, finished.StatusCode);
        var galleryBook = Assert.Single(await ReadBooksAsync(api.Client));
        Assert.Equal((ReadingState.Read, (decimal?)4.5m), (galleryBook.State, galleryBook.Rating));
        var saved = await DetailsAsync(api.Client, EditionId);
        Assert.Equal("Finished it", saved.ReviewComment);
        Assert.Equal(finishDate, saved.FinishDate);

        foreach (var invalid in new object[] { new { rating = 3 }, new { state = 1 }, new { state = "Finished" },
            new { state = ReadingState.CurrentlyReading, rating = 3 }, new { state = ReadingState.ToBeRead, startDate },
            new { state = ReadingState.DidNotFinish, startDate = finishDate, finishDate = startDate } })
        {
            using var rejected = await api.Client.PutAsJsonAsync(path, invalid, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        }
        details = await DetailsAsync(api.Client, EditionId);
        Assert.Equal((saved.ReadingState, saved.Rating, saved.ReviewComment, saved.StartDate, saved.FinishDate),
            (details.ReadingState, details.Rating, details.ReviewComment, details.StartDate, details.FinishDate));

        using var setAside = await api.Client.PutAsJsonAsync(path, new { state = ReadingState.DidNotFinish, startDate }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, setAside.StatusCode);
        Assert.Null((await DetailsAsync(api.Client, EditionId)).FinishDate);
        using var reset = await api.Client.PutAsJsonAsync(path, new { state = ReadingState.ToBeRead }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, reset.StatusCode);
        details = await DetailsAsync(api.Client, EditionId);
        Assert.Equal(ReadingState.ToBeRead, details.ReadingState);
        Assert.True(details.InLibrary);
        Assert.Null(details.StartDate);
        Assert.Null(details.FinishDate);
        Assert.Null(details.Rating);
        Assert.Null(details.ReviewComment);
        Assert.Equal(ReadingState.ToBeRead, Assert.Single(await ReadBooksAsync(api.Client)).State);
        Assert.Equal(catalogCalls, ImportAndSearchRequests(api).Count());
    }

    [Fact]
    public async Task MarkAsReadRejectsInvalidSelectionsAndLeavesNoWritesOnProviderFailure()
    {
        await using var api = new ApiScenario();
        using var longReview = await MarkReadAsync(api.Client, EditionId, reviewComment: new string('x', 2001));
        Assert.Equal(HttpStatusCode.BadRequest, longReview.StatusCode);
        foreach (var rating in new[] { 0.5m, 3.25m, 5.5m })
        {
            using var invalidRating = await MarkReadAsync(api.Client, EditionId, rating);
            Assert.Equal(HttpStatusCode.BadRequest, invalidRating.StatusCode);
        }
        using var invalid = await MarkReadAsync(api.Client, "invalid");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Empty(api.Catalog.Requests);
        Assert.Equal(0, await DocumentCountAsync(api));
        using var mismatch = await MarkReadAsync(api.Client, PaperbackId);
        Assert.Equal(HttpStatusCode.NotFound, mismatch.StatusCode);
        Assert.Equal(0, await DocumentCountAsync(api));

        api.Catalog.EditionPages = [[EditionId, IllustratedId], [PaperbackId]];
        api.Catalog.FailEditionOffset = 2;
        using var failed = await MarkReadAsync(api.Client, EditionId);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.Collection(api.Catalog.Requests.Skip(2),
            uri => Assert.Equal("/search.json", uri.AbsolutePath),
            uri => Assert.Equal("/works/OL10000W/editions.json?limit=100&offset=0", uri.PathAndQuery),
            uri => Assert.Equal("/works/OL10000W/editions.json?limit=100&offset=2", uri.PathAndQuery));
        Assert.Equal(0, await DocumentCountAsync(api));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MarkAsReadAcceptsOmittedOrNullRatingAndCanBeRatedLater(bool includeRating)
    {
        await using var api = new ApiScenario(useLocalIdentity: true);
        await AddAsync(api.Client, EditionId);
        var finishDate = new DateOnly(2026, 1, 20);
        using var marked = includeRating
            ? await api.Client.PostAsJsonAsync(ReadingHistoryPath, new { workId = WorkId, editionId = EditionId, state = ReadingState.Read, rating = (decimal?)null, finishDate }, Ct)
            : await api.Client.PostAsJsonAsync(ReadingHistoryPath, new { workId = WorkId, editionId = EditionId, state = ReadingState.Read, finishDate }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, marked.StatusCode);

        using (var session = api.Store.OpenAsyncSession())
        {
            var shelf = Assert.Single(await session.Advanced.LoadStartingWithAsync<LibraryEntry>("LibraryEntries/", token: Ct));
            var entry = await session.LoadAsync<ReadingHistoryEntry>(ReadingHistoryEntry.DocumentId(shelf.OwnerKey, EditionId), Ct);
            Assert.NotNull(entry);
            Assert.Null(entry.Rating);
            Assert.Equal(finishDate, entry.FinishDate);
        }
        var book = Assert.Single(await ReadBooksAsync(api.Client));
        Assert.Equal(EditionId, book.EditionId);
        Assert.Null(book.Rating);
        var details = await DetailsAsync(api.Client, EditionId);
        Assert.True(details.InLibrary);
        Assert.Equal(ReadingState.Read, details.ReadingState);
        Assert.Null(details.Rating);

        using var rated = await api.Client.PutAsJsonAsync($"{ReadingHistoryPath}/{EditionId}/review", new { rating = 4.5m, finishDate }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, rated.StatusCode);
        Assert.Equal(4.5m, Assert.Single(await ReadBooksAsync(api.Client)).Rating);
    }

    [Fact]
    public async Task BookDetailsReportsLibraryReadAndRatingCombinationsWithFullMetadata()
    {
        await using var api = new ApiScenario(Title);
        api.Catalog.EditionPages = [[EditionId, IllustratedId], [PaperbackId]];
        await AddAsync(api.Client, EditionId);

        using (var rawDetails = await api.Client.GetAsync(DetailsPath(EditionId), Ct))
        {
            var json = await rawDetails.Content.ReadAsStringAsync(Ct);
            Assert.DoesNotContain("ownerKey", json, StringComparison.OrdinalIgnoreCase);
        }
        using var blank = await MarkReadAsync(api.Client, PaperbackId, reviewComment: "  ");
        Assert.Equal(HttpStatusCode.NoContent, blank.StatusCode);
        Assert.Null((await DetailsAsync(api.Client, PaperbackId)).ReviewComment);

        using var libraryOnlyResponse = await api.Client.GetAsync(DetailsPath(EditionId), Ct);
        var libraryOnlyJson = await ReadAsync<JsonElement>(libraryOnlyResponse, HttpStatusCode.OK);
        var libraryOnly = Assert.IsType<BookDetails>(libraryOnlyJson.Deserialize<BookDetails>(JsonSerializerOptions.Web));
        Assert.Equal(JsonValueKind.Null, libraryOnlyJson.GetProperty("readingState").ValueKind);
        Assert.Null(libraryOnly.ReviewComment);
        Assert.Equal((EditionId, true, (ReadingState?)null, (decimal?)null),
            (libraryOnly.Edition.EditionId, libraryOnly.InLibrary, libraryOnly.ReadingState, libraryOnly.Rating));
        Assert.Equal((WorkId, Title, Author, 1937),
            (libraryOnly.Work.WorkId, libraryOnly.Work.Title, Assert.Single(libraryOnly.Work.Authors), libraryOnly.Work.FirstPublicationYear));
        Assert.Equal(["Adventure", "Fantasy"], libraryOnly.Work.Subjects.Order(StringComparer.Ordinal));
        Assert.Equal(["Middle-earth"], libraryOnly.Work.Series);
        Assert.Null(libraryOnly.Work.Genres);
        Assert.Equal("A description of the work.", libraryOnly.Work.Description);
        Assert.Equal(Title, libraryOnly.Edition.Title);
        Assert.Equal(["Mariner Books"], libraryOnly.Edition.Publishers);
        Assert.Equal("2012", libraryOnly.Edition.PublicationDate);
        Assert.Equal(300, libraryOnly.Edition.PageCount);
        Assert.Equal(["054792822X"], libraryOnly.Edition.Isbn10);
        Assert.Equal([Isbn], libraryOnly.Edition.Isbn13);
        Assert.Equal(CatalogCoverUrl, libraryOnly.Edition.CoverUrl);
        Assert.Equal("A description of this edition.", libraryOnly.Edition.Description);

        using var marked = await MarkReadAsync(api.Client, IllustratedId, 3.5m, "  A great read.\nLoved the illustrations.  ");
        Assert.Equal(HttpStatusCode.NoContent, marked.StatusCode);
        var readOnly = await DetailsAsync(api.Client, IllustratedId);
        Assert.Equal((IllustratedId, false, (ReadingState?)ReadingState.Read, (decimal?)3.5m),
            (readOnly.Edition.EditionId, readOnly.InLibrary, readOnly.ReadingState, readOnly.Rating));
        Assert.Equal("An illustrated description.", readOnly.Edition.Description);
        Assert.Equal("A great read.\nLoved the illustrations.", readOnly.ReviewComment);

        await AddAsync(api.Client, IllustratedId);
        var libraryAndRead = await DetailsAsync(api.Client, IllustratedId);
        Assert.Equal((IllustratedId, true, (ReadingState?)ReadingState.Read, (decimal?)3.5m),
            (libraryAndRead.Edition.EditionId, libraryAndRead.InLibrary, libraryAndRead.ReadingState, libraryAndRead.Rating));
    }

    [Fact]
    public async Task BookDetailsIsIsolatedToTheCurrentOwnerAndMissingBooksReturnNotFound()
    {
        await using var api = new ApiScenario(Title);
        await AddAsync(api.Client, EditionId);
        using var other = api.CreateClient("another-reader");

        using var inaccessible = await other.GetAsync(DetailsPath(EditionId), Ct);
        Assert.Equal(HttpStatusCode.NotFound, inaccessible.StatusCode);

        using var otherMarked = await MarkReadAsync(other, EditionId, 4, "Only my review");
        Assert.Equal(HttpStatusCode.NoContent, otherMarked.StatusCode);
        var otherDetails = await DetailsAsync(other, EditionId);
        Assert.Equal((EditionId, false, (ReadingState?)ReadingState.Read, (decimal?)4),
            (otherDetails.Edition.EditionId, otherDetails.InLibrary, otherDetails.ReadingState, otherDetails.Rating));
        Assert.Equal("Only my review", otherDetails.ReviewComment);
        var ownerDetails = await DetailsAsync(api.Client, EditionId);
        Assert.Null(ownerDetails.ReviewComment);
        Assert.Equal((EditionId, true, (ReadingState?)null, (decimal?)null),
            (ownerDetails.Edition.EditionId, ownerDetails.InLibrary, ownerDetails.ReadingState, ownerDetails.Rating));

        using var missing = await api.Client.GetAsync(DetailsPath("OL999999M"), Ct);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using var invalid = await api.Client.GetAsync(DetailsPath("not-an-edition"), Ct);
        Assert.Equal(HttpStatusCode.NotFound, invalid.StatusCode);
    }

    [Fact]
    public async Task RemovingLibraryEntriesIsIdempotentOwnerScopedAndReAddUsesStoredMetadata()
    {
        await using var api = new ApiScenario(Title);
        using var other = api.CreateClient("another-reader");
        await AddAsync(api.Client, EditionId);
        using var marked = await MarkReadAsync(api.Client, EditionId, 4, "Owner review");
        Assert.Equal(HttpStatusCode.NoContent, marked.StatusCode);
        await AddAsync(other, EditionId);
        using var otherMarked = await MarkReadAsync(other, EditionId, 2, "Other review");
        Assert.Equal(HttpStatusCode.NoContent, otherMarked.StatusCode);

        var catalogCalls = ImportAndSearchRequests(api).Count();
        var documents = await DocumentCountAsync(api);
        using var removed = await DeleteLibraryAsync(api.Client, EditionId);
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        Assert.Empty(await ShelfAsync(api.Client));
        var ownerRead = Assert.Single(await ReadBooksAsync(api.Client));
        Assert.Equal((EditionId, ReadingState.Read, (decimal?)4), (ownerRead.EditionId, ownerRead.State, ownerRead.Rating));
        var ownerDetails = await DetailsAsync(api.Client, EditionId);
        Assert.Equal((EditionId, false, (ReadingState?)ReadingState.Read, (decimal?)4),
            (ownerDetails.Edition.EditionId, ownerDetails.InLibrary, ownerDetails.ReadingState, ownerDetails.Rating));
        Assert.Equal("Owner review", ownerDetails.ReviewComment);

        Assert.Equal(EditionId, Assert.Single(await ShelfAsync(other)).EditionId);
        var otherDetails = await DetailsAsync(other, EditionId);
        Assert.Equal((EditionId, true, (ReadingState?)ReadingState.Read, (decimal?)2),
            (otherDetails.Edition.EditionId, otherDetails.InLibrary, otherDetails.ReadingState, otherDetails.Rating));
        Assert.Equal("Other review", otherDetails.ReviewComment);
        Assert.Equal(documents - 1, await DocumentCountAsync(api));

        using var repeated = await DeleteLibraryAsync(api.Client, EditionId);
        Assert.Equal(HttpStatusCode.NoContent, repeated.StatusCode);
        using var unknown = await DeleteLibraryAsync(api.Client, "OL999999M");
        Assert.Equal(HttpStatusCode.NoContent, unknown.StatusCode);
        using var malformed = await DeleteLibraryAsync(api.Client, "not-an-edition");
        Assert.Equal(HttpStatusCode.NotFound, malformed.StatusCode);
        Assert.Equal(catalogCalls, ImportAndSearchRequests(api).Count());

        api.Catalog.FailSearches = true;
        var readded = await AddAsync(api.Client, EditionId);
        Assert.Equal(EditionId, readded.EditionId);
        Assert.Equal(EditionId, Assert.Single(await ShelfAsync(api.Client)).EditionId);
        Assert.Equal(catalogCalls, ImportAndSearchRequests(api).Count());
        Assert.Equal(documents, await DocumentCountAsync(api));
    }

    [Fact]
    public async Task RemovingReadEntriesIsIdempotentIndependentAndReMarkUsesStoredMetadata()
    {
        await using var api = new ApiScenario(Title);
        using var other = api.CreateClient("another-reader");
        await AddAsync(api.Client, EditionId);
        using var marked = await MarkReadAsync(api.Client, EditionId, 4, "Owner review");
        Assert.Equal(HttpStatusCode.NoContent, marked.StatusCode);
        await AddAsync(other, EditionId);
        using var otherMarked = await MarkReadAsync(other, EditionId, 2, "Other review");
        Assert.Equal(HttpStatusCode.NoContent, otherMarked.StatusCode);

        var catalogCalls = ImportAndSearchRequests(api).Count();
        var documents = await DocumentCountAsync(api);
        using var removed = await DeleteReadAsync(api.Client, EditionId);
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        Assert.Empty(await ReadBooksAsync(api.Client));
        var ownerDetails = await DetailsAsync(api.Client, EditionId);
        Assert.Equal((EditionId, true, (ReadingState?)null, (decimal?)null),
            (ownerDetails.Edition.EditionId, ownerDetails.InLibrary, ownerDetails.ReadingState, ownerDetails.Rating));
        Assert.Null(ownerDetails.ReviewComment);

        var otherRead = Assert.Single(await ReadBooksAsync(other));
        Assert.Equal((EditionId, ReadingState.Read, (decimal?)2), (otherRead.EditionId, otherRead.State, otherRead.Rating));
        var otherDetails = await DetailsAsync(other, EditionId);
        Assert.Equal((EditionId, true, (ReadingState?)ReadingState.Read, (decimal?)2),
            (otherDetails.Edition.EditionId, otherDetails.InLibrary, otherDetails.ReadingState, otherDetails.Rating));
        Assert.Equal("Other review", otherDetails.ReviewComment);
        Assert.Equal(EditionId, Assert.Single(await ShelfAsync(api.Client)).EditionId);
        Assert.Equal(documents - 1, await DocumentCountAsync(api));

        using var repeated = await DeleteReadAsync(api.Client, EditionId);
        Assert.Equal(HttpStatusCode.NoContent, repeated.StatusCode);
        using var unknown = await DeleteReadAsync(api.Client, "OL999999M");
        Assert.Equal(HttpStatusCode.NoContent, unknown.StatusCode);
        using var malformed = await DeleteReadAsync(api.Client, "not-an-edition");
        Assert.Equal(HttpStatusCode.NotFound, malformed.StatusCode);
        Assert.Equal(catalogCalls, ImportAndSearchRequests(api).Count());

        api.Catalog.FailSearches = true;
        using var remarked = await MarkReadAsync(api.Client, EditionId, 3.5m, "  Re-added review  ");
        Assert.Equal(HttpStatusCode.NoContent, remarked.StatusCode);
        var reMarkedDetails = await DetailsAsync(api.Client, EditionId);
        Assert.Equal((EditionId, true, (ReadingState?)ReadingState.Read, (decimal?)3.5m),
            (reMarkedDetails.Edition.EditionId, reMarkedDetails.InLibrary, reMarkedDetails.ReadingState, reMarkedDetails.Rating));
        Assert.Equal("Re-added review", reMarkedDetails.ReviewComment);
        var reMarked = Assert.Single(await ReadBooksAsync(api.Client));
        Assert.Equal((EditionId, ReadingState.Read, (decimal?)3.5m),
            (reMarked.EditionId, reMarked.State, reMarked.Rating));
        Assert.Equal(catalogCalls, ImportAndSearchRequests(api).Count());
        Assert.Equal(documents, await DocumentCountAsync(api));
    }

    [Fact]
    public async Task UpdatingReviewsValidatesAndOnlyChangesAnExistingOwnerReadEntry()
    {
        await using var api = new ApiScenario(Title);
        using var marked = await MarkReadAsync(api.Client, EditionId, 2, "Original review");
        Assert.Equal(HttpStatusCode.NoContent, marked.StatusCode);
        var catalogCalls = ImportAndSearchRequests(api).Count();

        // POST mark-read remains create-only; review changes use the PUT endpoint.
        using var repeatedMark = await MarkReadAsync(api.Client, EditionId, 5, "Attempted overwrite");
        Assert.Equal(HttpStatusCode.NoContent, repeatedMark.StatusCode);
        var original = await DetailsAsync(api.Client, EditionId);
        Assert.Equal((decimal?)2, original.Rating);
        Assert.Equal("Original review", original.ReviewComment);
        Assert.Equal(catalogCalls, ImportAndSearchRequests(api).Count());

        using var updated = await UpdateReviewAsync(api.Client, EditionId, 3.5m, "  Updated review  ");
        Assert.Equal(HttpStatusCode.NoContent, updated.StatusCode);
        var updatedDetails = await DetailsAsync(api.Client, EditionId);
        Assert.Equal((decimal?)3.5m, updatedDetails.Rating);
        Assert.Equal("Updated review", updatedDetails.ReviewComment);
        var updatedRead = Assert.Single(await ReadBooksAsync(api.Client));
        Assert.Equal((EditionId, ReadingState.Read, (decimal?)3.5m),
            (updatedRead.EditionId, updatedRead.State, updatedRead.Rating));

        var twoThousand = new string('x', 2000);
        using var trimmedLimit = await UpdateReviewAsync(api.Client, EditionId, 4, $"  {twoThousand}  ");
        Assert.Equal(HttpStatusCode.NoContent, trimmedLimit.StatusCode);
        Assert.Equal(twoThousand, (await DetailsAsync(api.Client, EditionId)).ReviewComment);
        using var tooLong = await UpdateReviewAsync(api.Client, EditionId, 4, $"  {new string('x', 2001)}  ");
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Equal(twoThousand, (await DetailsAsync(api.Client, EditionId)).ReviewComment);

        foreach (var rating in new[] { 0.5m, 3.25m, 5.5m })
        {
            using var invalidRating = await UpdateReviewAsync(api.Client, EditionId, rating);
            Assert.Equal(HttpStatusCode.BadRequest, invalidRating.StatusCode);
        }
        using var omittedRating = await UpdateReviewWithoutRatingAsync(api.Client, EditionId, "Review without stars");
        Assert.Equal(HttpStatusCode.NoContent, omittedRating.StatusCode);
        var unratedDetails = await DetailsAsync(api.Client, EditionId);
        Assert.Null(unratedDetails.Rating);
        Assert.Equal("Review without stars", unratedDetails.ReviewComment);

        using var blank = await UpdateReviewAsync(api.Client, EditionId, 4, "  ");
        Assert.Equal(HttpStatusCode.NoContent, blank.StatusCode);
        Assert.Null((await DetailsAsync(api.Client, EditionId)).ReviewComment);
        using var restoreBeforeNull = await UpdateReviewAsync(api.Client, EditionId, 4, "Clear me with null");
        Assert.Equal(HttpStatusCode.NoContent, restoreBeforeNull.StatusCode);
        using var nullComment = await UpdateReviewAsync(api.Client, EditionId, 4, null);
        Assert.Equal(HttpStatusCode.NoContent, nullComment.StatusCode);
        Assert.Null((await DetailsAsync(api.Client, EditionId)).ReviewComment);
        using var restoreBeforeOmission = await UpdateReviewAsync(api.Client, EditionId, 4, "Clear me by omission");
        Assert.Equal(HttpStatusCode.NoContent, restoreBeforeOmission.StatusCode);
        using var omittedComment = await UpdateReviewWithoutCommentAsync(api.Client, EditionId, 4);
        Assert.Equal(HttpStatusCode.NoContent, omittedComment.StatusCode);
        Assert.Null((await DetailsAsync(api.Client, EditionId)).ReviewComment);

        using var other = api.CreateClient("another-reader");
        using var noOwnEntry = await UpdateReviewAsync(other, EditionId, 4, "Not mine");
        Assert.Equal(HttpStatusCode.NotFound, noOwnEntry.StatusCode);
        Assert.Empty(await ReadBooksAsync(other));
        Assert.Null((await DetailsAsync(api.Client, EditionId)).ReviewComment);
        using var missingEdition = await UpdateReviewAsync(api.Client, "OL999999M", 4);
        Assert.Equal(HttpStatusCode.NotFound, missingEdition.StatusCode);
        using var malformedEdition = await UpdateReviewAsync(api.Client, "not-an-edition", 4);
        Assert.Equal(HttpStatusCode.NotFound, malformedEdition.StatusCode);
        Assert.Equal(catalogCalls, ImportAndSearchRequests(api).Count());
    }

    [Fact]
    public async Task ReadingDatesAreOptionalEditableAndPrivate()
    {
        await using var api = new ApiScenario(Title);
        var startDate = new DateOnly(2026, 1, 10);
        var finishDate = new DateOnly(2026, 1, 20);
        var reviewPath = $"{ReadingHistoryPath}/{EditionId}/review";

        using var reversedMark = await api.Client.PostAsJsonAsync(ReadingHistoryPath,
            new { workId = WorkId, editionId = EditionId, state = ReadingState.Read, rating = 4m, startDate = finishDate, finishDate = startDate }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, reversedMark.StatusCode);
        Assert.Empty(api.Catalog.Requests);
        Assert.Empty(await ReadBooksAsync(api.Client));

        using var mark = await api.Client.PostAsJsonAsync(ReadingHistoryPath,
            new { workId = WorkId, editionId = EditionId, state = ReadingState.Read, rating = 4m, startDate }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, mark.StatusCode);
        var details = await DetailsAsync(api.Client, EditionId);
        Assert.Equal(startDate, details.StartDate);
        Assert.Equal(DateOnly.FromDateTime(DateTime.UtcNow), details.FinishDate);

        using var other = api.CreateClient("another-reader");
        using var otherMark = await MarkReadAsync(other, EditionId);
        Assert.Equal(HttpStatusCode.NoContent, otherMark.StatusCode);
        var otherDetails = await DetailsAsync(other, EditionId);
        Assert.Null(otherDetails.StartDate);
        Assert.Equal(DateOnly.FromDateTime(DateTime.UtcNow), otherDetails.FinishDate);

        using var update = await api.Client.PutAsJsonAsync(reviewPath, new { rating = 4m, startDate, finishDate }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, update.StatusCode);
        using var reversedUpdate = await api.Client.PutAsJsonAsync(reviewPath,
            new { rating = 4m, startDate = finishDate, finishDate = startDate }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, reversedUpdate.StatusCode);
        details = await DetailsAsync(api.Client, EditionId);
        Assert.Equal(startDate, details.StartDate);
        Assert.Equal(finishDate, details.FinishDate);

        using var endOnly = await api.Client.PutAsJsonAsync(reviewPath, new { rating = 4m, startDate = (DateOnly?)null, finishDate }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, endOnly.StatusCode);
        details = await DetailsAsync(api.Client, EditionId);
        Assert.Null(details.StartDate);
        Assert.Equal(finishDate, details.FinishDate);

        using var clear = await UpdateReviewAsync(api.Client, EditionId, 4m);
        Assert.Equal(HttpStatusCode.NoContent, clear.StatusCode);
        details = await DetailsAsync(api.Client, EditionId);
        Assert.Equal(ReadingState.Read, details.ReadingState);
        Assert.Null(details.StartDate);
        Assert.Null(details.FinishDate);
    }

    [Fact]
    public async Task ConcurrentShelfAndReadWritesShareOneImportButKeepSeparateEntries()
    {
        await using var api = new ApiScenario();
        var add = PostAsync(api.Client, EditionId);
        var mark = MarkReadAsync(api.Client, EditionId);
        var repeat = MarkReadAsync(api.Client, EditionId);
        await Task.WhenAll(add, mark, repeat);
        using var added = await add;
        using var marked = await mark;
        using var repeated = await repeat;
        Assert.Equal(HttpStatusCode.Created, added.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, marked.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, repeated.StatusCode);
        Assert.Equal(5, await DocumentCountAsync(api));
    }

    [Fact]
    public async Task AnonymousRequestsAreRejectedBeforeCatalogAccessOrBodyBindingButHealthIsPublic()
    {
        await using var api = new ApiScenario();
        using var anonymous = api.CreateClient(null);
        using var search = await anonymous.GetAsync(SearchPath(Title), Ct);
        using var editions = await anonymous.GetAsync(EditionsPath, Ct);
        using var gallery = await anonymous.GetAsync(BooksPath, Ct);
        using var readGallery = await anonymous.GetAsync(ReadingHistoryPath, Ct);
        using var add = await anonymous.PostAsync(BooksPath, null, Ct);
        using var mark = await anonymous.PostAsync(ReadingHistoryPath, null, Ct);
        using var removeFromLibrary = await anonymous.DeleteAsync($"{BooksPath}/{EditionId}", Ct);
        using var removeFromReadingHistory = await anonymous.DeleteAsync($"{ReadingHistoryPath}/{EditionId}", Ct);
        using var updateReview = await anonymous.PutAsJsonAsync($"{ReadingHistoryPath}/{EditionId}/review", new { rating = 5m }, Ct);
        using var health = await anonymous.GetAsync("/health", Ct);
        using var swaggerUi = await anonymous.GetAsync("/swagger/index.html", Ct);
        using var swaggerDocument = await anonymous.GetAsync("/swagger/v1/swagger.json", Ct);
        Assert.All(new[] { search, editions, gallery, readGallery, add, mark, removeFromLibrary, removeFromReadingHistory, updateReview, swaggerUi, swaggerDocument },
            r => Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode));
        Assert.True(gallery.Headers.CacheControl is { Private: true, NoStore: true });
        Assert.True(readGallery.Headers.CacheControl is { Private: true, NoStore: true });
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Empty(api.Catalog.Requests);
        Assert.Equal(0, await DocumentCountAsync(api));
    }

    [Fact]
    public async Task LocalIdentityIsFixedAndDoesNotUseRequestHeaders()
    {
        await using var api = new ApiScenario(true);
        await AddAsync(api.Client, EditionId);
        using var spoofed = api.CreateClient("different-identity");
        spoofed.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "not-a-token");
        Assert.Equal(EditionId, Assert.Single(await ShelfAsync(spoofed)).EditionId);
    }

    private static string SearchPath(string query) => $"/api/catalog/search?q={Uri.EscapeDataString(query)}";

    private static async Task<CatalogWork[]> SearchAsync(HttpClient client, string query)
    {
        using var response = await client.GetAsync(SearchPath(query), Ct);
        return await ReadAsync<CatalogWork[]>(response, HttpStatusCode.OK);
    }

    private static async Task<GalleryBook[]> ShelfAsync(HttpClient client)
    {
        using var response = await client.GetAsync(BooksPath, Ct);
        return await ReadAsync<GalleryBook[]>(response, HttpStatusCode.OK);
    }

    private static string DetailsPath(string editionId) => $"{BookDetailsPath}/{editionId}";

    private static async Task<BookDetails> DetailsAsync(HttpClient client, string editionId)
    {
        using var response = await client.GetAsync(DetailsPath(editionId), Ct);
        return await ReadAsync<BookDetails>(response, HttpStatusCode.OK);
    }

    private static async Task<GalleryBook> AddAsync(HttpClient client, string editionId)
    {
        using var response = await PostAsync(client, editionId);
        return await ReadAsync<GalleryBook>(response, HttpStatusCode.Created);
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string editionId, string workId = WorkId) =>
        client.PostAsJsonAsync(BooksPath, new { workId, editionId }, Ct);

    private static Task<HttpResponseMessage> DeleteLibraryAsync(HttpClient client, string editionId) =>
        client.DeleteAsync($"{BooksPath}/{editionId}", Ct);

    private static Task<HttpResponseMessage> DeleteReadAsync(HttpClient client, string editionId) =>
        client.DeleteAsync($"{ReadingHistoryPath}/{editionId}", Ct);

    private static Task<HttpResponseMessage> MarkReadAsync(HttpClient client, string editionId, decimal rating = 5, string? reviewComment = null) =>
        client.PostAsJsonAsync(ReadingHistoryPath, new { workId = WorkId, editionId, state = ReadingState.Read, rating, reviewComment }, Ct);

    private static Task<HttpResponseMessage> MarkStateAsync(HttpClient client, string editionId, ReadingState state,
        decimal? rating = null, string? reviewComment = null, DateOnly? startDate = null, DateOnly? finishDate = null) =>
        client.PostAsJsonAsync(ReadingHistoryPath,
            new { workId = WorkId, editionId, state, rating, reviewComment, startDate, finishDate }, Ct);

    private static Task<HttpResponseMessage> UpdateReviewAsync(HttpClient client, string editionId, decimal? rating, string? reviewComment = null) =>
        client.PutAsJsonAsync($"{ReadingHistoryPath}/{editionId}/review", new { rating, reviewComment }, Ct);

    private static Task<HttpResponseMessage> UpdateReviewWithoutCommentAsync(HttpClient client, string editionId, decimal rating) =>
        client.PutAsJsonAsync($"{ReadingHistoryPath}/{editionId}/review", new { rating }, Ct);

    private static Task<HttpResponseMessage> UpdateReviewWithoutRatingAsync(HttpClient client, string editionId, string reviewComment) =>
        client.PutAsJsonAsync($"{ReadingHistoryPath}/{editionId}/review", new { reviewComment }, Ct);

    private static async Task<ReadGalleryBook[]> ReadBooksAsync(HttpClient client)
    {
        using var response = await client.GetAsync(ReadingHistoryPath, Ct);
        return await ReadAsync<ReadGalleryBook[]>(response, HttpStatusCode.OK);
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, HttpStatusCode expected)
    {
        Assert.Equal(expected, response.StatusCode);
        return Assert.IsType<T>(await response.Content.ReadFromJsonAsync<T>(Ct));
    }

    private static async Task<long> DocumentCountAsync(ApiScenario api) =>
        (await api.Store.Maintenance.SendAsync(new GetStatisticsOperation(), Ct)).CountOfDocuments;

    private static IEnumerable<Uri> ImportAndSearchRequests(ApiScenario api) =>
        api.Catalog.Requests.Where(uri => uri.AbsolutePath != "/works/OL10000W.json");

    private static void AssertImportRequests(IEnumerable<Uri> requests) => Assert.Collection(requests.Where(uri => uri.AbsolutePath != "/works/OL10000W.json"),
        uri => Assert.Equal("/search.json", uri.AbsolutePath), // The fixture verifies the exact work-key projection.
        uri => Assert.Equal("/works/OL10000W/editions.json?limit=100&offset=0", uri.PathAndQuery),
        uri => Assert.Equal("/works/OL10000W/editions.json?limit=100&offset=2", uri.PathAndQuery));
}
