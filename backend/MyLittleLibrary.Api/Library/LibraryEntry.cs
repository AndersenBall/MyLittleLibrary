public sealed class LibraryEntry
{
    public required string OwnerKey { get; init; }
    public required string WorkId { get; init; }
    public DateTimeOffset AddedAt { get; init; }
    public string? CoverUrl { get; set; }
    public int? PageCount { get; set; }
    public EditionFormat? Format { get; set; }
    public string? Isbn { get; set; }

    public static string DocumentId(string ownerKey, string workId) => $"LibraryEntries/{ownerKey}/{workId}";

    public void SetCopy(CopyDetails copy)
    {
        CoverUrl = copy.CoverUrl;
        PageCount = copy.PageCount;
        Format = copy.Format;
        Isbn = copy.Isbn;
    }

    public GalleryBook ToGallery(LibraryBook work) =>
        new(WorkId, work.Title, work.Authors, CoverUrl, PageCount, Format, Isbn, AddedAt);
}

public sealed class AddLibraryBookRequest : CopyDetails
{
    public required string WorkId { get; init; }
    public string? EditionId { get; init; }
}

public sealed record GalleryBook(
    string WorkId,
    string Title,
    string[] Authors,
    string? CoverUrl,
    int? PageCount,
    EditionFormat? Format,
    string? Isbn,
    DateTimeOffset AddedAt);
