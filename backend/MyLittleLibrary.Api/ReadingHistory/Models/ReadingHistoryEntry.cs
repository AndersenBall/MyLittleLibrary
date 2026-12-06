using System.Text.Json.Serialization;

[JsonConverter(typeof(ReadingStateJsonConverter))]
public enum ReadingState { Read, ToBeRead, CurrentlyReading, DidNotFinish }

public sealed class ReadingStateJsonConverter() : JsonStringEnumConverter<ReadingState>(allowIntegerValues: false);

public sealed class ReadingHistoryEntry
{
    public required string OwnerKey { get; init; }
    public required string WorkId { get; init; }
    public DateTimeOffset? AddedToLibraryAt { get; set; }
    public ReadingState? State { get; set; }
    public decimal? Rating { get; set; }
    public string? ReviewComment { get; set; }
    public DateOnly? StartDate { get; set; }
    public DateOnly? FinishDate { get; set; }
    public string? CoverUrl { get; set; }
    public int? PageCount { get; set; }
    public EditionFormat? Format { get; set; }
    public string? Isbn { get; set; }

    public static string DocumentId(string ownerKey, string workId) => $"ReadingHistoryEntries/{ownerKey}/{workId}";

    public void SetCopy(CopyDetails copy)
    {
        CoverUrl = copy.CoverUrl;
        PageCount = copy.PageCount;
        Format = copy.Format;
        Isbn = copy.Isbn;
    }

    public void SetReading(ReadingState? state, decimal? rating = null, string? reviewComment = null,
        DateOnly? startDate = null, DateOnly? finishDate = null)
    {
        State = state;
        Rating = rating;
        ReviewComment = reviewComment;
        StartDate = startDate;
        FinishDate = finishDate;
    }

    public BookGalleryEntry ToGallery(LibraryBook work) =>
        new(WorkId, work.Title, work.Authors, CoverUrl, PageCount, Format, Isbn, AddedToLibraryAt, State, Rating,
            ReviewComment, StartDate, FinishDate);
}
