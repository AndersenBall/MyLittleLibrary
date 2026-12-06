using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

public class CatalogUnavailableException(Exception? inner = null)
    : Exception("Open Library is temporarily unavailable. Try again shortly.", inner);

public sealed partial class OpenLibraryClient(HttpClient http, CatalogRateLimit rateLimit)
{
    private const string SearchFields = "key,title,author_name,first_publish_year,editions,editions.key,editions.title,editions.isbn,editions.publisher,editions.publish_date,editions.cover_i,editions.language,editions.format";
    private const string SearchLanguageFilter = "language:eng";
    private const string WorkMetadataFields = "key,title,author_name,subject,series_name,first_publish_year,description";

    public async Task<CatalogWork[]> SearchAsync(string query, CancellationToken ct)
    {
        var isbn = global::Isbn.Normalize(query);
        var providerQuery = $"{(isbn is null ? query : $"isbn:{isbn}")} {SearchLanguageFilter}";
        using var response = await SearchDocumentsAsync(providerQuery, limit: 12, SearchFields, ct);
        var docs = response.RootElement.GetProperty("docs");

        var results = new List<CatalogWork>();

        foreach (var work in docs.EnumerateArray())
        {
            if (ReadKey(work, "/works/", WorkIdPattern()) is not { } workId || Text(work, "title") is not { } title)
                continue;
            var editions = new Dictionary<string, CatalogEdition>(StringComparer.Ordinal);
            foreach (var doc in Array(work, "editions", "docs"))
            {
                if (!IsEnglishEdition(doc) || ReadKey(doc, "/books/", EditionIdPattern()) is not { } id || editions.ContainsKey(id)) continue;
                // The search index projects the edition's physical_format as format.
                editions.Add(id, CreateEdition(id, Text(doc, "title") ?? title, Texts(doc, "format").FirstOrDefault(), Texts(doc, "publisher"),
                    Texts(doc, "publish_date").FirstOrDefault(), Texts(doc, "isbn"), PositiveInt(Property(doc, "cover_i"))));
            }
            results.Add(new CatalogWork(workId, title, Texts(work, "author_name"),
                PositiveInt(Property(work, "first_publish_year")), [.. editions.Values])
            {
                InLibrary = false,
                ReadingState = null
            });
        }
        return [.. results];
    }

    internal async Task<CatalogEditionPage?> BrowseEditionPageAsync(string workId, int offset, CancellationToken ct)
    {
        if (await FetchEditionPageAsync(workId, offset, limit: 25, ct) is not { } page) return null;
        var (total, editions, englishIds) = page;
        var next = offset + editions.Length;
        return new CatalogEditionPage(editions.Where(e => englishIds.Contains(e.EditionId)).ToArray(), next < total ? next : null)
        {
            InLibrary = false,
            ReadingState = null
        };
    }

    internal async Task<LibraryBook?> FetchWorkMetadataAsync(string workId, CancellationToken ct)
    {
        var key = $"/works/{workId}";
        using var projection = await SearchDocumentsAsync($"key:{key}", limit: 1, WorkMetadataFields, ct);
        var metadata = projection.RootElement.GetProperty("docs").EnumerateArray()
            .FirstOrDefault(doc => Text(doc, "key") == key);
        if (metadata.ValueKind == JsonValueKind.Undefined) return null;
        if (Text(metadata, "title") is not { } title) throw new CatalogUnavailableException();
        return new LibraryBook
        {
            WorkId = workId,
            Title = title,
            Authors = Texts(metadata, "author_name"),
            Subjects = Texts(metadata, "subject"),
            Genres = null,
            Series = Texts(metadata, "series_name"),
            FirstPublicationYear = PositiveInt(Property(metadata, "first_publish_year")),
            Description = Description(metadata, "description")
        };
    }

    internal async Task<LibraryEdition?> FetchEditionAsync(string workId, string editionId, CancellationToken ct)
    {
        using var response = await GetAsync($"books/{editionId}.json", ct);
        if (response is null) return null;
        var doc = response.RootElement;
        if (ReadKey(doc, "/books/", EditionIdPattern()) != editionId ||
            !Array(doc, "works").Any(work => Text(work, "key") == $"/works/{workId}"))
            return null;
        return LibraryEdition.From(ReadEdition(editionId, doc), workId);
    }

    internal async Task<Dictionary<string, LibraryEdition>> FetchAllEditionsAsync(string workId, CancellationToken ct)
    {
        var editions = new Dictionary<string, LibraryEdition>(StringComparer.Ordinal);
        int? total = null;
        for (var offset = 0; total is null || offset < total;)
        {
            var (count, page, _) = await FetchEditionPageAsync(workId, offset, limit: 100, ct, importing: true)
                ?? throw new CatalogUnavailableException();
            if (total is not null && count != total) throw new CatalogUnavailableException();
            total = count;
            foreach (var edition in page)
            {
                if (!editions.TryAdd(LibraryEdition.DocumentId(edition.EditionId), LibraryEdition.From(edition, workId)))
                    throw new CatalogUnavailableException();
            }
            offset += page.Length;
        }
        return editions;
    }

    internal async Task<string[]?> FetchGenresAsync(string workId, CancellationToken ct)
    {
        using var details = await GetAsync($"works/{workId}.json", ct);
        if (details is null || Text(details.RootElement, "key") != $"/works/{workId}") return null;
        var references = Array(details.RootElement, "genres")
            .Select(ReadTagReference)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (references.Length == 0) return null;

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in references)
        {
            var current = id;
            var visited = new HashSet<string>(StringComparer.Ordinal);
            for (var redirects = 0; redirects <= 2 && visited.Add(current); redirects++)
            {
                using var response = await GetAsync($"tags/{current}.json", ct);
                if (response is null) break;
                var tag = response.RootElement;
                if (Text(tag, "key") is { } key && key != $"/tags/{current}") break;
                if (Text(Property(tag, "type"), "key") == "/type/redirect")
                {
                    if (ReadTagReference(Property(tag, "location")) is not { } next) break;
                    current = next;
                    continue;
                }
                if (Text(tag, "name") is { } name) names.Add(name);
                break;
            }
        }
        return names.Count == 0 ? null : [.. names];
    }

    private async Task<JsonDocument> SearchDocumentsAsync(string query, int limit, string fields, CancellationToken ct)
    {
        var response = await GetAsync($"search.json?q={Uri.EscapeDataString(query)}&limit={limit}&fields={fields}", ct);
        if (response is not null && Property(response.RootElement, "docs").ValueKind == JsonValueKind.Array)
            return response;
        response?.Dispose();
        throw new CatalogUnavailableException();
    }


    private async Task<(int Total, CatalogEdition[] Editions, HashSet<string> EnglishIds)?> FetchEditionPageAsync(
        string workId, int offset, int limit, CancellationToken ct, bool importing = false)
    {
        using var response = await GetAsync($"works/{workId}/editions.json?limit={limit}&offset={offset}", ct);
        if (response is null) return null;
        if (Property(response.RootElement, "size") is not { ValueKind: JsonValueKind.Number } size ||
            !size.TryGetInt32(out var count) || count < 0 ||
            Property(response.RootElement, "entries") is not { ValueKind: JsonValueKind.Array } page ||
            page.GetArrayLength() > Math.Min(limit, Math.Max(0, count - offset)) || (page.GetArrayLength() == 0 && offset < count))
            throw new CatalogUnavailableException();

        var editions = new Dictionary<string, CatalogEdition>(StringComparer.Ordinal);
        var englishIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var doc in page.EnumerateArray())
        {
            if (ReadKey(doc, "/books/", EditionIdPattern()) is not { } id || editions.ContainsKey(id))
                throw new CatalogUnavailableException();
            var relatedWorks = Array(doc, "works").Select(related => Text(related, "key")).OfType<string>().ToArray();
            var belongsToWork = relatedWorks.Length == 0 || relatedWorks.Contains($"/works/{workId}", StringComparer.Ordinal);
            if (importing && !belongsToWork) throw new CatalogUnavailableException();
            if (belongsToWork && Array(doc, "languages").Any(language => Text(language, "key") == "/languages/eng"))
                englishIds.Add(id);
            editions.Add(id, ReadEdition(id, doc));
        }
        return (count, [.. editions.Values], englishIds);
    }

    private async Task<JsonDocument?> GetAsync(string path, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            await rateLimit.AcquireAsync(deadline.Token);
            using var response = await http.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            if (response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout)
                throw new TimeoutException("Open Library request timed out.");
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            {
                var retry = response.Headers.RetryAfter;
                rateLimit.Throttle(retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow) ?? TimeSpan.FromSeconds(5));
            }
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            return await JsonDocument.ParseAsync(stream, cancellationToken: deadline.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or TimeoutException ||
            ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new CatalogUnavailableException(ex);
        }
    }

    private static CatalogEdition ReadEdition(string id, JsonElement doc) =>
        CreateEdition(id, Text(doc, "title") ?? "Untitled edition", Text(doc, "physical_format"), Texts(doc, "publishers"),
            Text(doc, "publish_date"), Texts(doc, "isbn_10").Concat(Texts(doc, "isbn_13")),
            Array(doc, "covers").Select(PositiveInt).FirstOrDefault(x => x.HasValue), ReadPageCount(doc), Description(doc, "description"));

    private static CatalogEdition CreateEdition(string id, string title, string? physicalFormat, string[] publishers,
        string? date, IEnumerable<string> values, int? cover, int? pageCount = null, string? description = null)
    {
        var isbns = values.Select(global::Isbn.Normalize).OfType<string>().Distinct().ToArray();
        return new(id, title, ClassifyFormat(physicalFormat), publishers, date, pageCount,
            isbns.Where(i => i.StartsWith("978", StringComparison.Ordinal)).Select(global::Isbn.To10).ToArray(), isbns,
            cover is null ? null : $"https://covers.openlibrary.org/b/id/{cover}-M.jpg?default=false",
            $"https://openlibrary.org/books/{id}", Description: description);
    }

    private static EditionFormat? ClassifyFormat(string? physicalFormat)
    {
        bool Contains(string keyword) => physicalFormat?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true;

        if (Contains("audio") || Contains("sound") || Contains("recording")) return EditionFormat.Audiobook;
        if (Contains("e-book") || Contains("ebook") || Contains("epub") || Contains("digital")) return EditionFormat.Ebook;
        if (Contains("paper") || Contains("hard") || Contains("print") || Contains("cloth") || Contains("binding"))
            return EditionFormat.Print;
        return null;
    }


    private static JsonElement Property(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) ? value : default;
    private static string? AsText(JsonElement e) => e.ValueKind == JsonValueKind.String && e.GetString()?.Trim() is { Length: > 0 } text ? text : null;
    private static string? Text(JsonElement obj, string name) => AsText(Property(obj, name));
    private static string? ReadTagReference(JsonElement value)
    {
        var reference = value.ValueKind == JsonValueKind.String ? AsText(value) : Text(value, "key");
        if (reference is null) return null;
        const string prefix = "/tags/";
        var id = reference.StartsWith(prefix, StringComparison.Ordinal) ? reference[prefix.Length..] : reference;
        return TagIdPattern().IsMatch(id) ? id : null;
    }
    private static string? Description(JsonElement obj, string name)
    {
        var value = Property(obj, name);
        return AsText(value) ?? AsText(Property(value, "value"));
    }
    private static int? ReadPageCount(JsonElement edition) => PositiveInt(Property(edition, "number_of_pages"));
    private static int? PositiveInt(JsonElement e) => e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var i) && i > 0 ? i : null;

    private static IEnumerable<JsonElement> Array(JsonElement obj, params string[] path)
    {
        foreach (var name in path) obj = Property(obj, name);
        return obj.ValueKind == JsonValueKind.Array ? obj.EnumerateArray() : Enumerable.Empty<JsonElement>();
    }
    private static string[] Texts(JsonElement obj, string name) => Text(obj, name) is { } single
        ? [single] : Array(obj, name).Select(AsText).OfType<string>().Distinct().ToArray();
    private static bool IsEnglishEdition(JsonElement edition) => Texts(edition, "language")
        .Any(language => language is "eng" or "/languages/eng");
    private static string? ReadKey(JsonElement obj, string prefix, Regex pattern) =>
        Text(obj, "key") is { } key && key.StartsWith(prefix, StringComparison.Ordinal) && pattern.IsMatch(key[prefix.Length..])
            ? key[prefix.Length..] : null;
    [GeneratedRegex("\\AOL[0-9]{1,15}M\\z", RegexOptions.CultureInvariant)]
    private static partial Regex EditionIdPattern();
    [GeneratedRegex("\\AOL[0-9]{1,15}W\\z", RegexOptions.CultureInvariant)]
    private static partial Regex WorkIdPattern();
    [GeneratedRegex("\\AOL[0-9]{1,15}T\\z", RegexOptions.CultureInvariant)]
    private static partial Regex TagIdPattern();
}

public sealed class CatalogRateLimit(bool hasContact)
{
    private readonly object gate = new();
    private readonly TimeSpan spacing = hasContact ? TimeSpan.FromMilliseconds(350) : TimeSpan.FromSeconds(1);
    private DateTimeOffset next;
    private DateTimeOffset throttledUntil;

    public async Task AcquireAsync(CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            TimeSpan delay;
            lock (gate)
            {
                var now = DateTimeOffset.UtcNow;
                if (now < throttledUntil) throw new CatalogUnavailableException();
                delay = next - now;
                if (delay <= TimeSpan.Zero)
                {
                    next = now + spacing;
                    return;
                }
            }
            await Task.Delay(delay, ct);
        }
    }

    public void Throttle(TimeSpan delay)
    {
        lock (gate)
        {
            var until = DateTimeOffset.UtcNow + (delay > spacing ? delay : spacing);
            if (until > throttledUntil) throttledUntil = until;
        }
    }
}
