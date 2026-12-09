using System.Text.Json.Serialization;
using Raven.Client.Documents;
using Raven.Client.Documents.Indexes;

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

    internal static async Task<Dictionary<string, (bool InLibrary, ReadingState? State)>> LoadWorkStatesAsync(
        IEnumerable<string> workIds, string ownerKey, IDocumentStore store, CancellationToken ct)
    {
        var ids = workIds.Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0) return [];

        using var session = store.OpenAsyncSession();
        var entries = await session.LoadAsync<ReadingHistoryEntry>(ids.Select(id => DocumentId(ownerKey, id)), ct);
        return ids.ToDictionary(id => id, id =>
        {
            var entry = entries[DocumentId(ownerKey, id)];
            return (entry?.AddedToLibraryAt is not null, entry?.State);
        }, StringComparer.Ordinal);
    }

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

internal sealed class ReadingHistory_ByBook : AbstractIndexCreationTask<ReadingHistoryEntry, ReadingHistory_ByBook.Row>
{
    public sealed class Row
    {
        public string OwnerKey { get; set; } = null!;
        public string WorkId { get; set; } = null!;
        public DateTimeOffset? AddedToLibraryAt { get; set; }
        public ReadingState? State { get; set; }
        public DateOnly? StartDate { get; set; }
        public DateOnly? FinishDate { get; set; }
        public EditionFormat? Format { get; set; }
        public decimal? Rating { get; set; }
        public DateOnly LastReadDate { get; set; }
    }

    public ReadingHistory_ByBook() => Map = entries =>
        from entry in entries
        let work = LoadDocument<LibraryBook>("LibraryBooks/" + entry.WorkId)
        where work != null
        select new Row
        {
            OwnerKey = entry.OwnerKey,
            WorkId = entry.WorkId,
            AddedToLibraryAt = entry.AddedToLibraryAt,
            State = entry.State,
            StartDate = entry.StartDate,
            FinishDate = entry.FinishDate,
            Format = entry.Format,
            Rating = entry.Rating,
            LastReadDate = entry.FinishDate ?? entry.StartDate ?? DateOnly.MinValue
        };
}
