public class CopyDetails
{
    public string? CoverUrl { get; init; }
    public int? PageCount { get; init; }
    public EditionFormat? Format { get; init; }
    public string? Isbn { get; init; }

    public bool TryNormalize(out CopyDetails normalized, out string? error)
    {
        var coverUrl = CoverUrl?.Trim();
        if (coverUrl is { Length: 0 }) coverUrl = null;
        if (coverUrl is not null &&
            (!Uri.TryCreate(coverUrl, UriKind.Absolute, out var coverUri) || coverUri.Scheme != Uri.UriSchemeHttps))
        {
            normalized = new CopyDetails();
            error = "Cover URL must be an HTTPS URL.";
            return false;
        }

        if (PageCount is <= 0)
        {
            normalized = new CopyDetails();
            error = "Page count must be a positive integer.";
            return false;
        }

        var isbn = Isbn?.Trim();
        if (isbn is { Length: 0 }) isbn = null;
        if (isbn is not null && global::Isbn.Normalize(isbn) is not { } canonicalIsbn)
        {
            normalized = new CopyDetails();
            error = "ISBN must be a valid ISBN-10 or ISBN-13.";
            return false;
        }

        normalized = new CopyDetails
        {
            CoverUrl = coverUrl,
            PageCount = PageCount,
            Format = Format,
            Isbn = isbn is null ? null : global::Isbn.Normalize(isbn)
        };
        error = null;
        return true;
    }
}

public sealed class UpdateBookCopyRequest : CopyDetails
{
    public DateOnly? LibraryAddedDate { get; init; }
}
