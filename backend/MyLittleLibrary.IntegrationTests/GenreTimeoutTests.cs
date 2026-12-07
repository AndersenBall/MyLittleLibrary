using System.Net;
using System.Net.Http.Json;
using Xunit;

namespace MyLittleLibrary.IntegrationTests;

public sealed class GenreTimeoutTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkEntryCommitsBeforeBlockedGenreLookupAndReturnsVisibleEntry(bool markRead)
    {
        await using var api = new ApiScenario();
        api.Catalog.IncludeGenres = true;
        api.Catalog.BlockGenreLookup = true;

        using var response = await PostAsync(api, markRead, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(4, await DocumentCountAsync(api));
        var view = markRead ? "history" : "library";
        using var gallery = await api.Client.GetAsync($"/api/reading-history/books?view={view}", Ct);
        gallery.EnsureSuccessStatusCode();
        var page = Assert.IsType<BookGalleryPage>(await gallery.Content.ReadFromJsonAsync<BookGalleryPage>(Ct));
        var entry = Assert.Single(page.Items);
        Assert.Equal(!markRead, entry.AddedToLibraryAt is not null);
        Assert.Equal(markRead ? ReadingState.Read : (ReadingState?)null, entry.ReadingState);

        await api.Catalog.GenreLookupStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
        using (var session = api.Store.OpenAsyncSession())
        {
            var work = await session.LoadAsync<LibraryBook>(LibraryBook.DocumentId(WorkId), TestContext.Current.CancellationToken);
            Assert.NotNull(work);
            Assert.Null(work!.Genres);
        }

        using (var session = api.Store.OpenAsyncSession())
        {
            session.Advanced.Patch<LibraryBook, string>(LibraryBook.DocumentId(WorkId), work => work.Title, "Updated title");
            await session.SaveChangesAsync(Ct);
        }
        api.Catalog.ReleaseGenreLookup.TrySetResult();
        await WaitForGenresAsync(api, ["Fantasy", "Literary"]);
        using var readback = api.Store.OpenAsyncSession();
        Assert.Equal("Updated title", (await readback.LoadAsync<LibraryBook>(LibraryBook.DocumentId(WorkId), Ct))!.Title);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelledWorkRequestDoesNotCancelGenreResolution(bool markRead)
    {
        await using var api = new ApiScenario();
        api.Catalog.IncludeGenres = true;
        api.Catalog.BlockGenreLookup = true;
        using var requestCancellation = new CancellationTokenSource();
        using var response = await PostAsync(api, markRead, requestCancellation.Token);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        requestCancellation.Cancel();

        await api.Catalog.GenreLookupStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
        api.Catalog.ReleaseGenreLookup.TrySetResult();
        await WaitForGenresAsync(api, ["Fantasy", "Literary"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GenreFailureLeavesCommittedWorkWithoutGenres(bool markRead)
    {
        await using var api = new ApiScenario();
        api.Catalog.IncludeGenres = true;
        api.Catalog.FailGenreWorkProvider = true;

        using var response = await PostAsync(api, markRead, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        await WaitForAsync(() => Task.FromResult(api.Catalog.Requests.Any(uri => uri.AbsolutePath == "/works/OL10000W.json")), expected: true);
        await WaitForAsync(async () =>
        {
            using var session = api.Store.OpenAsyncSession();
            var work = await session.LoadAsync<LibraryBook>(LibraryBook.DocumentId(WorkId), TestContext.Current.CancellationToken);
            return work is not null && work.Genres is null;
        }, expected: true);
        Assert.Equal(4, await DocumentCountAsync(api));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SuccessfulGenreRedirectsResolveForBothUnifiedCreatePaths(bool markRead)
    {
        await using var api = new ApiScenario();
        api.Catalog.IncludeRedirectGenres = true;
        using var response = await PostAsync(api, markRead, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        await WaitForGenresAsync(api, ["Fantasy", "Literary"]);
        Assert.Contains(api.Catalog.Requests, uri => uri.AbsolutePath == "/tags/OL176T.json");
        Assert.Contains(api.Catalog.Requests, uri => uri.AbsolutePath == "/tags/OL185T.json");
        Assert.DoesNotContain(api.Catalog.Requests, uri => uri.AbsolutePath == "/tags/OL186T.json");
    }

    private const string WorkId = "OL10000W";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<HttpResponseMessage> PostAsync(ApiScenario api, bool markRead, CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, object?>
        {
            ["workId"] = WorkId,
            ["inLibrary"] = !markRead,
            ["state"] = markRead ? ReadingState.Read : null
        };
        if (markRead) body["rating"] = 5m;
        return api.Client.PostAsJsonAsync("/api/reading-history/books", body, cancellationToken);
    }

    private static async Task WaitForGenresAsync(ApiScenario api, string[] expected)
    {
        await WaitForAsync(async () =>
        {
            using var session = api.Store.OpenAsyncSession();
            var work = await session.LoadAsync<LibraryBook>(LibraryBook.DocumentId(WorkId), Ct);
            return work?.Genres?.Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal)) == true;
        }, expected: true);
    }

    private static async Task WaitForAsync(Func<Task<bool>> condition, bool expected)
    {
        for (var attempt = 0; attempt < 1500; attempt++)
        {
            if (await condition() == expected) return;
            await Task.Delay(20, Ct);
        }
        Assert.Fail("Timed out waiting for the asynchronous genre import.");
    }

    private static async Task<long> DocumentCountAsync(ApiScenario api) =>
        (await api.Store.Maintenance.SendAsync(new Raven.Client.Documents.Operations.GetStatisticsOperation(), Ct)).CountOfDocuments;
}
