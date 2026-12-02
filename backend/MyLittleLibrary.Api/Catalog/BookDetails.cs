using System.Text.Json.Serialization;

public sealed record BookDetails(
    LibraryEdition Edition,
    LibraryBook Work,
    bool InLibrary,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ReadingState? ReadingState,
    decimal? Rating,
    string? ReviewComment,
    DateOnly? StartDate,
    DateOnly? EndDate);