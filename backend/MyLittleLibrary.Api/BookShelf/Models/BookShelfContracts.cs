public sealed record SaveBookShelfRequest(BookShelfPlacement[] Placements);

public sealed record BookShelfLayout(bool Saved, BookShelfPlacedPiece[] Placements);

public sealed record BookShelfPlacedPiece(int Slot, string Kind, string? WorkId, string? Color, string? Side,
    string? Title, string[]? Authors);
