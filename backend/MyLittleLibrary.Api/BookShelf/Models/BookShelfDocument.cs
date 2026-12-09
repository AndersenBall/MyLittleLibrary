using System.Text.Json.Serialization;

public sealed class BookShelfDocument
{
    public required BookShelfPlacement[] Placements { get; init; }

    public static string DocumentId(string ownerKey) => $"BookShelves/{ownerKey}";
}

public sealed record BookShelfPlacement([property: JsonRequired] int Slot, string Kind, string? WorkId = null, string? Color = null, string? Side = null);
