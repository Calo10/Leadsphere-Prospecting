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
}

public sealed class AIPoweredSearchOptions
{
    public const string SectionName = "AIPoweredSearch";

    public int MaxCompaniesPerSearch { get; set; } = 500;
    public int MinCompaniesTarget { get; set; } = 500;
    /// <summary>Queries per research pass. Keep high enough that 500 companies is reachable across passes.</summary>
    public int MaxSearchQueries { get; set; } = 100;
    public int MaxResultsPerSearchQuery { get; set; } = 10;
    public int MaxWebSearchCallsPerSearch { get; set; } = 250;
    public int MaxSegments { get; set; } = 8;
    /// <summary>Initial plan + expansion passes when under MinCompaniesTarget.</summary>
    public int MaxResearchPasses { get; set; } = 10;
    /// <summary>Bing preferred; falls back to Google CSE. SerpAPI is never used in AIPowered mode.</summary>
    public string PreferredWebProvider { get; set; } = "Bing";
}
