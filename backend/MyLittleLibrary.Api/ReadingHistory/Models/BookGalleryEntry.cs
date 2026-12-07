public sealed record BookGalleryEntry(
    string WorkId,
    string Title,
    string[] Authors,
    string? CoverUrl,
    int? PageCount,
    EditionFormat? Format,
    string? Isbn,
    DateTimeOffset? AddedToLibraryAt,
    ReadingState? ReadingState,
    decimal? Rating,
    string? ReviewComment,
    DateOnly? StartDate,
    DateOnly? FinishDate);

public sealed record BookGalleryPage(
    IReadOnlyList<BookGalleryEntry> Items,
    int Page,
    int PageSize,
    long TotalCount);
