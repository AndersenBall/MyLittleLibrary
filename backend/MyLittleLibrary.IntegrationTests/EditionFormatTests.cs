using System.Net;
using System.Text.Json;
using Xunit;

namespace MyLittleLibrary.IntegrationTests;

public sealed class EditionFormatTests
{
    [Theory]
    [InlineData("audio cassette", EditionFormat.Audiobook)]
    [InlineData("sound disc", EditionFormat.Audiobook)]
    [InlineData("voice recording", EditionFormat.Audiobook)]
    [InlineData("an e-book edition", EditionFormat.Ebook)]
    [InlineData("an ebook edition", EditionFormat.Ebook)]
    [InlineData("an ePuB edition", EditionFormat.Ebook)]
    [InlineData("digital copy", EditionFormat.Ebook)]
    [InlineData("Digital Audiobook", EditionFormat.Audiobook)]
    [InlineData("EPUB with SOUND", EditionFormat.Audiobook)]
    [InlineData("Hardcover", EditionFormat.Print)]
    [InlineData("unknown format", EditionFormat.Print)]
    [InlineData("", EditionFormat.Print)]
    [InlineData("   ", EditionFormat.Print)]
    [InlineData(null, EditionFormat.Print)]
    public async Task SearchProjectsOpenLibraryEditionFormat(string? physicalFormat, EditionFormat expected)
    {
        using var http = new HttpClient(new SearchResponse(physicalFormat)) { BaseAddress = new Uri("https://openlibrary.org/") };
        var catalog = new OpenLibraryClient(http, new CatalogRateLimit(hasContact: false));
        var works = await catalog.SearchAsync("book", TestContext.Current.CancellationToken);
        Assert.Equal(expected, Assert.Single(Assert.Single(works).Editions).Format);
    }

    private sealed class SearchResponse(string? physicalFormat) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("/search.json", request.RequestUri?.AbsolutePath);
            var format = physicalFormat is null ? "" : $", \"format\": [{JsonSerializer.Serialize(physicalFormat)}]";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""
                    { "docs": [{ "key": "/works/OL1W", "title": "Book", "editions": { "docs": [
                      { "key": "/books/OL1M", "language": ["eng"]{{format}} }
                    ] } }] }
                    """)
            });
        }
    }
}
