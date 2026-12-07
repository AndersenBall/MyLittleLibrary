using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Raven.Client.Documents;
using Raven.Embedded;
using Raven.TestDriver;
using Xunit;

namespace MyLittleLibrary.IntegrationTests;

internal sealed class ApiScenario : IAsyncDisposable
{
    private readonly TestRavenDriver driver = new();
    private readonly ApiFactory factory;
    private HttpClient? client;
    private readonly bool useLocalIdentity;

    public ApiScenario(params string[] expectedCatalogQueries) : this(false, expectedCatalogQueries) { }

    public ApiScenario(bool useLocalIdentity, params string[] expectedCatalogQueries) : this(useLocalIdentity, expectedCatalogQueries, null) { }
    public ApiScenario(DirectoryInfo webRoot) : this(false, [], webRoot.FullName) { }

    private ApiScenario(bool useLocalIdentity, string[] expectedCatalogQueries, string? webRoot)
    {
        Catalog = new OpenLibraryHandler(expectedCatalogQueries);
        Store = driver.CreateStore();
        factory = new ApiFactory(Store, Catalog, useLocalIdentity, webRoot);
        this.useLocalIdentity = useLocalIdentity;
    }

    public IDocumentStore Store { get; }
    public OpenLibraryHandler Catalog { get; }
    public HttpClient Client => client ??= CreateClient(useLocalIdentity ? null : "Reader");

    public HttpClient CreateClient(string? subject)
    {
        var result = factory.CreateClient(new() { AllowAutoRedirect = false });
        if (subject is not null) result.DefaultRequestHeaders.Add(TestIdentityHandler.SubjectHeader, subject);
        return result;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            // The factory disposes its clients before stopping the API host.
            await factory.DisposeAsync();
        }
        finally
        {
            Catalog.Dispose();
            // TestDriver deletes this scenario's database; its embedded server is shared by the test process.
            driver.Dispose();
        }
    }

    private sealed class ApiFactory(IDocumentStore store, OpenLibraryHandler catalog, bool useLocalIdentity, string? webRoot) : WebApplicationFactory<Program>
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureHostConfiguration(config => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [HostDefaults.EnvironmentKey] = "Local",
                ["Auth:EnableLocalDevIdentity"] = "true"
            }));
            return base.CreateHost(builder);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            if (webRoot is not null)
            {
                builder.UseWebRoot(webRoot);
                builder.ConfigureAppConfiguration(config => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Auth0:Domain"] = " login.example.test ",
                    ["Auth0:ClientId"] = " ui-fixture ",
                    ["Auth0:Audience"] = " library-fixture ",
                    ["Auth0:ClientSecret"] = "not-for-the-browser"
                }));
            }
            builder.ConfigureTestServices(services =>
            {
                if (!useLocalIdentity)
                    services.AddAuthentication(TestIdentityHandler.SchemeName)
                        .AddScheme<AuthenticationSchemeOptions, TestIdentityHandler>(TestIdentityHandler.SchemeName, _ => { });
                services.RemoveAll<IDocumentStore>();
                // Register the externally owned instance without transferring disposal to the host.
                // Leave the initializer registered so it checks the test database on startup.
                services.AddSingleton(store);
                services.AddHttpClient(nameof(OpenLibraryClient))
                    .ConfigurePrimaryHttpMessageHandler(() => catalog);
            });
        }
    }

    // TestServer-only authentication. Does not register or exercise JWT bearer or Auth0.
    private sealed class TestIdentityHandler(IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger, UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "FixtureIdentity";
        public const string SubjectHeader = "X-Test-Subject";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue(SubjectHeader, out var subject)) return Task.FromResult(AuthenticateResult.NoResult());
            var user = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("iss", "urn:mylittlelibrary:tests"), new Claim("sub", subject.ToString())], SchemeName));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(user, SchemeName)));
        }
    }

    private sealed class TestRavenDriver : RavenTestDriver
    {
        static TestRavenDriver() => ConfigureServer(new Raven.TestDriver.TestServerOptions
        {
            Licensing = new ServerOptions.LicensingOptions
            {
                ThrowOnInvalidOrMissingLicense = false,
                DisableAutoUpdate = true,
                DisableAutoUpdateFromApi = true
            }
        });

        public IDocumentStore CreateStore() => GetDocumentStore(database: $"MyLittleLibraryTests-{Guid.NewGuid():N}");
    }
}

internal sealed class OpenLibraryHandler(string[] expectedQueries) : HttpMessageHandler
{
    private const string SearchFields = "key,title,author_name,first_publish_year,editions,editions.key,editions.title,editions.isbn,editions.publisher,editions.publish_date,editions.cover_i,editions.language,editions.format";
    private const string WorkMetadataFields = "key,title,author_name,subject,series_name,first_publish_year,description";
    private readonly ConcurrentQueue<string> pendingQueries = new(expectedQueries);
    public ConcurrentQueue<Uri> Requests { get; } = new();
    public string[][] EditionPages { get; set; } = [["OL100001M", "OL100002M"]];
    public string? SearchPhysicalFormat { get; set; } = "Digital Audiobook";
    public int? FailEditionOffset { get; set; }
    public bool FailSearches { get; set; }
    public bool IncludeGenres { get; set; }
    public bool FailGenreWorkProvider { get; set; }
    public bool FailGenreLookup { get; set; }
    public bool FailGenreProvider { get; set; }
    public bool IncludeRedirectGenres { get; set; }
    public bool BlockGenreLookup { get; set; }
    public TaskCompletionSource GenreLookupStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ReleaseGenreLookup { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool TimeoutGenreWorkProvider { get; set; }
    public HttpStatusCode? GenreWorkTimeoutStatus { get; set; }
    public string? TimeoutGenreTagId { get; set; }
    public HttpStatusCode? GenreTagTimeoutStatus { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = Assert.IsType<Uri>(request.RequestUri);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://openlibrary.org", uri.GetLeftPart(UriPartial.Authority));
        Requests.Enqueue(uri);
        if (BlockGenreLookup && uri.AbsolutePath == "/works/OL10000W.json")
        {
            GenreLookupStarted.TrySetResult();
            await ReleaseGenreLookup.Task.WaitAsync(cancellationToken);
        }
        return uri.AbsolutePath switch
        {
            "/search.json" => Search(uri),
            "/books/OL100001M.json" when uri.Query.Length == 0 => Json(HobbitEdition),
            "/books/OL100002M.json" when uri.Query.Length == 0 => Json("""
                { "key": "/books/OL100002M", "title": "A different work", "works": [{ "key": "/works/OL10001W" }] }
                """),
            "/books/OL100006M.json" when uri.Query.Length == 0 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            "/works/OL10000W.json" when uri.Query.Length == 0 => Work(),
            "/tags/OL169T.json" when uri.Query.Length == 0 => Tag(uri, "Fantasy"),
            "/tags/OL174T.json" when uri.Query.Length == 0 => IncludeRedirectGenres
                ? Redirect("OL174T", "/tags/OL175T")
                : FailGenreLookup
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : Tag(uri, "Literary"),
            "/tags/OL175T.json" when uri.Query.Length == 0 => Redirect("OL175T", "/tags/OL176T"),
            "/tags/OL176T.json" when uri.Query.Length == 0 => Tag(uri, "Literary"),
            "/tags/OL177T.json" when uri.Query.Length == 0 => new HttpResponseMessage(HttpStatusCode.NotFound),
            "/tags/OL178T.json" when uri.Query.Length == 0 => Redirect("OL178T", "/tags/OL179T"),
            "/tags/OL179T.json" when uri.Query.Length == 0 => Redirect("OL179T", "/tags/OL180T"),
            "/tags/OL180T.json" when uri.Query.Length == 0 => Tag(uri, "Fantasy"),
            "/tags/OL181T.json" when uri.Query.Length == 0 => Redirect("OL181T", "/tags/OL182T"),
            "/tags/OL182T.json" when uri.Query.Length == 0 => Redirect("OL182T", "/tags/OL181T"),
            "/tags/OL183T.json" when uri.Query.Length == 0 => Redirect("OL183T", "/tags/OL184T"),
            "/tags/OL184T.json" when uri.Query.Length == 0 => Redirect("OL184T", "/tags/OL185T"),
            "/tags/OL185T.json" when uri.Query.Length == 0 => Redirect("OL185T", "/tags/OL186T"),
            "/works/OL10000W/editions.json" => Editions(uri),
            "/works/OL999W/editions.json" => new HttpResponseMessage(HttpStatusCode.NotFound),
            _ => throw new Xunit.Sdk.XunitException($"Unexpected Open Library request: {uri}")
        };
    }

    private HttpResponseMessage Work()
    {
        if (GenreWorkTimeoutStatus is { } status) return new HttpResponseMessage(status);
        if (TimeoutGenreWorkProvider) throw new TaskCanceledException("Simulated Open Library timeout.");
        if (FailGenreWorkProvider) throw new HttpRequestException("Simulated Open Library outage.");
        if (IncludeRedirectGenres) return Json("""
        { "key": "/works/OL10000W",
          "genres": [
            "/tags/OL169T", { "key": "/tags/OL174T" }, { "key": "/tags/OL174T" },
            { "key": "/tags/OL177T" }, { "key": "/tags/OL178T" },
            { "key": "/tags/OL181T" }, { "key": "/tags/OL183T" }
          ] }
        """);
        return Json(IncludeGenres ? """
        { "key": "/works/OL10000W",
          "genres": [
            "/tags/OL169T", { "key": "/tags/OL174T" }, { "key": "/tags/OL169T" }
          ] }
        """ : """
        { "key": "/works/OL10000W" }
        """);
    }

    private HttpResponseMessage Tag(Uri uri, string name)
    {
        var id = uri.AbsolutePath["/tags/".Length..^".json".Length];
        if (GenreTagTimeoutStatus is { } status && id == TimeoutGenreTagId) return new HttpResponseMessage(status);
        if (TimeoutGenreTagId == id) throw new TaskCanceledException("Simulated Open Library timeout.");
        if (FailGenreProvider && id == "OL169T") throw new HttpRequestException("Simulated Open Library outage.");
        return Json($$"""{ "key": "/tags/{{id}}", "name": "{{name}}", "tag_type": "genre" }""");
    }

    private static HttpResponseMessage Redirect(string id, string location) =>
        Json($$"""{ "key": "/tags/{{id}}", "type": { "key": "/type/redirect" }, "location": "{{location}}" }""");

    private HttpResponseMessage Search(Uri uri)
    {
        var query = QueryHelpers.ParseQuery(uri.Query);
        var search = Assert.IsType<string>(Assert.Single(query["q"]));
        var fields = Assert.IsType<string>(Assert.Single(query["fields"]));
        if (search is "key:/works/OL10000W" or "key:/works/OL999W")
        {
            Assert.Equal(3, query.Count);
            Assert.Equal("1", Assert.Single(query["limit"]));
            Assert.Equal(WorkMetadataFields.Split(',').Order(StringComparer.Ordinal), fields.Split(',').Order(StringComparer.Ordinal));
            return search == "key:/works/OL999W" ? Json("""{ "docs": [] }""") : Json("""
            { "docs": [{ "key": "/works/OL10000W", "title": "The Hobbit", "author_name": ["J. R. R. Tolkien"],
              "subject": ["Fantasy", "Adventure"], "series_name": ["Middle-earth"], "first_publish_year": 1937,
              "description": { "value": "A description of the work." } }] }
            """);
        }
        Assert.Equal("12", Assert.Single(query["limit"]));
        Assert.Equal(SearchFields.Split(',').Order(StringComparer.Ordinal), fields.Split(',').Order(StringComparer.Ordinal));
        Assert.True(pendingQueries.TryDequeue(out var expected), $"Unexpected catalog search: {uri}");
        if (expected is "isbn:9781907545122" or "title:\"Sin Bin\" author:\"Chelsea Curto\"" or "title:\"Sin Bin\" author:\"Chelsea Curto\" language:eng")
        {
            Assert.Equal(expected, search);
            if (search.EndsWith(" language:eng", StringComparison.Ordinal)) return Json("""{ "docs": [] }""");
            return search.StartsWith("isbn:", StringComparison.Ordinal)
                ? Json("""{ "docs": [{ "key": "/works/OL82548W", "title": "Harry Potter and the Order of the Phoenix", "author_name": ["J. K. Rowling"], "editions": { "docs": [{ "key": "/books/OL27676155M", "isbn": ["9781907545122"] }] } }] }""")
                : Json("""{ "docs": [{ "key": "/works/OL44656847W", "title": "sin bin", "author_name": ["Chelsea Curto"] }] }""");
        }
        Assert.Equal(4, query.Count);
        Assert.Equal("en", Assert.Single(query["lang"]));
        Assert.Equal(expected, search);
        if (FailSearches) throw new HttpRequestException("Simulated Open Library outage.");
        if (expected == "title:\"Wellness\" author:\"Nathan Hill\"")
            return Json("""{ "docs": [{ "key": "/works/OL34275257W", "title": "Wellness", "author_name": ["Nathan Hill"] }] }""");
        var format = SearchPhysicalFormat is null ? "" : $", \"format\": [{JsonSerializer.Serialize(SearchPhysicalFormat)}]";
        return Json($$"""
        { "docs": [{
          "key": "/works/OL10000W", "title": "The Hobbit", "author_name": ["J. R. R. Tolkien"],
          "first_publish_year": 1937,
          "editions": { "docs": [
            { "key": "/books/OL100001M", "title": "The Hobbit", "language": ["eng"], "isbn": ["054792822X", "9780547928227"],
              "publisher": ["Mariner Books"], "publish_date": ["2012"], "cover_i": 1234{{format}} },
            { "key": "/books/OL100002M", "title": "The Hobbit (illustrated)", "language": ["fre", "/languages/eng"], "format": ["Ebook"] },
            { "key": "/books/OL100008M", "title": "The Hobbit (paperback)" },
            { "key": "/books/OL100009M", "title": "The Hobbit (unknown language)", "language": ["und"] },
            { "key": "/books/OL100004M", "title": "The Hobbit (French)", "language": ["fre", "und"] }
          ] }
        }, {
          "key": "/works/OL10001W", "title": "French-only work", "editions": { "docs": [
            { "key": "/books/OL100005M", "title": "French edition", "language": ["fre"] }
          ] }
        }] }
        """);
    }

    private const string HobbitEdition = """
        { "key": "/books/OL100001M", "title": "The Hobbit", "works": [{ "key": "/works/OL10000W" }],
          "languages": [{ "key": "/languages/eng" }], "publish_date": "2012", "number_of_pages": 300, "physical_format": "Digital Audiobook",
          "isbn_10": ["054792822X"], "isbn_13": ["9780547928227"], "publishers": ["Mariner Books"], "covers": [1234],
          "description": { "value": "A description of this edition." } }
        """;

    private HttpResponseMessage Editions(Uri uri)
    {
        var query = QueryHelpers.ParseQuery(uri.Query);
        Assert.Equal(2, query.Count);
        Assert.Contains(Assert.Single(query["limit"]), new[] { "25", "100" });
        var offset = int.Parse(Assert.Single(query["offset"])!);
        if (FailEditionOffset == offset) throw new HttpRequestException("Simulated Open Library outage.");
        var pageOffset = 0;
        foreach (var page in EditionPages)
        {
            if (offset == pageOffset)
            {
                var docs = string.Join(',', page.Select(id => id switch
                {
                    "OL100001M" => HobbitEdition,
                    "OL100002M" => """{ "key": "/books/OL100002M", "title": "The Hobbit (illustrated)", "languages": [{ "key": "/languages/fre" }, { "key": "/languages/eng" }], "publish_date": "May 2015", "number_of_pages": 352, "description": "An illustrated description.", "physical_format": "Ebook" }""",
                    "OL100006M" => """{ "key": "/books/OL100006M", "title": "The Hobbit (special edition)", "languages": [{ "key": "/languages/eng" }] }""",
                    "OL100007M" => """{ "key": "/books/OL100007M", "title": "The Hobbit (collectors edition)", "languages": [{ "key": "/languages/eng" }] }""",
                    "OL100009M" => """{ "key": "/books/OL100009M", "title": "The Hobbit (unknown language)", "languages": [{ "key": "/languages/und" }] }""",
                    "OL100004M" or "OL100005M" => $$"""{ "key": "/books/{{id}}", "title": "The Hobbit (French)", "languages": [{ "key": "/languages/fre" }] }""",
                    _ => $$"""{ "key": "/books/{{id}}", "title": "The Hobbit (paperback)" }"""
                }));
                return Json($"{{\"size\":{EditionPages.Sum(x => x.Length)},\"entries\":[{docs}]}}");
            }
            pageOffset += page.Length;
        }
        throw new Xunit.Sdk.XunitException($"Unexpected editions offset: {offset}");
    }

    private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(content, Encoding.UTF8, "application/json")
    };
}
