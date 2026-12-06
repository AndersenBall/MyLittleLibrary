using System.Text.Json.Serialization;

public sealed class BulkImportRequest
{
    public required BulkImportRow[] Rows { get; init; }
}

public sealed class BulkImportRow
{
    public string? Isbn { get; init; } // Lookup only, not a personal copy field.
    public string? WorkId { get; init; } // Set when the browser resolved the work from the catalog.
    public string? EditionId { get; init; } // A single resolved catalog suggestion, not a personal field.
    public string? PersonalIsbn { get; init; }
    public string? CoverUrl { get; init; }
    public int? PageCount { get; init; }
    public EditionFormat? Format { get; init; }
    public required bool IsOwned { get; init; }
    public required ReadingState State { get; init; }
    public decimal? Rating { get; init; }
    public DateOnly? StartDate { get; init; }
    public DateOnly? FinishDate { get; init; }
}

public sealed class BulkImportResponse
{
    public required BulkImportResult[] Results { get; init; }
}

public sealed class BulkImportResult
{
    public required string Status { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message { get; init; }
}
