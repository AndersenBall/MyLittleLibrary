using System.ComponentModel.DataAnnotations;

public sealed record CatalogWork(string WorkId, string Title, string[] Authors, int? FirstPublicationYear,
    CatalogEdition[] Editions);

public sealed record CatalogEdition(string EditionId, string Title, [property: Required] EditionFormat Format,
    string[] Publishers, string? PublicationDate, int? PageCount, string[] Isbn10, string[] Isbn13,
    string? CoverUrl, string EditionUrl, bool AlreadyAdded, ReadingState? ReadingState = null, string? Description = null);

public sealed record CatalogEditionPage(CatalogEdition[] Editions, int? NextOffset);
