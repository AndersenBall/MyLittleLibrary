using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Raven.Client.Documents.Indexes;
using Raven.Client.Documents.Session;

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
    public string[]? LanguageCodes { get; init; }

    public static string DocumentId(string editionId) => "LibraryEditions/" + editionId;
    public static bool IsValidEditionId(string editionId) => Regex.IsMatch(editionId, "\\AOL[0-9]{1,15}M\\z", RegexOptions.CultureInvariant);

    public CatalogEdition ToSuggestion() => new(EditionId, Title, Format, Publishers, PublicationDate,
        PageCount, Isbn10, Isbn13, CoverUrl, $"https://openlibrary.org/books/{EditionId}", Description);

    internal static async Task<IReadOnlyList<LibraryEdition>> LoadForWorksAsync(
        IAsyncDocumentSession session, IEnumerable<string> workIds, CancellationToken ct)
    {
        var editions = await session.Advanced.AsyncDocumentQuery<LibraryEdition, LibraryEditionsByWork>()
            .WhereIn(nameof(WorkId), workIds)
            .WaitForNonStaleResults(TimeSpan.FromSeconds(10)).Take(int.MaxValue).ToListAsync(ct);
        return editions.OrderBy(edition => edition.EditionId, StringComparer.Ordinal).ToArray();
    }

    internal static Task<List<LibraryEdition>> LoadByIsbnsAsync(
        IAsyncDocumentSession session, IEnumerable<string> canonicalIsbns, CancellationToken ct)
    {
        var isbn13s = canonicalIsbns.Distinct(StringComparer.Ordinal).ToArray();
        if (isbn13s.Length == 0) return Task.FromResult(new List<LibraryEdition>());
        var isbn10s = isbn13s.Where(isbn => isbn.StartsWith("978", StringComparison.Ordinal)).Select(Isbn.To10).ToArray();
        var query = session.Advanced.AsyncDocumentQuery<LibraryEdition, LibraryEditionsByIsbn>()
            .OpenSubclause().WhereIn(nameof(Isbn13), isbn13s);
        if (isbn10s.Length > 0) query.OrElse().WhereIn(nameof(Isbn10), isbn10s);
        return query.CloseSubclause().WaitForNonStaleResults(TimeSpan.FromSeconds(10)).Take(int.MaxValue).ToListAsync(ct);
    }

    internal static LibraryEdition From(OpenLibraryEdition source, string workId)
    {
        var edition = CatalogEdition.From(source);
        return new()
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
            Description = edition.Description,
            LanguageCodes = source.LanguageCodes
        };
    }
}

internal sealed class LibraryEditionsByWork : AbstractIndexCreationTask<LibraryEdition>
{
    public LibraryEditionsByWork() => Map = editions => from edition in editions select new { edition.WorkId };
}

// Register at startup rather than letting the first ISBN lookup create an auto-index.
internal sealed class LibraryEditionsByIsbn : AbstractIndexCreationTask<LibraryEdition>
{
    public LibraryEditionsByIsbn() => Map = editions => from edition in editions select new { edition.Isbn10, edition.Isbn13 };
}
