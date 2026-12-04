namespace LeadSphere.Discovery.Function.Constants;

public static class SearchModes
{
    public const string ClassicSearch = "ClassicSearch";
    public const string AIPoweredSearch = "AIPoweredSearch";

    public static string Normalize(string? value) =>
        string.Equals(value?.Trim(), AIPoweredSearch, StringComparison.OrdinalIgnoreCase)
            ? AIPoweredSearch
            : ClassicSearch;

    public static bool IsAiPowered(string? value) =>
        string.Equals(Normalize(value), AIPoweredSearch, StringComparison.OrdinalIgnoreCase);
}
