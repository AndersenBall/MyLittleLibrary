using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Raven.Client.Documents.Indexes;

[JsonConverter(typeof(EditionFormatJsonConverter))]
public enum EditionFormat { Print, Ebook, Audiobook }

public sealed class EditionFormatJsonConverter() : JsonStringEnumConverter<EditionFormat>(allowIntegerValues: false);

public sealed class LibraryEdition
{
    public required string EditionId { get; init; }
    public required string WorkId { get; init; }
    public required string Title { get; init; }
    public EditionFormat? Format { get; init; }
    public required string[] Publishers { get; init; }
    public string? PublicationDate { get; init; }
    public int? PageCount { get; init; }
    public required string[] Isbn10 { get; init; }
    public required string[] Isbn13 { get; init; }
    public string? CoverUrl { get; init; }
    public string? Description { get; init; }

    public static string DocumentId(string editionId) => "LibraryEditions/" + editionId;
    public static bool IsValidEditionId(string editionId) => Regex.IsMatch(editionId, "\\AOL[0-9]{1,15}M\\z", RegexOptions.CultureInvariant);

    public CatalogEdition ToSuggestion() => new(EditionId, Title, Format, Publishers, PublicationDate,
        PageCount, Isbn10, Isbn13, CoverUrl, $"https://openlibrary.org/books/{EditionId}", Description);

    public static LibraryEdition From(CatalogEdition edition, string workId) => new()
    {
        EditionId = edition.EditionId,
        WorkId = workId,
        Title = edition.Title,
        Format = edition.Format,
        Publishers = edition.Publishers,
        PublicationDate = edition.PublicationDate,
        PageCount = edition.PageCount,
        Isbn10 = edition.Isbn10,
        Isbn13 = edition.Isbn13,
        CoverUrl = edition.CoverUrl,
        Description = edition.Description
    };
}

internal sealed class LibraryEditionsByWork : AbstractIndexCreationTask<LibraryEdition>
{
    public LibraryEditionsByWork() => Map = editions => from edition in editions select new { edition.WorkId };
}
