using System.Net;
using System.Text.Json;
using Xunit;

namespace MyLittleLibrary.IntegrationTests;

public sealed class FrontendHostingTests
{
    [Fact]
    public async Task Bundled_ui_serves_pages_and_assets_without_intercepting_server_routes()
    {
        var ct = TestContext.Current.CancellationToken;
        var webRoot = Directory.CreateTempSubdirectory("mylittlelibrary-ui-");
        try
        {
            const string shell = "<!doctype html><title>UI fixture</title>";
            const string script = "console.log('UI fixture');";
            await File.WriteAllTextAsync(Path.Combine(webRoot.FullName, "index.html"), shell, ct);
            var assets = webRoot.CreateSubdirectory("assets");
            await File.WriteAllTextAsync(Path.Combine(assets.FullName, "app.js"), script, ct);

            await using var scenario = new ApiScenario(webRoot);
            using var anonymous = scenario.CreateClient(null);
            foreach (var path in new[] { "/", "/import-export", "/stats/slideshow", "/index.html" })
            {
                using var page = await anonymous.GetAsync(path, ct);
                Assert.Equal(HttpStatusCode.OK, page.StatusCode);
                Assert.Equal("text/html", page.Content.Headers.ContentType?.MediaType);
                Assert.True(page.Headers.CacheControl?.NoCache);
                Assert.Equal(shell, await page.Content.ReadAsStringAsync(ct));
            }

            using var head = new HttpRequestMessage(HttpMethod.Head, "/import-export");
            using var headers = await anonymous.SendAsync(head, ct);
            Assert.Equal(HttpStatusCode.OK, headers.StatusCode);
            Assert.Empty(await headers.Content.ReadAsByteArrayAsync(ct));

            using var asset = await anonymous.GetAsync("/assets/app.js", ct);
            Assert.Equal(HttpStatusCode.OK, asset.StatusCode);
            Assert.Equal(script, await asset.Content.ReadAsStringAsync(ct));
            foreach (var path in new[] { "/assets/missing.js", "/missing.webmanifest" })
            {
                using var missing = await anonymous.GetAsync(path, ct);
                Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            }

            using var config = await anonymous.GetAsync("/app-config.json", ct);
            Assert.Equal(HttpStatusCode.OK, config.StatusCode);
            Assert.True(config.Headers.CacheControl?.NoStore);
            using var json = JsonDocument.Parse(await config.Content.ReadAsStringAsync(ct));
            Assert.Equal("login.example.test", json.RootElement.GetProperty("domain").GetString());
            Assert.Equal("library-fixture", json.RootElement.GetProperty("audience").GetString());
            Assert.Equal("ui-fixture", json.RootElement.GetProperty("clientId").GetString());
            Assert.Equal(3, json.RootElement.EnumerateObject().Count());

            using var health = await anonymous.GetAsync("/health", ct);
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
            Assert.Empty(await health.Content.ReadAsByteArrayAsync(ct));
            foreach (var path in new[] { "/api/reading-history/books", "/api/missing", "/api/missing.json", "/health/missing", "/swagger", "/swagger/v1/swagger.json" })
            {
                using var protectedRoute = await anonymous.GetAsync(path, ct);
                Assert.Equal(HttpStatusCode.Unauthorized, protectedRoute.StatusCode);
            }

            using var books = await scenario.Client.GetAsync("/api/reading-history/books?view=library", ct);
            Assert.Equal(HttpStatusCode.OK, books.StatusCode);
            using var booksJson = JsonDocument.Parse(await books.Content.ReadAsStringAsync(ct));
            Assert.Empty(booksJson.RootElement.GetProperty("items").EnumerateArray());
            using var unknownApi = await scenario.Client.GetAsync("/api/missing", ct);
            Assert.Equal(HttpStatusCode.NotFound, unknownApi.StatusCode);
        }
        finally
        {
            webRoot.Delete(recursive: true);
        }
    }
}
