using System.Net;
using System.Net.Http.Json;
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
    [InlineData("unknown format", null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public async Task SearchProjectsOpenLibraryEditionFormat(string? physicalFormat, EditionFormat? expected)
    {
        await using var api = new ApiScenario("book");
        api.Catalog.SearchPhysicalFormat = physicalFormat;

        using var response = await api.Client.GetAsync("/api/catalog/search?q=book", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var works = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        var work = Assert.Single(works.EnumerateArray(), work => work.GetProperty("workId").GetString() == "OL10000W");
        var edition = Assert.Single(work.GetProperty("editions").EnumerateArray(), edition => edition.GetProperty("editionId").GetString() == "OL100001M");
        var format = edition.GetProperty("format");
        Assert.Equal(expected?.ToString(), format.ValueKind == JsonValueKind.Null ? null : format.GetString());
    }
}
