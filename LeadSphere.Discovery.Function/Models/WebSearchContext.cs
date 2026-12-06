namespace LeadSphere.Discovery.Function.Models;

public sealed class WebSearchContext
{
    public string? Location { get; init; }
    public string CountryCode { get; init; } = "us";
    public string Language { get; init; } = "es";
    /// <summary>Result offset (SerpApi <c>start</c>): a further page of the same query. Each page is a separately billed search.</summary>
    public int? Start { get; init; }
}
