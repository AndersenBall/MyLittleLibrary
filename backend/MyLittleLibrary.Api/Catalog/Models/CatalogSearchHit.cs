public sealed record CatalogSearchHit(
    string WorkId,
    string Title,
    string[] Authors,
    int? FirstPublicationYear,
    CatalogEdition[] Editions,
    bool UsesStoredEditions = false);
