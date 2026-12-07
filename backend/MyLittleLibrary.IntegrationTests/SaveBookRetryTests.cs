using System.Net;
using System.Net.Http.Json;
using Raven.Client.Documents.Commands.Batches;
using Xunit;

namespace MyLittleLibrary.IntegrationTests;

public sealed class SaveBookRetryTests
{
    private const string WorkId = "OL10000W";
    private const string ReadingPath = "/api/reading-history/books";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OptimisticRetryReusesFetchedProviderMetadata()
    {
        await using var api = new ApiScenario();
        api.Catalog.EditionPages = [["OL100002M"], ["OL100004M"]];
        const string guardId = "LibraryBooks/OL20000W";
        string? wrongChangeVector;
        using (var seed = api.Store.OpenAsyncSession())
        {
            var guard = new LibraryBook { WorkId = "OL20000W", Title = "Guard", Authors = [], Subjects = [], Series = [] };
            var other = new LibraryBook { WorkId = "OL20001W", Title = "Other work", Authors = [], Subjects = [], Series = [] };
            await seed.StoreAsync(guard, guardId, Ct);
            await seed.StoreAsync(other, LibraryBook.DocumentId(other.WorkId), Ct);
            await seed.SaveChangesAsync(Ct);
            wrongChangeVector = seed.Advanced.GetChangeVectorFor(other);
        }

        var attempts = 0;
        var committedBatches = 0;
        api.Store.OnBeforeStore += (_, args) =>
        {
            if (args.Entity is ReadingHistoryEntry { WorkId: WorkId } && ++attempts == 1)
                args.Session.Defer(new DeleteCommandData(guardId, wrongChangeVector));
        };
        api.Store.GetRequestExecutor().OnSucceedRequest += (_, args) =>
        {
            if (new Uri(args.Url).AbsolutePath.EndsWith("/bulk_docs", StringComparison.Ordinal))
                Interlocked.Increment(ref committedBatches);
        };

        using var response = await api.Client.PostAsJsonAsync(ReadingPath, new
        {
            workId = WorkId,
            inLibrary = true,
            state = (ReadingState?)null,
            editionId = "OL100001M"
        }, Ct);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(2, attempts);
        Assert.Equal(1, committedBatches);
        Assert.Single(api.Catalog.Requests, uri => uri.AbsolutePath == "/search.json");
        Assert.Single(api.Catalog.Requests, uri => uri.AbsolutePath == "/books/OL100001M.json");
        Assert.Equal(["?limit=100&offset=0", "?limit=100&offset=1"], api.Catalog.Requests
            .Where(uri => uri.AbsolutePath == $"/works/{WorkId}/editions.json")
            .Select(uri => uri.Query));

        using var verify = api.Store.OpenAsyncSession();
        var work = await verify.LoadAsync<LibraryBook>(LibraryBook.DocumentId(WorkId), Ct);
        Assert.True(work.EditionsImported);
        Assert.Equal("A description of the work.", work.Description);
        var entry = Assert.Single(await verify.Advanced.LoadStartingWithAsync<ReadingHistoryEntry>("ReadingHistoryEntries/", token: Ct));
        Assert.NotNull(entry.AddedToLibraryAt);
        var editions = await verify.Advanced.LoadStartingWithAsync<LibraryEdition>("LibraryEditions/", token: Ct);
        Assert.Equal(["OL100001M", "OL100002M", "OL100004M"], editions.Select(edition => edition.EditionId).Order(StringComparer.Ordinal));
        Assert.Equal(EditionFormat.Audiobook, Assert.Single(editions, edition => edition.EditionId == "OL100001M").Format);
    }
}
