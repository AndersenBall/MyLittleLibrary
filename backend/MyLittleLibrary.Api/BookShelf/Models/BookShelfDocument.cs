using System.Text.Json.Serialization;

public sealed class BookShelfDocument
{
    // Keep the original root layout as the main page (null means never saved).
    public BookShelfPlacement[]? Placements { get; set; }
    public List<BookShelfPageDocument> Pages { get; init; } = [];

    public static string DocumentId(string ownerKey) => $"BookShelves/{ownerKey}";
}

public sealed record BookShelfPlacement([property: JsonRequired] int Slot, string Kind, string? WorkId = null, string? Color = null, string? Side = null);

public sealed class BookShelfPageDocument
{
    public required Guid PageId { get; init; }
    public required string Name { get; init; }
    public BookShelfPlacement[] Placements { get; set; } = [];

    public BookShelfPageSummary ToSummary() => new(PageId.ToString("D"), Name);
}
