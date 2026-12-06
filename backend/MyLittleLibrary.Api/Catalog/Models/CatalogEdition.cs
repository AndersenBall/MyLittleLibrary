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
    string? Description = null);
