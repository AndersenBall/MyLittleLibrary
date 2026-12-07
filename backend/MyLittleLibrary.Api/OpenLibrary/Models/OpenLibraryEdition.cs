internal sealed record OpenLibraryEdition(
    string EditionId,
    string Title,
    string? PhysicalFormat,
    string[] Publishers,
    string? PublicationDate,
    int? PageCount,
    string[] Isbn10,
    string[] Isbn13,
    string? CoverUrl,
    string EditionUrl,
    string? Description,
    string[] LanguageCodes);