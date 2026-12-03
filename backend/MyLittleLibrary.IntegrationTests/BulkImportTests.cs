using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Raven.Client.Documents.Operations;
using Raven.Client.Exceptions;
using Xunit;

namespace MyLittleLibrary.IntegrationTests;

public sealed class BulkImportTests
{
    private const string BooksPath = "/api/library/books";
    private const string ReadPath = "/api/reading-history/books";
    private const string BulkPath = "/api/library/bulk-import";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task BulkImportDateSchemaExposesNullableDates()
    {
        await using var api = new ApiScenario();
        using var response = await api.Client.GetAsync("/swagger/v1/swagger.json", Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var actual = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        var actualProperties = actual.RootElement.GetProperty("components").GetProperty("schemas").GetProperty("BulkImportRow").GetProperty("properties");
        foreach (var name in new[] { "startDate", "finishDate" })
        {
            var property = actualProperties.GetProperty(name);
            Assert.Equal("string", property.GetProperty("type").GetString());
            Assert.Equal("date", property.GetProperty("format").GetString());
            Assert.True(property.GetProperty("nullable").GetBoolean());
        }
    }

    [Fact]
    public async Task BulkImportMatchesBothIsbnFormsSkipsMembershipsDeduplicatesAndPreservesRatings()
    {
        await using var api = new ApiScenario();
        await SeedCatalogAsync(api);

        using (var add = await api.Client.PostAsJsonAsync(BooksPath, new { workId = "OL20000W", editionId = "OL200002M" }, Ct))
            Assert.Equal(HttpStatusCode.Created, add.StatusCode);
        using (var read = await api.Client.PostAsJsonAsync(ReadPath,
            new { workId = "OL20000W", editionId = "OL200002M", state = (ReadingState?)ReadingState.Read, rating = 4.5m }, Ct))
            Assert.Equal(HttpStatusCode.NoContent, read.StatusCode);
        using (var readOnly = await api.Client.PostAsJsonAsync(ReadPath,
            new { workId = "OL20000W", editionId = "OL200003M", state = (ReadingState?)ReadingState.Read, rating = 2m }, Ct))
            Assert.Equal(HttpStatusCode.NoContent, readOnly.StatusCode);

        using var response = await api.Client.PostAsJsonAsync(BulkPath, new
        {
            rows = new[]
            {
                new { isbn = "9780547928227", isOwned = true, isRead = true, state = (ReadingState?)ReadingState.Read, rating = (decimal?)1 }, // both memberships
                new { isbn = "9780553386790", isOwned = true, isRead = true, state = (ReadingState?)ReadingState.Read, rating = (decimal?)1 }, // read only
                new { isbn = "9781000000009", isOwned = true, isRead = true, state = (ReadingState?)ReadingState.Read, rating = (decimal?)3.5 }, // stored ISBN-10
                new { isbn = "9784000000000", isOwned = true, isRead = false, state = (ReadingState?)null, rating = (decimal?)null }, // stored ISBN-13
                new { isbn = "9784000000000", isOwned = true, isRead = true, state = (ReadingState?)ReadingState.Read, rating = (decimal?)5 }, // duplicate
                new { isbn = "9782000000006", isOwned = true, isRead = false, state = (ReadingState?)null, rating = (decimal?)null }, // missing work
                new { isbn = "9783000000003", isOwned = true, isRead = false, state = (ReadingState?)null, rating = (decimal?)null }, // ambiguous
                new { isbn = "9786000000004", isOwned = true, isRead = false, state = (ReadingState?)null, rating = (decimal?)null } // not stored
            }
        }, Ct);
        var body = await ReadAsync<BulkImportResponse>(response, HttpStatusCode.OK);

        Assert.Equal(
            new[] { "existing", "existing", "markedRead", "added", "existing", "needsLookup", "failed", "needsLookup" },
            body.Results.Select(result => result.Status));
        Assert.Null(body.Results[5].Message);
        Assert.Contains("one stored edition", body.Results[6].Message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(body.Results[7].Message);
        Assert.Empty(api.Catalog.Requests);

        var ownerKey = await OwnerKeyAsync(api);
        using (var session = api.Store.OpenAsyncSession())
        {
            var newRead = await session.LoadAsync<ReadingHistoryEntry>(
                ReadingHistoryEntry.DocumentId(ownerKey, "OL200001M"), Ct);
            Assert.NotNull(newRead);
            Assert.Equal(ReadingState.Read, newRead!.State);
            Assert.Equal(DateOnly.FromDateTime(DateTime.UtcNow), newRead.FinishDate);
            Assert.Equal(3.5m, newRead!.Rating);

            var preserved = await session.LoadAsync<ReadingHistoryEntry>(
                ReadingHistoryEntry.DocumentId(ownerKey, "OL200002M"), Ct);
            Assert.NotNull(preserved);
            Assert.Equal(ReadingState.Read, preserved!.State);
            Assert.Equal(4.5m, preserved!.Rating);

            var added = await session.LoadAsync<LibraryEntry>(
                LibraryEntry.DocumentId(ownerKey, "OL200004M"), Ct);
            Assert.NotNull(added);
            Assert.Null(await session.LoadAsync<ReadingHistoryEntry>(
                ReadingHistoryEntry.DocumentId(ownerKey, "OL200004M"), Ct));
        }
        Assert.Equal(16, await DocumentCountAsync(api)); // 10 catalog documents + 6 owner entries.
    }

    [Fact]
    public async Task BulkImportMembershipsAreOwnerScopedAndDoNotCallOpenLibrary()
    {
        await using var api = new ApiScenario();
        await SeedCatalogAsync(api);
        using (var add = await api.Client.PostAsJsonAsync(BooksPath, new { workId = "OL20000W", editionId = "OL200002M" }, Ct))
            Assert.Equal(HttpStatusCode.Created, add.StatusCode);
        using (var read = await api.Client.PostAsJsonAsync(ReadPath,
            new { workId = "OL20000W", editionId = "OL200003M", state = (ReadingState?)ReadingState.Read, rating = 4m }, Ct))
            Assert.Equal(HttpStatusCode.NoContent, read.StatusCode);

        using var other = api.CreateClient("another-reader");
        using var response = await other.PostAsJsonAsync(BulkPath, new
        {
            rows = new[]
            {
                new { isbn = "9780547928227", isOwned = true, isRead = false, state = (ReadingState?)null, rating = (decimal?)null },
                new { isbn = "9780553386790", isOwned = true, isRead = true, state = (ReadingState?)ReadingState.Read, rating = (decimal?)1.5 }
            }
        }, Ct);
        var body = await ReadAsync<BulkImportResponse>(response, HttpStatusCode.OK);

        Assert.Equal(new[] { "added", "markedRead" }, body.Results.Select(result => result.Status));
        Assert.Empty(api.Catalog.Requests);
        using (var shelf = await other.GetAsync(BooksPath, Ct))
        {
            var books = await ReadAsync<GalleryBook[]>(shelf, HttpStatusCode.OK);
            Assert.Equal(new[] { "OL200002M", "OL200003M" }, books.Select(book => book.EditionId).Order());
        }
        using (var readBooks = await other.GetAsync(ReadPath, Ct))
        {
            var books = await ReadAsync<ReadGalleryBook[]>(readBooks, HttpStatusCode.OK);
            var book = Assert.Single(books);
            Assert.Equal(("OL200003M", ReadingState.Read, (decimal?)1.5m), (book.EditionId, book.State, book.Rating));
        }
    }

    [Fact]
    public async Task BulkImportHonorsOwnershipForReadOnlyAndUnreadRows()
    {
        await using var api = new ApiScenario();
        await SeedCatalogAsync(api);

        using (var add = await api.Client.PostAsJsonAsync(BooksPath,
            new { workId = "OL20000W", editionId = "OL200002M" }, Ct))
            Assert.Equal(HttpStatusCode.Created, add.StatusCode);
        using (var read = await api.Client.PostAsJsonAsync(ReadPath,
            new { workId = "OL20000W", editionId = "OL200003M", state = (ReadingState?)ReadingState.Read, rating = 2m }, Ct))
            Assert.Equal(HttpStatusCode.NoContent, read.StatusCode);

        using var response = await api.Client.PostAsJsonAsync(BulkPath, new
        {
            rows = new[]
            {
                new { isbn = "9781000000009", isOwned = false, isRead = true, state = (ReadingState?)ReadingState.Read, rating = (decimal?)4.5 },
                new { isbn = "9781000000009", isOwned = true, isRead = false, state = (ReadingState?)null, rating = (decimal?)null }, // duplicate after read-only write
                new { isbn = "9784000000000", isOwned = false, isRead = false, state = (ReadingState?)null, rating = (decimal?)null },
                new { isbn = "9784000000000", isOwned = true, isRead = false, state = (ReadingState?)null, rating = (decimal?)null }, // no-write duplicate remains eligible
                new { isbn = "9780547928227", isOwned = false, isRead = true, state = (ReadingState?)ReadingState.Read, rating = (decimal?)1 }, // existing library entry
                new { isbn = "9780553386790", isOwned = false, isRead = true, state = (ReadingState?)ReadingState.Read, rating = (decimal?)1 } // existing read entry
            }
        }, Ct);
        var body = await ReadAsync<BulkImportResponse>(response, HttpStatusCode.OK);

        Assert.Equal(
            new[] { "readOnly", "existing", "notOwned", "added", "existing", "existing" },
            body.Results.Select(result => result.Status));
        Assert.Empty(api.Catalog.Requests);

        var ownerKey = await OwnerKeyAsync(api);
        using (var session = api.Store.OpenAsyncSession())
        {
            var readOnly = await session.LoadAsync<ReadingHistoryEntry>(
                ReadingHistoryEntry.DocumentId(ownerKey, "OL200001M"), Ct);
            Assert.NotNull(readOnly);
            Assert.Equal(ReadingState.Read, readOnly!.State);
            Assert.Equal(DateOnly.FromDateTime(DateTime.UtcNow), readOnly.FinishDate);
            Assert.Equal(4.5m, readOnly!.Rating);
            Assert.Null(await session.LoadAsync<LibraryEntry>(
                LibraryEntry.DocumentId(ownerKey, "OL200001M"), Ct));
            Assert.Null(await session.LoadAsync<ReadingHistoryEntry>(
                ReadingHistoryEntry.DocumentId(ownerKey, "OL200004M"), Ct));
            Assert.NotNull(await session.LoadAsync<LibraryEntry>(
                LibraryEntry.DocumentId(ownerKey, "OL200004M"), Ct));

            var existingRead = await session.LoadAsync<ReadingHistoryEntry>(
                ReadingHistoryEntry.DocumentId(ownerKey, "OL200003M"), Ct);
            Assert.NotNull(existingRead);
            Assert.Equal(ReadingState.Read, existingRead!.State);
            Assert.Equal(2m, existingRead!.Rating);
        }
        Assert.Equal(14, await DocumentCountAsync(api)); // 10 catalog documents + 4 owner entries.
    }

    [Fact]
    public async Task BulkImportPersistsStoryGraphReadingStatesIncludingPausedMapping()
    {
        await using var api = new ApiScenario();
        await SeedCatalogAsync(api);

        using var response = await api.Client.PostAsJsonAsync(BulkPath, new
        {
            rows = new[]
            {
                new { isbn = "9781000000009", isOwned = true, isRead = false, state = (ReadingState?)ReadingState.DidNotFinish, rating = (decimal?)3 },
                new { isbn = "9784000000000", isOwned = true, isRead = false, state = (ReadingState?)ReadingState.CurrentlyReading, rating = (decimal?)null },
                new { isbn = "9780547928227", isOwned = true, isRead = false, state = (ReadingState?)ReadingState.ToBeRead, rating = (decimal?)null },
                new { isbn = "9780553386790", isOwned = true, isRead = false, state = (ReadingState?)ReadingState.CurrentlyReading, rating = (decimal?)null }
            }
        }, Ct);
        var body = await ReadAsync<BulkImportResponse>(response, HttpStatusCode.OK);
        Assert.Equal(new[] { "added", "added", "added", "added" }, body.Results.Select(result => result.Status));

        var ownerKey = await OwnerKeyAsync(api);
        using var session = api.Store.OpenAsyncSession();
        var entries = await session.LoadAsync<ReadingHistoryEntry>(new[]
        {
            ReadingHistoryEntry.DocumentId(ownerKey, "OL200001M"), ReadingHistoryEntry.DocumentId(ownerKey, "OL200004M"),
            ReadingHistoryEntry.DocumentId(ownerKey, "OL200002M"), ReadingHistoryEntry.DocumentId(ownerKey, "OL200003M")
        }, Ct);
        Assert.Equal(ReadingState.DidNotFinish, entries[ReadingHistoryEntry.DocumentId(ownerKey, "OL200001M")]!.State);
        Assert.Equal(ReadingState.CurrentlyReading, entries[ReadingHistoryEntry.DocumentId(ownerKey, "OL200004M")]!.State);
        Assert.Equal(ReadingState.ToBeRead, entries[ReadingHistoryEntry.DocumentId(ownerKey, "OL200002M")]!.State);
        Assert.Equal(ReadingState.CurrentlyReading, entries[ReadingHistoryEntry.DocumentId(ownerKey, "OL200003M")]!.State);
    }

    [Fact]
    public async Task BulkImportPersistsDatesForOwnedAndUnownedReadRows()
    {
        await using var api = new ApiScenario();
        await SeedCatalogAsync(api);
        var unownedStart = new DateOnly(2026, 1, 10);
        var unownedFinish = new DateOnly(2026, 1, 20);
        var ownedFinish = new DateOnly(2026, 2, 10);

        using var response = await api.Client.PostAsJsonAsync(BulkPath, new
        {
            rows = new[]
            {
                new { isbn = "9781000000009", isOwned = false, isRead = true, state = (ReadingState?)ReadingState.Read, rating = (decimal?)4.5, startDate = (DateOnly?)unownedStart, finishDate = unownedFinish },
                new { isbn = "9784000000000", isOwned = true, isRead = true, state = (ReadingState?)ReadingState.Read, rating = (decimal?)3, startDate = (DateOnly?)null, finishDate = ownedFinish }
            }
        }, Ct);
        var body = await ReadAsync<BulkImportResponse>(response, HttpStatusCode.OK);

        Assert.Equal(new[] { "readOnly", "markedRead" }, body.Results.Select(result => result.Status));
        var ownerKey = await OwnerKeyAsync(api);
        using var session = api.Store.OpenAsyncSession();
        var unownedRead = await session.LoadAsync<ReadingHistoryEntry>(
            ReadingHistoryEntry.DocumentId(ownerKey, "OL200001M"), Ct);
        Assert.NotNull(unownedRead);
        Assert.Equal((unownedStart, unownedFinish), (unownedRead!.StartDate, unownedRead.FinishDate));
        Assert.Null(await session.LoadAsync<LibraryEntry>(
            LibraryEntry.DocumentId(ownerKey, "OL200001M"), Ct));

        var ownedRead = await session.LoadAsync<ReadingHistoryEntry>(
            ReadingHistoryEntry.DocumentId(ownerKey, "OL200004M"), Ct);
        Assert.NotNull(ownedRead);
        Assert.Equal(((DateOnly?)null, (DateOnly?)ownedFinish), (ownedRead!.StartDate, ownedRead.FinishDate));
        Assert.NotNull(await session.LoadAsync<LibraryEntry>(
            LibraryEntry.DocumentId(ownerKey, "OL200004M"), Ct));
    }

    [Fact]
    public async Task BulkImportRejectsReversedDatesPerRow()
    {
        await using var api = new ApiScenario();
        await SeedCatalogAsync(api);
        var startDate = new DateOnly(2026, 3, 20);
        var finishDate = new DateOnly(2026, 3, 10);

        using var response = await api.Client.PostAsJsonAsync(BulkPath, new
        {
            rows = new[]
            {
                new { isbn = "9781000000009", isOwned = true, isRead = true, state = (ReadingState?)ReadingState.Read, rating = (decimal?)4, startDate = (DateOnly?)startDate, finishDate = (DateOnly?)finishDate },
                new { isbn = "9784000000000", isOwned = true, isRead = false, state = (ReadingState?)null, rating = (decimal?)null, startDate = (DateOnly?)null, finishDate = (DateOnly?)null }
            }
        }, Ct);
        var body = await ReadAsync<BulkImportResponse>(response, HttpStatusCode.OK);

        Assert.Equal(new[] { "failed", "added" }, body.Results.Select(result => result.Status));
        Assert.Contains("finish date", body.Results[0].Message, StringComparison.OrdinalIgnoreCase);
        var ownerKey = await OwnerKeyAsync(api);
        using var session = api.Store.OpenAsyncSession();
        Assert.Null(await session.LoadAsync<LibraryEntry>(
            LibraryEntry.DocumentId(ownerKey, "OL200001M"), Ct));
        Assert.Null(await session.LoadAsync<ReadingHistoryEntry>(
            ReadingHistoryEntry.DocumentId(ownerKey, "OL200001M"), Ct));
        Assert.NotNull(await session.LoadAsync<LibraryEntry>(
            LibraryEntry.DocumentId(ownerKey, "OL200004M"), Ct));
    }

    [Fact]
    public async Task BulkImportRequiresMappedStateField()
    {
        await using var api = new ApiScenario();
        using var response = await api.Client.PostAsJsonAsync(BulkPath, new
        {
            rows = new[] { new { isbn = "9786000000004", isOwned = true, isRead = false, rating = (decimal?)null } }
        }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, await DocumentCountAsync(api));
    }

    [Fact]
    public async Task BulkImportRequiresOwnershipField()
    {
        await using var api = new ApiScenario();
        using var response = await api.Client.PostAsJsonAsync(BulkPath, new
        {
            rows = new[] { new { isbn = "9786000000004", isRead = false, rating = (decimal?)null } }
        }, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, await DocumentCountAsync(api));
        Assert.Empty(api.Catalog.Requests);
    }

    [Fact]
    public async Task DuplicateMissingIsbnsRemainEligibleForLookup()
    {
        await using var api = new ApiScenario();
        using var response = await api.Client.PostAsJsonAsync(BulkPath, new
        {
            rows = new[]
            {
                new { isbn = "9786000000004", isOwned = true, isRead = false, state = (ReadingState?)null, rating = (decimal?)null },
                new { isbn = "9786000000004", isOwned = true, isRead = true, state = (ReadingState?)ReadingState.Read, rating = (decimal?)5 }
            }
        }, Ct);
        var body = await ReadAsync<BulkImportResponse>(response, HttpStatusCode.OK);
        Assert.Equal(new[] { "needsLookup", "needsLookup" }, body.Results.Select(result => result.Status));
        Assert.Empty(api.Catalog.Requests);
    }

    [Fact]
    public async Task CreateOnlyEntriesRejectConcurrentOverwrite()
    {
        await using var api = new ApiScenario();
        const string id = "ReadingHistoryEntries/owner/OL200001M";
        using var first = api.Store.OpenAsyncSession();
        using var second = api.Store.OpenAsyncSession();
        Assert.Null(await first.LoadAsync<ReadingHistoryEntry>(id, Ct));
        Assert.Null(await second.LoadAsync<ReadingHistoryEntry>(id, Ct));
        await first.StoreAsync(new ReadingHistoryEntry { OwnerKey = "owner", WorkId = "OL20000W", EditionId = "OL200001M", State = ReadingState.Read, Rating = 4 }, string.Empty, id, Ct);
        await second.StoreAsync(new ReadingHistoryEntry { OwnerKey = "owner", WorkId = "OL20000W", EditionId = "OL200001M", State = ReadingState.Read, Rating = 1 }, string.Empty, id, Ct);
        await first.SaveChangesAsync(Ct);
        await Assert.ThrowsAsync<ConcurrencyException>(() => second.SaveChangesAsync(Ct));
        using var verify = api.Store.OpenAsyncSession();
        Assert.Equal(4, (await verify.LoadAsync<ReadingHistoryEntry>(id, Ct))!.Rating);
    }

    [Fact]
    public async Task BulkImportRejectsNonAsciiIsbnDigits()
    {
        await using var api = new ApiScenario();
        using var response = await api.Client.PostAsJsonAsync(BulkPath, new
        {
            rows = new[] { new { isbn = "978٦547928227", isOwned = true, isRead = false, state = (ReadingState?)null, rating = (decimal?)null } }
        }, Ct);
        var body = await ReadAsync<BulkImportResponse>(response, HttpStatusCode.OK);
        Assert.Equal("failed", Assert.Single(body.Results).Status);
        Assert.Empty(api.Catalog.Requests);
    }

    private static async Task SeedCatalogAsync(ApiScenario api)
    {
        using var session = api.Store.OpenAsyncSession();
        await session.StoreAsync(new LibraryBook
        {
            WorkId = "OL20000W", Title = "Bulk work", Authors = ["Author"], Subjects = [], Series = []
        }, string.Empty, LibraryBook.DocumentId("OL20000W"), Ct);
        await session.StoreAsync(new LibraryBook
        {
            WorkId = "OL20001W", Title = "Second bulk work", Authors = ["Author"], Subjects = [], Series = []
        }, string.Empty, LibraryBook.DocumentId("OL20001W"), Ct);
        await session.StoreAsync(new LibraryBook
        {
            WorkId = "OL20002W", Title = "Ambiguous bulk work", Authors = ["Author"], Subjects = [], Series = []
        }, string.Empty, LibraryBook.DocumentId("OL20002W"), Ct);
        await session.StoreAsync(new LibraryEdition
        {
            EditionId = "OL200001M", WorkId = "OL20000W", Title = "ISBN-10 edition", Publishers = [], Format = EditionFormat.Print,
            Isbn10 = ["1000000001"], Isbn13 = []
        }, string.Empty, LibraryEdition.DocumentId("OL200001M"), Ct);
        await session.StoreAsync(new LibraryEdition
        {
            EditionId = "OL200002M", WorkId = "OL20000W", Title = "Both-membership edition", Publishers = [], Format = EditionFormat.Print,
            Isbn10 = ["054792822X"], Isbn13 = ["9780547928227"]
        }, string.Empty, LibraryEdition.DocumentId("OL200002M"), Ct);
        await session.StoreAsync(new LibraryEdition
        {
            EditionId = "OL200003M", WorkId = "OL20000W", Title = "Read-only edition", Publishers = [], Format = EditionFormat.Print,
            Isbn10 = [], Isbn13 = ["9780553386790"]
        }, string.Empty, LibraryEdition.DocumentId("OL200003M"), Ct);
        await session.StoreAsync(new LibraryEdition
        {
            EditionId = "OL200004M", WorkId = "OL20000W", Title = "New edition", Publishers = [], Format = EditionFormat.Print,
            Isbn10 = [], Isbn13 = ["9784000000000"]
        }, string.Empty, LibraryEdition.DocumentId("OL200004M"), Ct);
        await session.StoreAsync(new LibraryEdition
        {
            EditionId = "OL200005M", WorkId = "OL29999W", Title = "Missing work edition", Publishers = [], Format = EditionFormat.Print,
            Isbn10 = [], Isbn13 = ["9782000000006"]
        }, string.Empty, LibraryEdition.DocumentId("OL200005M"), Ct);
        await session.StoreAsync(new LibraryEdition
        {
            EditionId = "OL200006M", WorkId = "OL20001W", Title = "Ambiguous one", Publishers = [], Format = EditionFormat.Print,
            Isbn10 = [], Isbn13 = ["9783000000003"]
        }, string.Empty, LibraryEdition.DocumentId("OL200006M"), Ct);
        await session.StoreAsync(new LibraryEdition
        {
            EditionId = "OL200007M", WorkId = "OL20002W", Title = "Ambiguous two", Publishers = [], Format = EditionFormat.Print,
            Isbn10 = [], Isbn13 = ["9783000000003"]
        }, string.Empty, LibraryEdition.DocumentId("OL200007M"), Ct);
        await session.SaveChangesAsync(Ct);
    }

    private static async Task<string> OwnerKeyAsync(ApiScenario api)
    {
        using var session = api.Store.OpenAsyncSession();
        var entries = await session.Advanced.LoadStartingWithAsync<LibraryEntry>("LibraryEntries/", token: Ct);
        var entry = entries.FirstOrDefault();
        Assert.NotNull(entry);
        return entry!.OwnerKey;
    }

    private static async Task<long> DocumentCountAsync(ApiScenario api) =>
        (await api.Store.Maintenance.SendAsync(new GetStatisticsOperation(), Ct)).CountOfDocuments;

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, HttpStatusCode expected)
    {
        Assert.Equal(expected, response.StatusCode);
        return Assert.IsType<T>(await response.Content.ReadFromJsonAsync<T>(Ct));
    }
}
