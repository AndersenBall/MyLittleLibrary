public sealed record SaveBookShelfRequest(BookShelfPlacement[] Placements);

public sealed record BookShelfLayout(bool Saved, BookShelfPlacedPiece[] Placements);

public sealed record BookShelfPlacedPiece(int Slot, string Kind, string? WorkId, string? Color, string? Side,
    string? Title, string[]? Authors);

public sealed record CreateBookShelfPageRequest(string PreviousPageId);

public sealed record BookShelfPageSummary(string Id, int PlacementCount, string[] BookWorkIds)
{
    public static BookShelfPageSummary FromPlacements(string id, BookShelfPlacement[] placements) =>
        new(id, placements.Length, placements
            .Select(piece => piece.WorkId).OfType<string>().Distinct(StringComparer.Ordinal).ToArray());
}
