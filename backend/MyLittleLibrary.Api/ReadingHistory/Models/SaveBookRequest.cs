public sealed class SaveBookRequest : CopyDetails
{
    public required string WorkId { get; init; }
    public string? EditionId { get; init; }
    public required bool InLibrary { get; init; }
    public DateOnly? LibraryAddedDate { get; init; }
    public required ReadingState? State { get; init; }
    public decimal? Rating { get; init; }
    public string? ReviewComment { get; init; }
    public DateOnly? StartDate { get; init; }
    public DateOnly? FinishDate { get; init; }
}
