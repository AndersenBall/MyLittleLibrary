public sealed class UpdateBookReadingStateRequest : UpdateBookReviewRequest
{
    public required ReadingState State { get; init; }
}
