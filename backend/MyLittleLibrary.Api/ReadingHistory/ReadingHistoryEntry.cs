using System.Text.Json.Serialization;

[JsonConverter(typeof(ReadingStateJsonConverter))]
public enum ReadingState { Read, ToBeRead, CurrentlyReading, DidNotFinish }

public sealed class ReadingStateJsonConverter() : JsonStringEnumConverter<ReadingState>(allowIntegerValues: false);

public sealed class ReadingHistoryEntry
{
    public required string OwnerKey { get; init; }
    public required string WorkId { get; init; }
    public required string EditionId { get; init; }
    public ReadingState State { get; set; } = ReadingState.Read;
    public decimal? Rating { get; set; }
    public string? ReviewComment { get; set; }
    public DateOnly? StartDate { get; set; }
    public DateOnly? FinishDate { get; set; }

    public static string DocumentId(string ownerKey, string editionId) => $"ReadingHistoryEntries/{ownerKey}/{editionId}";

    public ReadGalleryBook ToGallery(LibraryEdition edition, LibraryBook work) =>
        new(EditionId, edition.Title, edition.Format, work.Authors, edition.CoverUrl, State, Rating);
}

public sealed class MarkBookAsReadRequest
{
    public required string WorkId { get; init; }
    public required string EditionId { get; init; }
    public required ReadingState State { get; init; }
    public decimal? Rating { get; init; }
    public string? ReviewComment { get; init; }
    public DateOnly? StartDate { get; init; }
    public DateOnly? FinishDate { get; init; }
}

public class UpdateBookReviewRequest
{
    public decimal? Rating { get; init; }
    public string? ReviewComment { get; init; }
    public DateOnly? StartDate { get; init; }
    public DateOnly? FinishDate { get; init; }
}

public sealed class UpdateBookReadingStateRequest : UpdateBookReviewRequest
{
    public required ReadingState State { get; init; }
}

public sealed record ReadGalleryBook(string EditionId, string Title, EditionFormat Format,
    string[] Authors, string? CoverUrl, ReadingState State, decimal? Rating);