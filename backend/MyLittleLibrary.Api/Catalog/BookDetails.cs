public sealed class BookDetails
{
    public required LibraryBook Work { get; init; }
    public required CatalogEdition[] Editions { get; init; }
    public string? CoverUrl { get; init; }
    public int? PageCount { get; init; }
    public EditionFormat? Format { get; init; }
    public string? Isbn { get; init; }
    public required bool InLibrary { get; init; }
    public required ReadingState? ReadingState { get; init; }
    public decimal? Rating { get; init; }
    public string? ReviewComment { get; init; }
    public DateOnly? StartDate { get; init; }
    public DateOnly? FinishDate { get; init; }

    public static BookDetails From(LibraryBook work, string? coverUrl, int? pageCount, EditionFormat? format,
        string? isbn, bool inLibrary, ReadingHistoryEntry? history, IReadOnlyList<LibraryEdition> editions) => new()
    {
        Work = work,
        Editions = editions.Select(edition => edition.ToSuggestion()).ToArray(),
        CoverUrl = coverUrl,
        PageCount = pageCount,
        Format = format,
        Isbn = isbn,
        InLibrary = inLibrary,
        ReadingState = history?.State,
        Rating = history?.Rating,
        ReviewComment = history?.ReviewComment,
        StartDate = history?.StartDate,
        FinishDate = history?.FinishDate
    };
}
