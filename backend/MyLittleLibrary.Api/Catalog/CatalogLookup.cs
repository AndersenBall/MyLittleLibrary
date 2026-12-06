using Raven.Client.Documents;

internal static class CatalogLookup
{
    public static async Task<CatalogSearchHit[]> UseStoredEditionsAsync(CatalogSearchHit[] works, IDocumentStore store, CancellationToken ct)
    {
        using var session = store.OpenAsyncSession();
        var storedWorks = await session.LoadAsync<LibraryBook>(works.Select(work => LibraryBook.DocumentId(work.WorkId)).Distinct(), ct);
        var storedIds = storedWorks.Values.OfType<LibraryBook>().Select(work => work.WorkId).ToHashSet(StringComparer.Ordinal);
        if (storedIds.Count == 0) return works;

        var editions = await LibraryEdition.LoadForWorksAsync(session, storedIds, ct);
        var byWork = editions.ToLookup(edition => edition.WorkId, edition => edition.ToSuggestion(), StringComparer.Ordinal);
        return works.Select(work => storedIds.Contains(work.WorkId)
            ? work with { Editions = byWork[work.WorkId].ToArray(), UsesStoredEditions = true }
            : work).ToArray();
    }

    public static async Task<CatalogSearchHit[]> FindByIsbnAsync(string isbn, IDocumentStore store, CancellationToken ct)
    {
        using var session = store.OpenAsyncSession();
        var editions = await LibraryEdition.LoadByIsbnsAsync(session, [isbn], ct);
        if (editions.Count == 0) return [];
        var byWork = editions.GroupBy(edition => edition.WorkId, StringComparer.Ordinal).ToArray();
        var works = await session.LoadAsync<LibraryBook>(byWork.Select(group => LibraryBook.DocumentId(group.Key)), ct);
        return byWork.Select(group =>
        {
            if (works.GetValueOrDefault(LibraryBook.DocumentId(group.Key)) is not { } work) return null;
            return new CatalogSearchHit(work.WorkId, work.Title, work.Authors, work.FirstPublicationYear,
                group.OrderBy(edition => edition.EditionId, StringComparer.Ordinal).Select(edition => edition.ToSuggestion()).ToArray());
        }).OfType<CatalogSearchHit>().OrderBy(work => work.Title, StringComparer.OrdinalIgnoreCase).ThenBy(work => work.WorkId, StringComparer.Ordinal).ToArray();
    }
}
