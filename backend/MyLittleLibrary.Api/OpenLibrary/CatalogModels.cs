public sealed record CatalogWork(
    string WorkId,
    string Title,
    string[] Authors,
    int? FirstPublicationYear,
    CatalogEdition[] Editions)
{
    public bool UsesStoredEditions { get; init; }
    public required bool InLibrary { get; init; }
    public required ReadingState? ReadingState { get; init; }
}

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

public sealed record CatalogEditionPage(CatalogEdition[] Editions, int? NextOffset)
{
    public required bool InLibrary { get; init; }
    public required ReadingState? ReadingState { get; init; }
}
