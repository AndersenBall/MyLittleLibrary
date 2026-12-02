public sealed record BookDetails(
    LibraryEdition Edition,
    LibraryBook Work,
    bool InLibrary,
    ReadingState? ReadingState,
    decimal? Rating,
    string? ReviewComment,
    DateOnly? StartDate,
    DateOnly? FinishDate);