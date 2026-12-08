using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Raven.Client.Documents.Operations;
using Xunit;

namespace MyLittleLibrary.IntegrationTests;

public sealed class LibraryFlowTests
{
    private const string ReadingPath = "/api/reading-history/books";
    private const string WorkId = "OL10000W";
    private const string EditionId = "OL100001M";
    private const string Isbn = "9780547928227";
    private const string FormattedIsbn10 = " 0-547-92822-X ";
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
        await SaveAsync(api.Client, inLibrary: true, state: null, coverUrl: "https://example.test/personal.jpg", pageCount: 999);
        using (var seed = api.Store.OpenAsyncSession())
        {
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
    public async Task StructuredSearchFindsWellnessWithoutWritingCatalogData()
    {
        await using var api = new ApiScenario("title:\"Wellness\" author:\"Nathan Hill\"");
        var results = await GetJsonAsync(api.Client, "/api/catalog/search?title=Wellness&author=Nathan%20Hill");
        var work = Assert.Single(results.EnumerateArray());
        Assert.Equal("OL34275257W", work.GetProperty("workId").GetString());
        Assert.Equal("Nathan Hill", work.GetProperty("authors")[0].GetString());
        Assert.Single(api.Catalog.Requests);
        Assert.Equal(0, await DocumentCountAsync(api));
    }

    [Fact]
    public async Task ImportIsbnSearchRetainsExactEditionWithoutLanguageMetadata()
    {
        await using var api = new ApiScenario("isbn:9781907545122");
        var results = await GetJsonAsync(api.Client, "/api/catalog/search?q=9781907545122&englishOnly=false");
        var work = Assert.Single(results.EnumerateArray());
        Assert.Equal("OL82548W", work.GetProperty("workId").GetString());
        var edition = Assert.Single(work.GetProperty("editions").EnumerateArray());
        Assert.Equal("OL27676155M", edition.GetProperty("editionId").GetString());
        Assert.Equal("9781907545122", edition.GetProperty("isbn13")[0].GetString());
        Assert.Single(api.Catalog.Requests);
    }

    [Fact]
    public async Task StructuredSearchMakesOneProviderRequestWithTheRequestedLanguageFilter()
    {
        const string query = "title:\"Sin Bin\" author:\"Chelsea Curto\"";
        const string path = "/api/catalog/search?title=Sin%20Bin&author=Chelsea%20Curto";
        await using var api = new ApiScenario(query + " language:eng", query + " language:eng", query);
        Assert.Empty((await GetJsonAsync(api.Client, path)).EnumerateArray());
        Assert.Single(api.Catalog.Requests);
        Assert.Empty((await GetJsonAsync(api.Client, path + "&englishOnly=true")).EnumerateArray());
        Assert.Equal(2, api.Catalog.Requests.Count);
        var work = Assert.Single((await GetJsonAsync(api.Client, path + "&englishOnly=false")).EnumerateArray());
        Assert.Equal("OL44656847W", work.GetProperty("workId").GetString());
        Assert.Equal(3, api.Catalog.Requests.Count);
    }

    [Fact]
    public async Task StoredWorkWithoutEditionsDoesNotFallBackToProviderSuggestions()
    {
        await using var api = new ApiScenario(Title);
        using (var seed = api.Store.OpenAsyncSession())
        {
            await seed.StoreAsync(new LibraryBook
            {
                WorkId = WorkId, Title = Title, Authors = [Author], Subjects = [], Series = [], EditionsImported = true
            }, LibraryBook.DocumentId(WorkId), Ct);
            await seed.SaveChangesAsync(Ct);
        }

        var results = await GetJsonAsync(api.Client, $"/api/catalog/search?q={Uri.EscapeDataString(Title)}");
        var work = Assert.Single(results.EnumerateArray(), result => result.GetProperty("workId").GetString() == WorkId);
        Assert.True(work.GetProperty("usesStoredEditions").GetBoolean());
        Assert.Empty(work.GetProperty("editions").EnumerateArray());
        Assert.Equal("/search.json", Assert.Single(api.Catalog.Requests).AbsolutePath);
        Assert.Equal(1, await DocumentCountAsync(api));
    }

    [Fact]
    public async Task UnstoredTextSearchKeepsOpenLibraryEditionSuggestionsAndPaging()
    {
        await using var api = new ApiScenario(Title);
        api.Catalog.EditionPages = [[EditionId], ["OL100002M"]];
        var results = await GetJsonAsync(api.Client, $"/api/catalog/search?q={Uri.EscapeDataString($" {Title} ")}");
        var work = Assert.Single(results.EnumerateArray(), result => result.GetProperty("workId").GetString() == WorkId);
        Assert.False(work.GetProperty("usesStoredEditions").GetBoolean());
        Assert.Equal(2, work.GetProperty("editions").GetArrayLength());
        var page = await GetJsonAsync(api.Client, $"/api/catalog/works/{WorkId}/editions");
        Assert.Equal(1, page.GetProperty("nextOffset").GetInt32());
        Assert.Equal(300, Assert.Single(page.GetProperty("editions").EnumerateArray()).GetProperty("pageCount").GetInt32());
        Assert.Equal(0, await DocumentCountAsync(api));
    }

    [Fact]
    public async Task OneUnifiedEntryRetainsTheFirstCopyWhenTheOtherMembershipIsAdded()
    {
        await using var api = new ApiScenario(Title);

        using var library = await SaveResponseAsync(api.Client, true, null,
            coverUrl: "https://example.test/alice-cover.jpg", pageCount: 336, format: EditionFormat.Print, isbn: null);
        Assert.Equal(HttpStatusCode.Created, library.StatusCode);
        using var history = await SaveResponseAsync(api.Client, false, ReadingState.Read,
            coverUrl: "https://example.test/read-cover.jpg", pageCount: 999, format: EditionFormat.Ebook, isbn: Isbn,
            rating: 4.5m, reviewComment: "A classic");
        Assert.Equal(HttpStatusCode.OK, history.StatusCode);

        Assert.Single(api.Catalog.Requests, uri => uri.AbsolutePath == "/search.json");
        Assert.Single(api.Catalog.Requests, uri => uri.AbsolutePath.EndsWith("/editions.json", StringComparison.Ordinal));
        Assert.Equal(4, await DocumentCountAsync(api));
        var stored = Assert.Single(await HistoryDocumentsAsync(api));
        Assert.Equal(WorkId, stored.WorkId);
        Assert.NotNull(stored.AddedToLibraryAt);
        Assert.Equal((ReadingState?)ReadingState.Read, stored.State);
        Assert.Equal(((string?)"https://example.test/alice-cover.jpg", (int?)336, (EditionFormat?)EditionFormat.Print, (string?)null),
            (stored.CoverUrl, stored.PageCount, stored.Format, stored.Isbn));

        var entry = Assert.Single(await GetEntriesAsync(api.Client));
        Assert.Equal(WorkId, entry.WorkId);
        Assert.NotNull(entry.AddedToLibraryAt);
        Assert.Equal((ReadingState?)ReadingState.Read, entry.ReadingState);
        Assert.Equal(((string?)"https://example.test/alice-cover.jpg", (int?)336, (EditionFormat?)EditionFormat.Print, (string?)null),
            (entry.CoverUrl, entry.PageCount, entry.Format, entry.Isbn));

        var raw = await GetJsonAsync(api.Client, $"{ReadingPath}?view=library");
        var rawEntry = Assert.Single(raw.GetProperty("items").EnumerateArray());
        Assert.True(rawEntry.TryGetProperty("addedToLibraryAt", out var addedToLibraryAt));
        Assert.NotEqual(JsonValueKind.Null, addedToLibraryAt.ValueKind);
        Assert.True(rawEntry.TryGetProperty("readingState", out var readingState));
        Assert.Equal("Read", readingState.GetString());
    }

    [Fact]
    public async Task AddingLibraryAfterHistoryPreservesHistoryCopyAndReadingMetadata()
    {
        await using var api = new ApiScenario(Title);
        await SaveAsync(api.Client, inLibrary: false, state: ReadingState.Read,
            coverUrl: "https://example.test/history.jpg", pageCount: 301, format: EditionFormat.Audiobook, isbn: Isbn,
            rating: 4m, reviewComment: "Saved review", startDate: new(2026, 1, 2), finishDate: new(2026, 1, 10));
        var historyOnlyRaw = Assert.Single((await GetJsonAsync(api.Client, $"{ReadingPath}?view=history")).GetProperty("items").EnumerateArray());
        Assert.True(historyOnlyRaw.TryGetProperty("addedToLibraryAt", out var missingLibraryAt));
        Assert.Equal(JsonValueKind.Null, missingLibraryAt.ValueKind);
        Assert.True(historyOnlyRaw.TryGetProperty("readingState", out var savedState));
        Assert.Equal("Read", savedState.GetString());
        using var addLibrary = await SaveResponseAsync(api.Client, inLibrary: true, state: null,
            coverUrl: "https://example.test/replacement.jpg", pageCount: 999, format: EditionFormat.Ebook, isbn: "9780553386790");
        Assert.Equal(HttpStatusCode.OK, addLibrary.StatusCode);

        var entry = Assert.Single(await GetEntriesAsync(api.Client));
        Assert.NotNull(entry.AddedToLibraryAt);
        Assert.Equal((ReadingState?)ReadingState.Read, entry.ReadingState);
        Assert.Equal(((string?)"https://example.test/history.jpg", (int?)301, (EditionFormat?)EditionFormat.Audiobook, (string?)Isbn),
            (entry.CoverUrl, entry.PageCount, entry.Format, entry.Isbn));
        Assert.Equal(((decimal?)4m, (string?)"Saved review", (DateOnly?)new DateOnly(2026, 1, 2), (DateOnly?)new DateOnly(2026, 1, 10)),
            (entry.Rating, entry.ReviewComment, entry.StartDate, entry.FinishDate));
        Assert.Single(await HistoryDocumentsAsync(api));
    }

    [Fact]
    public async Task LibraryDateDefaultsOnAddAndCanBeEditedOnlyForTheOwnersLibraryMembership()
    {
        await using var api = new ApiScenario();
        await SeedWorkAsync(api);
        var detailsPath = $"{ReadingPath}/{WorkId}";
        var copyPath = $"{detailsPath}/copy";
        using var bob = api.CreateClient("Bob");
        using var supplied = await bob.PostAsJsonAsync(ReadingPath, new
        {
            workId = WorkId, inLibrary = true, state = (ReadingState?)null, libraryAddedDate = "2020-03-04"
        }, Ct);
        Assert.Equal(HttpStatusCode.Created, supplied.StatusCode);
        var bobsDate = new DateTimeOffset(2020, 3, 4, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(bobsDate, (await GetDetailsAsync(bob, WorkId)).AddedToLibraryAt);

        await SaveAsync(api.Client, inLibrary: false, state: ReadingState.Read, pageCount: 300, rating: 4m);
        using var rejected = await api.Client.PutAsJsonAsync(copyPath, new { libraryAddedDate = "2021-06-07", pageCount = 99 }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        var historyOnly = await GetDetailsAsync(api.Client, WorkId);
        Assert.Null(historyOnly.AddedToLibraryAt);
        Assert.Equal(300, historyOnly.PageCount);

        var before = DateTimeOffset.UtcNow;
        await SaveAsync(api.Client, inLibrary: true, state: null, expected: HttpStatusCode.OK);
        var after = DateTimeOffset.UtcNow;
        var defaulted = Assert.IsType<DateTimeOffset>((await GetDetailsAsync(api.Client, WorkId)).AddedToLibraryAt);
        Assert.InRange(defaulted, before, after);
        Assert.Equal(defaulted, Assert.Single(await GetEntriesAsync(api.Client)).AddedToLibraryAt);

        using var edit = await api.Client.PutAsJsonAsync(copyPath, new { libraryAddedDate = "2021-06-07", pageCount = 300 }, Ct);
        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        var editedDate = new DateTimeOffset(2021, 6, 7, 0, 0, 0, TimeSpan.Zero);
        var saved = Assert.IsType<BookGalleryEntry>(await edit.Content.ReadFromJsonAsync<BookGalleryEntry>(Ct));
        Assert.Equal(editedDate, saved.AddedToLibraryAt);
        await SaveAsync(api.Client, inLibrary: true, state: null, expected: HttpStatusCode.OK);
        using var copyOnly = await api.Client.PutAsJsonAsync(copyPath, new { pageCount = 301 }, Ct);
        Assert.Equal(HttpStatusCode.OK, copyOnly.StatusCode);
        var details = await GetDetailsAsync(api.Client, WorkId);
        Assert.Equal(editedDate, details.AddedToLibraryAt);
        Assert.Equal(301, details.PageCount);
        Assert.Equal(ReadingState.Read, details.ReadingState);
        Assert.Equal(4m, details.Rating);
        Assert.Equal(editedDate, Assert.Single(await GetEntriesAsync(api.Client)).AddedToLibraryAt);
        Assert.Equal(bobsDate, (await GetDetailsAsync(bob, WorkId)).AddedToLibraryAt);
    }

    [Fact]
    public async Task WarmWorkCreatesAreOwnerScopedAndDoNotUseTheCatalog()
    {
        await using var api = new ApiScenario();
        await SeedWorkAsync(api);
        api.Catalog.FailSearches = true;

        using var aliceResponse = await SaveResponseAsync(api.Client, true, null,
            coverUrl: "https://example.test/alice.jpg", pageCount: 336, format: EditionFormat.Print, isbn: Isbn);
        Assert.Equal(HttpStatusCode.Created, aliceResponse.StatusCode);

        using var bob = api.CreateClient("Bob");
        using var bobResponse = await SaveResponseAsync(bob, true, null,
            coverUrl: "https://example.test/bob.jpg", pageCount: 310, format: EditionFormat.Ebook);
        Assert.Equal(HttpStatusCode.Created, bobResponse.StatusCode);
        Assert.Empty(api.Catalog.Requests);

        var alice = Assert.Single(await GetEntriesAsync(api.Client));
        var bobs = Assert.Single(await GetEntriesAsync(bob));
        Assert.NotNull(alice.AddedToLibraryAt);
        Assert.NotNull(bobs.AddedToLibraryAt);
        Assert.Equal((336, "https://example.test/alice.jpg", EditionFormat.Print), (alice.PageCount, alice.CoverUrl, alice.Format));
        Assert.Equal((310, "https://example.test/bob.jpg", EditionFormat.Ebook), (bobs.PageCount, bobs.CoverUrl, bobs.Format));
        Assert.Null(bobs.ReadingState);
        Assert.Equal(2, (await HistoryDocumentsAsync(api)).Length);
    }

    [Fact]
    public async Task CopyIsSharedPerOwnerAndCatalogDocumentsRemainUntouched()
    {
        await using var api = new ApiScenario();
        await SeedWorkAsync(api);
        await SaveAsync(api.Client, true, null, "https://example.test/alice.jpg", 336, EditionFormat.Print, Isbn);
        await SaveAsync(api.Client, false, ReadingState.Read, rating: 4m, reviewComment: "Saved review", expected: HttpStatusCode.OK);
        using var bob = api.CreateClient("Bob");
        await SaveAsync(bob, true, null, "https://example.test/bob.jpg", 310, EditionFormat.Ebook, "9780553386790");

        using var clear = await api.Client.PutAsJsonAsync($"{ReadingPath}/{WorkId}/copy", new
        {
            coverUrl = (string?)null,
            pageCount = (int?)null,
            format = (EditionFormat?)null,
            isbn = (string?)null
        }, Ct);
        Assert.Equal(HttpStatusCode.OK, clear.StatusCode);
        var cleared = await GetDetailsAsync(api.Client, WorkId);
        Assert.Equal(((string?)null, (int?)null, (EditionFormat?)null, (string?)null),
            (cleared.CoverUrl, cleared.PageCount, cleared.Format, cleared.Isbn));
        Assert.Equal((true, (ReadingState?)ReadingState.Read, (decimal?)4m, (string?)"Saved review"),
            (cleared.InLibrary, cleared.ReadingState, cleared.Rating, cleared.ReviewComment));

        var bobs = Assert.Single(await GetEntriesAsync(bob));
        Assert.NotNull(bobs.AddedToLibraryAt);
        Assert.Equal(((int?)310, (string?)"https://example.test/bob.jpg", (EditionFormat?)EditionFormat.Ebook, (string?)"9780553386790"),
            (bobs.PageCount, bobs.CoverUrl, bobs.Format, bobs.Isbn));
        var catalog = await GetJsonAsync(api.Client, $"/api/catalog/works/{WorkId}/editions");
        Assert.Equal(300, catalog.GetProperty("editions")[0].GetProperty("pageCount").GetInt32());
        Assert.Equal(2, (await HistoryDocumentsAsync(api)).Length);
    }

    [Fact]
    public async Task CopyAndStateEditsPreserveMembershipAndClearStaleReview()
    {
        await using var api = new ApiScenario();
        await SeedWorkAsync(api);
        await SaveAsync(api.Client, true, ReadingState.Read, "https://example.test/history.jpg", 336, EditionFormat.Print,
            Isbn, 4.5m, "Keep this review");

        using var copy = await api.Client.PutAsJsonAsync($"{ReadingPath}/{WorkId}/copy", new
        {
            coverUrl = "https://example.test/history-new.jpg",
            pageCount = 336,
            format = EditionFormat.Ebook,
            isbn = Isbn
        }, Ct);
        Assert.Equal(HttpStatusCode.OK, copy.StatusCode);
        var copyResult = Assert.IsType<BookGalleryEntry>(await copy.Content.ReadFromJsonAsync<BookGalleryEntry>(Ct));
        Assert.Equal(((string?)"https://example.test/history-new.jpg", (int?)336, (EditionFormat?)EditionFormat.Ebook, (string?)Isbn),
            (copyResult.CoverUrl, copyResult.PageCount, copyResult.Format, copyResult.Isbn));
        var copied = await GetDetailsAsync(api.Client, WorkId);
        Assert.Equal(((string?)"https://example.test/history-new.jpg", (int?)336, (EditionFormat?)EditionFormat.Ebook),
            (copied.CoverUrl, copied.PageCount, copied.Format));
        Assert.True(copied.InLibrary);
        Assert.Equal((ReadingState?)ReadingState.Read, copied.ReadingState);

        using var state = await api.Client.PutAsJsonAsync($"{ReadingPath}/{WorkId}", new
        {
            state = ReadingState.DidNotFinish,
            startDate = new DateOnly(2026, 1, 10)
        }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, state.StatusCode);
        var changed = await GetDetailsAsync(api.Client, WorkId);
        Assert.Equal((true, (ReadingState?)ReadingState.DidNotFinish, (decimal?)null, (string?)null),
            (changed.InLibrary, changed.ReadingState, changed.Rating, changed.ReviewComment));
        Assert.Equal(new DateOnly(2026, 1, 10), changed.StartDate);
        Assert.Null(changed.FinishDate);
        Assert.Equal(((string?)"https://example.test/history-new.jpg", (int?)336, (EditionFormat?)EditionFormat.Ebook, (string?)Isbn),
            (changed.CoverUrl, changed.PageCount, changed.Format, changed.Isbn));

        using var review = await api.Client.PutAsJsonAsync($"{ReadingPath}/{WorkId}/review", new
        {
            rating = 3.5m,
            reviewComment = "Changed after state"
        }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, review.StatusCode);
        var reviewed = await GetDetailsAsync(api.Client, WorkId);
        Assert.Equal(((ReadingState?)ReadingState.DidNotFinish, (decimal?)3.5m, (string?)"Changed after state"),
            (reviewed.ReadingState, reviewed.Rating, reviewed.ReviewComment));
        Assert.True(reviewed.InLibrary);
        Assert.Equal(336, reviewed.PageCount);
    }

    [Fact]
    public async Task MembershipsAreOwnerScopedAndCanBeRemovedIndependently()
    {
        await using var api = new ApiScenario(Title, Title);
        await SeedWorkAsync(api);
        using var bob = api.CreateClient("Bob");
        await SaveAsync(api.Client, true, ReadingState.Read, "https://example.test/alice.jpg", 336, EditionFormat.Print, Isbn,
            5m, "Alice");
        await SaveAsync(bob, true, null, "https://example.test/bob.jpg", 310, EditionFormat.Ebook);

        var aliceEntry = Assert.Single(await GetEntriesAsync(api.Client));
        Assert.NotNull(aliceEntry.AddedToLibraryAt);
        Assert.Equal(ReadingState.Read, aliceEntry.ReadingState);
        var bobEntry = Assert.Single(await GetEntriesAsync(bob));
        Assert.NotNull(bobEntry.AddedToLibraryAt);
        Assert.Null(bobEntry.ReadingState);
        Assert.Equal(2, (await HistoryDocumentsAsync(api)).Length);

        var aliceCatalog = Assert.Single((await GetJsonAsync(api.Client, "/api/catalog/search?q=The%20Hobbit")).EnumerateArray(),
            work => work.GetProperty("workId").GetString() == WorkId);
        Assert.True(aliceCatalog.GetProperty("inLibrary").GetBoolean());
        Assert.Equal("Read", aliceCatalog.GetProperty("readingState").GetString());
        var bobCatalog = Assert.Single((await GetJsonAsync(bob, "/api/catalog/search?q=The%20Hobbit")).EnumerateArray(),
            work => work.GetProperty("workId").GetString() == WorkId);
        Assert.True(bobCatalog.GetProperty("inLibrary").GetBoolean());
        Assert.Equal(JsonValueKind.Null, bobCatalog.GetProperty("readingState").ValueKind);

        using var noMembership = api.CreateClient("Charlie");
        using var hidden = await noMembership.GetAsync($"{ReadingPath}/{WorkId}", Ct);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);

        using var removeLibrary = await api.Client.DeleteAsync($"{ReadingPath}/{WorkId}/library", Ct);
        Assert.Equal(HttpStatusCode.NoContent, removeLibrary.StatusCode);
        var remaining = Assert.Single(await GetEntriesAsync(api.Client, "history"));
        Assert.Null(remaining.AddedToLibraryAt);
        Assert.Equal(ReadingState.Read, remaining.ReadingState);
        var historyOnly = await GetDetailsAsync(api.Client, WorkId);
        Assert.False(historyOnly.InLibrary);
        Assert.Equal((ReadingState?)ReadingState.Read, historyOnly.ReadingState);
        Assert.Equal("Alice", historyOnly.ReviewComment);
        Assert.Equal("https://example.test/alice.jpg", historyOnly.CoverUrl);
        Assert.Equal(2, (await HistoryDocumentsAsync(api)).Length);

        using var removeHistory = await api.Client.DeleteAsync($"{ReadingPath}/{WorkId}/state", Ct);
        Assert.Equal(HttpStatusCode.NoContent, removeHistory.StatusCode);
        Assert.Empty(await GetEntriesAsync(api.Client, "history"));
        Assert.Equal(bobEntry.CoverUrl, Assert.Single(await HistoryDocumentsAsync(api)).CoverUrl);
        using var repeat = await api.Client.DeleteAsync($"{ReadingPath}/{WorkId}/state", Ct);
        Assert.Equal(HttpStatusCode.NoContent, repeat.StatusCode);
        var bobReadback = Assert.Single(await GetEntriesAsync(bob));
        Assert.Equal((bobEntry.AddedToLibraryAt, bobEntry.ReadingState, bobEntry.CoverUrl),
            (bobReadback.AddedToLibraryAt, bobReadback.ReadingState, bobReadback.CoverUrl));

        using var validMissing = await api.Client.DeleteAsync($"{ReadingPath}/OL404W/library", Ct);
        Assert.Equal(HttpStatusCode.NoContent, validMissing.StatusCode);
        using var invalid = await api.Client.DeleteAsync($"{ReadingPath}/not-a-work/library", Ct);
        Assert.Equal(HttpStatusCode.NotFound, invalid.StatusCode);
    }

    [Fact]
    public async Task RemovingReadingStateClearsReadingMetadataButRetainsLibraryCopy()
    {
        await using var api = new ApiScenario();
        await SeedWorkAsync(api);
        await SaveAsync(api.Client, true, ReadingState.Read, "https://example.test/cover.jpg", 336, EditionFormat.Print, Isbn,
            4.5m, "Keep only the copy", new DateOnly(2026, 1, 2), new DateOnly(2026, 1, 10));

        using var removeState = await api.Client.DeleteAsync($"{ReadingPath}/{WorkId}/state", Ct);
        Assert.Equal(HttpStatusCode.NoContent, removeState.StatusCode);
        var shelfOnly = await GetDetailsAsync(api.Client, WorkId);
        Assert.True(shelfOnly.InLibrary);
        Assert.Null(shelfOnly.ReadingState);
        Assert.Null(shelfOnly.Rating);
        Assert.Null(shelfOnly.ReviewComment);
        Assert.Null(shelfOnly.StartDate);
        Assert.Null(shelfOnly.FinishDate);
        Assert.Equal(((string?)"https://example.test/cover.jpg", (int?)336, (EditionFormat?)EditionFormat.Print, (string?)Isbn),
            (shelfOnly.CoverUrl, shelfOnly.PageCount, shelfOnly.Format, shelfOnly.Isbn));
        var remaining = Assert.Single(await GetEntriesAsync(api.Client));
        Assert.NotNull(remaining.AddedToLibraryAt);
        Assert.Null(remaining.ReadingState);
        Assert.Single(await HistoryDocumentsAsync(api));

        using var removeLibrary = await api.Client.DeleteAsync($"{ReadingPath}/{WorkId}/library", Ct);
        Assert.Equal(HttpStatusCode.NoContent, removeLibrary.StatusCode);
        Assert.Empty(await HistoryDocumentsAsync(api));
    }

    [Fact]
    public async Task StateAndReviewUpdatesReturnNotFoundWithoutReadingMembership()
    {
        await using var api = new ApiScenario();
        await SeedWorkAsync(api);
        await SaveAsync(api.Client, true, null, "https://example.test/shelf.jpg", 336, EditionFormat.Print, Isbn);

        using var state = await api.Client.PutAsJsonAsync($"{ReadingPath}/{WorkId}", new { state = ReadingState.Read }, Ct);
        Assert.Equal(HttpStatusCode.NotFound, state.StatusCode);
        using var review = await api.Client.PutAsJsonAsync($"{ReadingPath}/{WorkId}/review", new { rating = 4m }, Ct);
        Assert.Equal(HttpStatusCode.NotFound, review.StatusCode);
        var details = await GetDetailsAsync(api.Client, WorkId);
        Assert.True(details.InLibrary);
        Assert.Null(details.ReadingState);
        Assert.Null(details.Rating);
    }

    [Fact]
    public async Task ConcurrentMembershipCreatesLeaveOneOwnerDocument()
    {
        await using var api = new ApiScenario();
        await SeedWorkAsync(api);

        var writes = await Task.WhenAll(
            SaveResponseAsync(api.Client, true, null, "https://example.test/one.jpg", 336),
            SaveResponseAsync(api.Client, false, ReadingState.Read, "https://example.test/two.jpg", 337));
        Assert.Single(writes, response => response.StatusCode == HttpStatusCode.Created);
        Assert.All(writes, response => Assert.Contains(response.StatusCode,
            new[] { HttpStatusCode.OK, HttpStatusCode.Created, HttpStatusCode.Conflict }));
        var librarySaved = writes[0].StatusCode != HttpStatusCode.Conflict;
        var historySaved = writes[1].StatusCode != HttpStatusCode.Conflict;
        foreach (var response in writes) response.Dispose();

        var entries = await GetEntriesAsync(api.Client, librarySaved ? "library" : "history");
        var entry = Assert.Single(entries);
        Assert.Equal(librarySaved, entry.AddedToLibraryAt is not null);
        Assert.Equal(historySaved ? ReadingState.Read : (ReadingState?)null, entry.ReadingState);
        Assert.Single(await HistoryDocumentsAsync(api));
    }

    [Fact]
    public async Task CatalogBrowsePaginatesByProviderOffsetAndReturnsWorkMembershipFlags()
    {
        await using var api = new ApiScenario();
        api.Catalog.EditionPages = [[EditionId, "OL100004M"], ["OL100005M"], ["OL100002M"]];
        await SeedWorkAsync(api);
        await SaveAsync(api.Client, true, null);
        await SaveAsync(api.Client, false, ReadingState.Read, expected: HttpStatusCode.OK);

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
    public async Task UnifiedWorkDetailsReturnTheSavedCopyAndAllStoredEditions()
    {
        await using var api = new ApiScenario(Title);
        api.Catalog.EditionPages = [[EditionId], ["OL100004M"]];
        await SaveAsync(api.Client, true, null, "https://example.test/cover.jpg", 336, EditionFormat.Print, Isbn);

        var details = await GetDetailsAsync(api.Client, WorkId);
        Assert.Equal(WorkId, details.Work.WorkId);
        Assert.Equal(Title, details.Work.Title);
        Assert.Equal(Author, Assert.Single(details.Work.Authors));
        Assert.Equal((true, (ReadingState?)null, (string?)"https://example.test/cover.jpg", (int?)336, (EditionFormat?)EditionFormat.Print, (string?)Isbn),
            (details.InLibrary, details.ReadingState, details.CoverUrl, details.PageCount, details.Format, details.Isbn));
        Assert.Equal([EditionId, "OL100004M"], details.Editions.Select(edition => edition.EditionId));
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
        var search = await GetJsonAsync(client, $"/api/catalog/search?q={Uri.EscapeDataString(FormattedIsbn10)}");
        Assert.Contains(search.EnumerateArray(), work => work.GetProperty("workId").GetString() == WorkId);
        var first = await GetJsonAsync(client, $"/api/catalog/works/{WorkId}/editions");
        Assert.Equal(1, first.GetProperty("nextOffset").GetInt32());
        var second = await GetJsonAsync(client, $"/api/catalog/works/{WorkId}/editions?offset=1");
        Assert.Equal("OL100002M", Assert.Single(second.GetProperty("editions").EnumerateArray()).GetProperty("editionId").GetString());
        var after = await api.Store.Maintenance.SendAsync(new GetStatisticsOperation(), Ct);
        Assert.Equal(0, after.CountOfDocuments);
        Assert.Equal(before.Indexes.Select(index => index.Name).Order(), after.Indexes.Select(index => index.Name).Order());

        using var save = await SaveResponseAsync(client, true, markRead ? ReadingState.Read : null, editionId: EditionId, pageCount: 336);
        Assert.Equal(HttpStatusCode.Created, save.StatusCode);
        var detail = await GetDetailsAsync(client, WorkId);
        Assert.Equal(336, detail.PageCount);
        Assert.Null(detail.Isbn);
        using var verify = api.Store.OpenAsyncSession();
        var editions = await verify.Advanced.LoadStartingWithAsync<LibraryEdition>("LibraryEditions/", token: Ct);
        Assert.Equal([EditionId, "OL100002M", "OL100004M", "OL100008M"], editions.Select(e => e.EditionId).Order(StringComparer.Ordinal));
        Assert.All(editions, e => Assert.Equal(WorkId, e.WorkId));
        var edition = Assert.Single(editions, e => e.EditionId == EditionId);
        Assert.Equal((WorkId, EditionId, (int?)300), (edition.WorkId, edition.EditionId, edition.PageCount));
        var work = await verify.LoadAsync<LibraryBook>(LibraryBook.DocumentId(WorkId), Ct);
        Assert.True(work.EditionsImported);
        Assert.False(detail.Work.EditionsImported);

        using var repeat = await SaveResponseAsync(client, true, markRead ? ReadingState.Read : null, editionId: EditionId, pageCount: 336);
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
        using var response = await SaveResponseAsync(api.Client, true, null, editionId: editionId, pageCount: 336);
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

        using var response = await SaveResponseAsync(api.Client, true, null);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains(api.Catalog.Requests, uri => uri.Query == "?limit=100&offset=1");
        Assert.Equal(0, await DocumentCountAsync(api));
    }

    [Fact]
    public async Task PartialWorkIsCompletedOnSaveWithoutReplacingCatalogRecords()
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
        using var failed = await SaveResponseAsync(api.Client, true, null);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        using (var verify = api.Store.OpenAsyncSession())
        {
            Assert.False((await verify.LoadAsync<LibraryBook>(LibraryBook.DocumentId(WorkId), Ct)).EditionsImported);
            Assert.Equal(2, await DocumentCountAsync(api));
        }

        api.Catalog.FailEditionOffset = null;
        await SaveAsync(api.Client, true, null);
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

        using var search = await api.Client.GetAsync($"/api/catalog/search?q={Uri.EscapeDataString(FormattedIsbn10)}", Ct);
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
    public async Task UnifiedCreateRequiresMembershipAndRejectsReadingMetadataWithoutState()
    {
        await using var api = new ApiScenario();
        using var missingMembership = await api.Client.PostAsJsonAsync(ReadingPath, new { workId = WorkId, state = (ReadingState?)null }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, missingMembership.StatusCode);
        using var metadataWithoutState = await api.Client.PostAsJsonAsync(ReadingPath, new
        {
            workId = WorkId,
            inLibrary = false,
            state = (ReadingState?)null,
            rating = 4m
        }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, metadataWithoutState.StatusCode);
        using var invalidState = await api.Client.PostAsJsonAsync(ReadingPath, new { workId = WorkId, inLibrary = false, state = "Finished" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalidState.StatusCode);
        using var integerState = await api.Client.PostAsJsonAsync(ReadingPath, new { workId = WorkId, inLibrary = false, state = 1 }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, integerState.StatusCode);
        Assert.Empty(api.Catalog.Requests);
        Assert.Empty(await HistoryDocumentsAsync(api));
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

    private static async Task SaveAsync(HttpClient client, bool inLibrary, ReadingState? state,
        string? coverUrl = null, int? pageCount = null, EditionFormat? format = null, string? isbn = null,
        decimal? rating = null, string? reviewComment = null, DateOnly? startDate = null, DateOnly? finishDate = null,
        string? editionId = null, HttpStatusCode expected = HttpStatusCode.Created)
    {
        using var response = await SaveResponseAsync(client, inLibrary, state, coverUrl, pageCount, format, isbn,
            rating, reviewComment, startDate, finishDate, editionId);
        Assert.Equal(expected, response.StatusCode);
    }

    private static Task<HttpResponseMessage> SaveResponseAsync(HttpClient client, bool inLibrary, ReadingState? state,
        string? coverUrl = null, int? pageCount = null, EditionFormat? format = null, string? isbn = null,
        decimal? rating = null, string? reviewComment = null, DateOnly? startDate = null, DateOnly? finishDate = null,
        string? editionId = null)
    {
        var body = new Dictionary<string, object?>
        {
            ["workId"] = WorkId,
            ["inLibrary"] = inLibrary,
            ["state"] = state
        };
        if (coverUrl is not null) body["coverUrl"] = coverUrl;
        if (pageCount is not null) body["pageCount"] = pageCount;
        if (format is not null) body["format"] = format;
        if (isbn is not null) body["isbn"] = isbn;
        if (rating is not null) body["rating"] = rating;
        if (reviewComment is not null) body["reviewComment"] = reviewComment;
        if (startDate is not null) body["startDate"] = startDate;
        if (finishDate is not null) body["finishDate"] = finishDate;
        if (editionId is not null) body["editionId"] = editionId;
        return client.PostAsJsonAsync(ReadingPath, body, Ct);
    }

    private static async Task<BookGalleryEntry[]> GetEntriesAsync(HttpClient client, string view = "library")
    {
        using var response = await client.GetAsync($"{ReadingPath}?view={view}", Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = Assert.IsType<BookGalleryPage>(await response.Content.ReadFromJsonAsync<BookGalleryPage>(Ct));
        return page.Items.ToArray();
    }

    private static async Task<BookDetails> GetDetailsAsync(HttpClient client, string workId)
    {
        using var response = await client.GetAsync($"{ReadingPath}/{workId}", Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return Assert.IsType<BookDetails>(await response.Content.ReadFromJsonAsync<BookDetails>(Ct));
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

    private static async Task<ReadingHistoryEntry[]> HistoryDocumentsAsync(ApiScenario api)
    {
        using var session = api.Store.OpenAsyncSession();
        return (await session.Advanced.LoadStartingWithAsync<ReadingHistoryEntry>("ReadingHistoryEntries/", token: Ct)).ToArray();
    }

    private static async Task<long> DocumentCountAsync(ApiScenario api) =>
        (await api.Store.Maintenance.SendAsync(new GetStatisticsOperation(), Ct)).CountOfDocuments;
}
