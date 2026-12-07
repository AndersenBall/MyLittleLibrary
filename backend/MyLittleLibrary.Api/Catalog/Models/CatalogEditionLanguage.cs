internal static class CatalogEditionLanguage
{
    // Omitted: Add Books default. Explicit true/false retain StoryGraph's strict/unrestricted modes.
    internal static bool Matches(string[]? codes, bool? englishOnly) =>
        englishOnly == false ||
        codes?.Contains("eng", StringComparer.Ordinal) == true ||
        (englishOnly is null && (codes is null || codes.All(code => code == "und")));
}