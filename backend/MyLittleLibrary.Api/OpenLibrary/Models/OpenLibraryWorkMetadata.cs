internal sealed record OpenLibraryWorkMetadata(
    string WorkId,
    string Title,
    string[] Authors,
    string[] Subjects,
    string[] Series,
    int? FirstPublicationYear,
    string? Description);