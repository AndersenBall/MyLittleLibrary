public sealed record CatalogEdition(
    string EditionId,
    string Title,
    EditionFormat? Format,
    string[] Publishers,
    string? PublicationDate,
    int? PageCount,
    string[] Isbn10,
    string[] Isbn13,
    string? CoverUrl,
    string EditionUrl,
    string? Description = null)
{
    internal static CatalogEdition From(OpenLibraryEdition edition) => new(edition.EditionId, edition.Title,
        ClassifyFormat(edition.PhysicalFormat), edition.Publishers, edition.PublicationDate, edition.PageCount,
        edition.Isbn10, edition.Isbn13, edition.CoverUrl, edition.EditionUrl, edition.Description);

    private static EditionFormat? ClassifyFormat(string? physicalFormat)
    {
        bool Contains(string keyword) => physicalFormat?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true;

        if (Contains("audio") || Contains("sound") || Contains("recording")) return EditionFormat.Audiobook;
        if (Contains("e-book") || Contains("ebook") || Contains("epub") || Contains("digital")) return EditionFormat.Ebook;
        if (Contains("paper") || Contains("hard") || Contains("print") || Contains("cloth") || Contains("binding"))
            return EditionFormat.Print;
        return null;
    }
}
