namespace LeadSphere.Discovery.Function.Options;

public sealed class DiscoveryOptions
{
    public const string SectionName = "Discovery";

    public int MaxCompaniesPerSearch { get; set; } = 25;
    public int MaxSearchQueries { get; set; } = 4;
    public int MaxResultsPerSearchQuery { get; set; } = 20;
    public int MaxContactsPerCompany { get; set; } = 6;
    public int MaxContactsPerSearch { get; set; } = 40;
    public int MaxLinkedInPeopleQueriesPerCompany { get; set; } = 1;
    public int MaxContactLinkedInQueriesPerCompany { get; set; } = 2;
    public bool EnableExternalProfileSearch { get; set; } = false;
    public bool EnableCompanyMarketData { get; set; } = true;
    public int MaxCompanyNewsItems { get; set; } = 5;
    public bool EnableContactWebEnrichment { get; set; } = false;
    public bool EnableContactLinkedInWebSearch { get; set; } = true;
    public bool PreferContactsWithEmailOrPhone { get; set; } = true;
    public int MaxEnrichmentQueriesPerCompany { get; set; } = 0;
    /// <summary>
    /// SerpAPI Starter (~1,000/month): ~4 company queries + 1 people query per company
    /// + up to 2 LinkedIn fills per company, capped by this budget.
    /// </summary>
    public int MaxWebSearchCallsPerSearch { get; set; } = 55;
    public double MinIndustryRelevanceScore { get; set; } = 0.20;
    public double MinCompanyFitScore { get; set; } = 0.45;
    public double MinContactFitScore { get; set; } = 0.45;
    public int PretestMaxResults { get; set; } = 3;

    /// <summary>AI Search companies get the original web pipeline's contacts (LinkedIn people + website email / phone).</summary>
    public bool WebsiteContacts { get; set; } = true;
    /// <summary>Time budget per delivery for reading company websites.</summary>
    public int WebsiteContactsMaxSeconds { get; set; } = 900;

    /// <summary>
    /// Enforced search depth only: raw candidates fetched per company of depth (dedupe and the relevance filter drop part of them; both are
    /// free and never consume depth). 1.5 = 150 raw candidates for a depth of 100. Estimated, to be tuned with measured yields.
    /// </summary>
    public double DepthCandidateOverfetch { get; set; } = 1.5;

    /// <summary>Enforced search depth only: maximum result pages (10 results, one billed provider search each) per query.</summary>
    public int MaxResultPagesPerQuery { get; set; } = 5;
}

public sealed class WebSearchOptions
{
    public const string SectionName = "WebSearch";

    /// <summary>SerpApi | Google | Bing</summary>
    public string Provider { get; set; } = "SerpApi";

    public SerpApiOptions SerpApi { get; set; } = new();
    public GoogleSearchOptions Google { get; set; } = new();
    public BingSearchOptions Bing { get; set; } = new();
}

public sealed class SerpApiOptions
{
    public string ApiKey { get; set; } = string.Empty;
}

public sealed class GoogleSearchOptions
{
    public string ApiKey { get; set; } = string.Empty;
    public string SearchEngineId { get; set; } = string.Empty;
}

public sealed class BingSearchOptions
{
    public string ApiKey { get; set; } = string.Empty;
}

public sealed class OpenAiOptions
{
    public const string SectionName = "OpenAI";

    /// <summary>Azure | OpenAI</summary>
    public string Provider { get; set; } = "Azure";

    public string ApiKey { get; set; } = string.Empty;
    public string Model { get; set; } = "gpt-4o-mini";
    public string BaseUrl { get; set; } = "https://api.openai.com/v1/";
    public string Endpoint { get; set; } = "https://nexa-open-ai.openai.azure.com";
    public string Deployment { get; set; } = "leadsphere-discovery";
    public string ApiVersion { get; set; } = "2025-01-01-preview";

    /// <summary>
    /// Reasoning effort per operation for reasoning models (gpt-5 family): minimal | low | medium | high. Key = operation
    /// (<c>extract</c>, <c>ai_research</c>, … or <c>*</c> as fallback). Absent/empty = the deployment's default (medium), i.e. no parameter is
    /// sent. Never applied blindly: each operation is set only after the quality benchmark in docs/billing (Phase 6.1) accepted it.
    /// </summary>
    public Dictionary<string, string> ReasoningEffort { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> AllowedEfforts = new(StringComparer.OrdinalIgnoreCase) { "minimal", "low", "medium", "high" };

    /// <summary>Configured effort for <paramref name="operation"/> (unknown values are ignored, never sent to the provider).</summary>
    public string? ReasoningEffortFor(string operation)
    {
        var value = ReasoningEffort.TryGetValue(operation, out var v) && !string.IsNullOrWhiteSpace(v) ? v
            : ReasoningEffort.TryGetValue("*", out var d) ? d : null;
        return value is not null && AllowedEfforts.Contains(value.Trim()) ? value.Trim().ToLowerInvariant() : null;
    }
}

/// <summary>
/// Claude-style research: model-only company discovery. No SerpAPI / Bing / CSE web calls.
/// </summary>
public sealed class AIPoweredSearchOptions
{
    public const string SectionName = "AIPoweredSearch";

    /// <summary>Wall-clock slice of one delivery of a hybrid search. After it the job checkpoints and the message is abandoned so Service Bus redelivers it
    /// (no message lock has to survive a whole deep search). The last allowed deliveries never slice, so a job always finishes.</summary>
    public int SliceSeconds { get; set; } = 1200;
    public int MaxSliceDeliveries { get; set; } = 8;

    public int MaxCompaniesPerSearch { get; set; } = 500;
    public int MinCompaniesTarget { get; set; } = 500;
    /// <summary>Companies requested from the model per research batch (keep modest so JSON is not truncated).</summary>
    public int CompaniesPerBatch { get; set; } = 15;
    /// <summary>Max model research batches (500 / 15 ≈ 34; keep headroom for duplicate skips).</summary>
    public int MaxResearchBatches { get; set; } = 50;
    /// <summary>Stop only after this many consecutive batches that insert nothing.</summary>
    public int MaxStaleBatches { get; set; } = 6;
    /// <summary>Extra research calls allowed per search to recover truncated, unparseable, failed or empty batches (one per batch at most).</summary>
    public int MaxRecoveryCalls { get; set; } = 6;

    /// <summary>Find individual decision-makers (evidence from the company's own public pages) for every company AI Search stores.</summary>
    public bool EnableContactDiscovery { get; set; } = false;   // off: each company keeps its original "Company contact" row
    /// <summary>Companies researched for contacts at the same time (each one fetches a handful of pages and makes one model call).</summary>
    public int ContactDiscoveryConcurrency { get; set; } = 4;
    public int ContactMaxPagesPerCompany { get; set; } = 8;
    public int ContactMaxEvidenceChars { get; set; } = 14000;
    public int MaxContactsPerCompany { get; set; } = 10;
    /// <summary>Contacts below this Fit Score (0-100) are not stored.</summary>
    public int MinContactFitScore { get; set; } = 20;
    /// <summary>Soft time budget of the contact stage per research batch; companies not reached stay pending and are reported as partial.</summary>
    public int ContactStageBudgetSeconds { get; set; } = 240;
}
