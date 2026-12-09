using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Raven.Client.Documents;
using Raven.Client.Documents.Session;
using Raven.Client.Exceptions;

public static class BookShelfHandler
{
    private const int SlotCount = 28;
    private const int MaxAdditionalPages = 30;
    private const int MinimumPlacementsForNextPage = 5;
    private static readonly HashSet<string> Colors = new(StringComparer.Ordinal)
    {
        "fern", "moon", "honey", "navy", "teal", "burgundy", "plum", "ochre", "olive", "walnut",
        "cranberry", "indigo", "charcoal", "copper", "sage", "dusty-rose", "lavender", "sky", "marigold", "parchment"
    };

    public static async Task<Ok<BookShelfLayout>> Get(ClaimsPrincipal user, IDocumentStore store, CancellationToken ct)
    {
        using var session = store.OpenAsyncSession();
        var shelf = await session.LoadAsync<BookShelfDocument>(Id(user), ct);
        if (shelf?.Placements is not { } placements) return TypedResults.Ok(new BookShelfLayout(false, []));
        return TypedResults.Ok(ToLayout(placements, await LoadWorks(placements, session, ct)));
    }

    public static async Task<Ok<BookShelfPageSummary[]>> ListPages(ClaimsPrincipal user, IDocumentStore store, CancellationToken ct)
    {
        using var session = store.OpenAsyncSession();
        var shelf = await session.LoadAsync<BookShelfDocument>(Id(user), ct);
        return TypedResults.Ok<BookShelfPageSummary[]>([BookShelfPageSummary.FromPlacements("main", shelf?.Placements ?? []), .. shelf?.Pages.Select(page => page.ToSummary()) ?? []]);
    }

    public static async Task<Results<Created<BookShelfPageSummary>, ProblemHttpResult>> CreatePage(
        CreateBookShelfPageRequest request, ClaimsPrincipal user, IDocumentStore store, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.PreviousPageId)) return Invalid("The previous shelf page is required.");

        using var session = store.OpenAsyncSession();
        var shelf = await LoadForWrite(session, user, ct);
        var previous = shelf.Pages.LastOrDefault()?.ToSummary() ?? BookShelfPageSummary.FromPlacements("main", shelf.Placements ?? []);
        if (!string.Equals(request.PreviousPageId, previous.Id, StringComparison.Ordinal))
            return TypedResults.Problem(detail: "The last shelf page has changed. Refresh and try again.", statusCode: 409);
        if (previous.PlacementCount < MinimumPlacementsForNextPage)
            return Invalid("Put at least 5 items on this shelf to unlock the next page.");
        if (shelf.Pages.Count >= MaxAdditionalPages) return Invalid("You can add up to 30 additional shelves.");
        var page = new BookShelfPageDocument { PageId = Guid.NewGuid() };
        shelf.Pages.Add(page);
        if (await SaveChanges(session, ct) is { } conflict) return conflict;
        var summary = page.ToSummary();
        return TypedResults.Created($"/api/book-shelf/pages/{summary.Id}", summary);
    }

    public static async Task<Results<Ok<BookShelfLayout>, NotFound>> GetPage(
        Guid pageId, ClaimsPrincipal user, IDocumentStore store, CancellationToken ct)
    {
        using var session = store.OpenAsyncSession();
        var shelf = await session.LoadAsync<BookShelfDocument>(Id(user), ct);
        if (shelf?.Pages.Find(page => page.PageId == pageId) is not { } found) return TypedResults.NotFound();
        return TypedResults.Ok(ToLayout(found.Placements, await LoadWorks(found.Placements, session, ct)));
    }

    public static Task<Results<Ok<BookShelfLayout>, ProblemHttpResult>> Save(
        SaveBookShelfRequest request, ClaimsPrincipal user, IDocumentStore store, CancellationToken ct) =>
        SaveLayout(null, request, user, store, ct);

    public static Task<Results<Ok<BookShelfLayout>, ProblemHttpResult>> SavePage(
        Guid pageId, SaveBookShelfRequest request, ClaimsPrincipal user, IDocumentStore store, CancellationToken ct) =>
        SaveLayout(pageId, request, user, store, ct);

    private static async Task<Results<Ok<BookShelfLayout>, ProblemHttpResult>> SaveLayout(
        Guid? pageId, SaveBookShelfRequest request, ClaimsPrincipal user, IDocumentStore store, CancellationToken ct)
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
        var shelf = await LoadForWrite(session, user, ct);
        var page = pageId is null ? null : shelf.Pages.Find(item => item.PageId == pageId);
        if (pageId is not null && page is null) return TypedResults.Problem(detail: "Shelf not found.", statusCode: 404);
        var oldPlacements = page is null ? shelf.Placements ?? [] : page.Placements;
        var otherPlacements = shelf.Pages.Where(other => other != page).SelectMany(other => other.Placements);
        if (page is not null) otherPlacements = otherPlacements.Concat(shelf.Placements ?? []);
        var otherBooks = otherPlacements.Select(piece => piece.WorkId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var oldCounts = oldPlacements.Select(piece => piece.WorkId).OfType<string>()
            .GroupBy(id => id, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        // Existing duplicates may be moved or removed, but their count cannot increase.
        foreach (var books in placements.Select(piece => piece.WorkId).OfType<string>().GroupBy(id => id, StringComparer.Ordinal))
        {
            var allowed = Math.Max(oldCounts.GetValueOrDefault(books.Key), otherBooks.Contains(books.Key) ? 0 : 1);
            if (books.Count() > allowed) return Invalid("A book can only be placed once across your shelf pages.");
        }
        var works = await LoadWorks(placements, session, ct);
        if (placements.Any(piece => piece.WorkId is { } id && works.GetValueOrDefault(LibraryBook.DocumentId(id)) is null))
            return Invalid("A referenced book does not exist in the catalog.");

        var sorted = placements.OrderBy(piece => piece.Slot).ToArray();
        if (page is null) shelf.Placements = sorted;
        else page.Placements = sorted;
        if (await SaveChanges(session, ct) is { } conflict) return conflict;
        return TypedResults.Ok(ToLayout(sorted, works));
    }

    private static async Task<BookShelfDocument> LoadForWrite(IAsyncDocumentSession session, ClaimsPrincipal user, CancellationToken ct)
    {
        session.Advanced.OptimisticConcurrencyMode = OptimisticConcurrencyMode.Writes;
        var id = Id(user);
        if (await session.LoadAsync<BookShelfDocument>(id, ct) is { } existing) return existing;
        var shelf = new BookShelfDocument();
        await session.StoreAsync(shelf, string.Empty, id, ct);
        return shelf;
    }

    private static async Task<ProblemHttpResult?> SaveChanges(IAsyncDocumentSession session, CancellationToken ct)
    {
        try { await session.SaveChangesAsync(ct); return null; }
        catch (ConcurrencyException)
        {
            return TypedResults.Problem(detail: "Another shelf change was saved first. Please try again.", statusCode: 409);
        }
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
