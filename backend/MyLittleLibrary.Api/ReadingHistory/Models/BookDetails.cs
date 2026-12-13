public sealed class BookDetails
{
    public required LibraryBook Work { get; init; }
    public string? CoverUrl { get; init; }
    public int? PageCount { get; init; }
    public EditionFormat? Format { get; init; }
    public string? Isbn { get; init; }
    public required bool InLibrary { get; init; }
    public DateTimeOffset? AddedToLibraryAt { get; init; }
    public required ReadingState? ReadingState { get; init; }
    public decimal? Rating { get; init; }
    public string? ReviewComment { get; init; }
    public DateOnly? StartDate { get; init; }
    public DateOnly? FinishDate { get; init; }

    public required CatalogEdition[] Editions { get; init; }

    public static BookDetails From(LibraryBook work, ReadingHistoryEntry entry, IReadOnlyList<LibraryEdition> editions) => new()
    {
        Work = work,
        Editions = editions.Select(edition => edition.ToSuggestion()).ToArray(),
        CoverUrl = entry.CoverUrl,
        PageCount = entry.PageCount,
        Format = entry.Format,
        Isbn = entry.Isbn,
        InLibrary = entry.AddedToLibraryAt is not null,
        AddedToLibraryAt = entry.AddedToLibraryAt,
        ReadingState = entry.State,
        Rating = entry.Rating,
        ReviewComment = entry.ReviewComment,
        StartDate = entry.StartDate,
        FinishDate = entry.FinishDate
    };
}
