public class UpdateBookReviewRequest
{
    public decimal? Rating { get; init; }
    public string? ReviewComment { get; init; }
    public DateOnly? StartDate { get; init; }
    public DateOnly? FinishDate { get; init; }
}
