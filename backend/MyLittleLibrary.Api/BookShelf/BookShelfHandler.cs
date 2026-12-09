using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Raven.Client.Documents;
using Raven.Client.Documents.Session;

public static class BookShelfHandler
{
    private const int SlotCount = 28;
    private static readonly HashSet<string> Colors = new(StringComparer.Ordinal)
    {
        "fern", "moon", "honey", "navy", "teal", "burgundy", "plum", "ochre", "olive", "walnut",
        "cranberry", "indigo", "charcoal", "copper", "sage", "dusty-rose", "lavender", "sky", "marigold", "parchment"
    };

    public static async Task<Ok<BookShelfLayout>> Get(ClaimsPrincipal user, IDocumentStore store, CancellationToken ct)
    {
        using var session = store.OpenAsyncSession();
        var shelf = await session.LoadAsync<BookShelfDocument>(Id(user), ct);
        if (shelf is null) return TypedResults.Ok(new BookShelfLayout(false, []));
        var works = await LoadWorks(shelf.Placements, session, ct);
        return TypedResults.Ok(ToLayout(shelf.Placements, works));
    }

    public static async Task<Results<Ok<BookShelfLayout>, ProblemHttpResult>> Save(
        SaveBookShelfRequest request, ClaimsPrincipal user, IDocumentStore store, CancellationToken ct)
    {
        if (request.Placements is not { Length: <= SlotCount } placements)
            return Invalid("Provide a list of up to 28 shelf placements.");
        var occupied = new HashSet<int>();
        foreach (var piece in placements)
        {
            if (piece is null || piece.Slot is < 0 or >= SlotCount || !occupied.Add(piece.Slot))
                return Invalid("Each piece must have a unique slot from 0 to 27.");
            if (!IsValid(piece)) return Invalid("Each piece must have a supported kind and the corresponding book color or bookend direction.");
        }

        using var session = store.OpenAsyncSession();
        var works = await LoadWorks(placements, session, ct);
        if (placements.Any(piece => piece.WorkId is { } id && works.GetValueOrDefault(LibraryBook.DocumentId(id)) is null))
            return Invalid("A referenced book does not exist in the catalog.");

        // The entire layout is one document. Saving a newer arrangement replaces it atomically.
        var sorted = placements.OrderBy(piece => piece.Slot).ToArray();
        await session.StoreAsync(new BookShelfDocument { Placements = sorted }, Id(user), ct);
        await session.SaveChangesAsync(ct);
        return TypedResults.Ok(ToLayout(sorted, works));
    }

    private static string Id(ClaimsPrincipal user) => BookShelfDocument.DocumentId(LibraryAuthentication.OwnerKey(user));

    private static ProblemHttpResult Invalid(string detail) => TypedResults.Problem(detail: detail, statusCode: 400);

    private static bool IsValid(BookShelfPlacement piece) => piece.Kind switch
    {
        "book" => piece.WorkId is { Length: >= 4 and <= 18 } id && LibraryBook.IsValidWorkId(id)
            && piece.Color is { } color && Colors.Contains(color) && piece.Side is null,
        "dawn" or "dusk" => piece.Side is "left" or "right" && piece.WorkId is null && piece.Color is null,
        "plant" or "candle" or "cat" or "mushroom" => piece.WorkId is null && piece.Color is null && piece.Side is null,
        _ => false,
    };

    private static async Task<Dictionary<string, LibraryBook>> LoadWorks(BookShelfPlacement[] placements,
        IAsyncDocumentSession session, CancellationToken ct)
    {
        var ids = placements.Where(piece => piece.Kind == "book").Select(piece => LibraryBook.DocumentId(piece.WorkId!)).Distinct().ToArray();
        return ids.Length == 0 ? [] : await session.LoadAsync<LibraryBook>(ids, ct);
    }

    private static BookShelfLayout ToLayout(BookShelfPlacement[] placements, Dictionary<string, LibraryBook> works) => new(true,
        placements.Select(piece =>
        {
            var work = piece.WorkId is { } workId ? works.GetValueOrDefault(LibraryBook.DocumentId(workId)) : null;
            return new BookShelfPlacedPiece(piece.Slot, piece.Kind, piece.WorkId, piece.Color, piece.Side, work?.Title, work?.Authors);
        }).ToArray());
}
