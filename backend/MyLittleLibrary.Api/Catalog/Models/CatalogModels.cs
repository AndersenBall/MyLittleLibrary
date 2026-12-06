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

public sealed record CatalogEditionPage(CatalogEdition[] Editions, int? NextOffset)
{
    public required bool InLibrary { get; init; }
    public required ReadingState? ReadingState { get; init; }
}
