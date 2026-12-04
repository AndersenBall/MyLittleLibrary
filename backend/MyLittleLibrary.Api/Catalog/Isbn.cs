using Raven.Client.Documents.Indexes;
using Raven.Client.Documents.Session;

internal static class Isbn
{
    // Canonical ISBN-13 lets both ISBN forms address the same cached edition.
    public static string? Normalize(string? value)
    {
        if (value is null) return null;
        var isbn = string.Concat(value.Where(c => !char.IsWhiteSpace(c) && c != '-')).ToUpperInvariant();
        if (isbn.Length == 10 && isbn[..9].All(IsDigit) && (IsDigit(isbn[9]) || isbn[9] == 'X'))
        {
            var sum = isbn.Select((c, i) => (c == 'X' ? 10 : c - '0') * (10 - i)).Sum();
            if (sum % 11 != 0) return null;
            var prefix = "978" + isbn[..9];
            return prefix + Check13(prefix);
        }
        if (isbn.Length != 13 || !isbn.All(IsDigit) || !(isbn.StartsWith("978", StringComparison.Ordinal) || isbn.StartsWith("979", StringComparison.Ordinal)))
            return null;
        return isbn[12] - '0' == Check13(isbn) ? isbn : null;
    }

    public static Task<List<LibraryEdition>> FindEditionsAsync(IAsyncDocumentSession session,
        IEnumerable<string> canonicalIsbns, CancellationToken ct)
    {
        var isbn13s = canonicalIsbns.Distinct(StringComparer.Ordinal).ToArray();
        if (isbn13s.Length == 0) return Task.FromResult(new List<LibraryEdition>());
        var isbn10s = isbn13s.Where(isbn => isbn.StartsWith("978", StringComparison.Ordinal)).Select(To10).ToArray();
        var query = session.Advanced.AsyncDocumentQuery<LibraryEdition, LibraryEditionsByIsbn>()
            .OpenSubclause().WhereIn(nameof(LibraryEdition.Isbn13), isbn13s);
        if (isbn10s.Length > 0) query.OrElse().WhereIn(nameof(LibraryEdition.Isbn10), isbn10s);
        return query.CloseSubclause().WaitForNonStaleResults(TimeSpan.FromSeconds(10)).Take(int.MaxValue).ToListAsync(ct);
    }

    private static bool IsDigit(char c) => c is >= '0' and <= '9';

    private static int Check13(string isbn)
    {
        var sum = isbn[..12].Select((c, i) => (c - '0') * (i % 2 == 0 ? 1 : 3)).Sum();
        return (10 - sum % 10) % 10;
    }

    public static string To10(string isbn13)
    {
        var digits = isbn13.Substring(3, 9);
        var sum = digits.Select((c, i) => (c - '0') * (10 - i)).Sum();
        var check = (11 - sum % 11) % 11;
        return digits + (check == 10 ? "X" : check.ToString());
    }
}

// Register at startup rather than letting the first ISBN lookup create an auto-index.
internal sealed class LibraryEditionsByIsbn : AbstractIndexCreationTask<LibraryEdition>
{
    public LibraryEditionsByIsbn() => Map = editions => from edition in editions select new { edition.Isbn10, edition.Isbn13 };
}
