namespace LeadSphere.Discovery.Function.Research;

/// <summary>Hybrid research (AI orchestrator + search provider). Section "Research".</summary>
public sealed class ResearchOptions
{
    public const string SectionName = "Research";

    /// <summary>When false AI Search keeps its previous model-only behaviour (no provider calls).</summary>
    public bool HybridEnabled { get; set; } = true;
    /// <summary>OFF until the provider's terms allow serving one customer's paid results to another. While off, cached provider responses are partitioned by organization: a cache hit is only ever free for the organization that paid for it.</summary>
    public bool CrossTenantCache { get; set; }
    /// <summary>The model may only add companies that a provider result supports. Keep false: the model is never a source of facts.</summary>
    public bool AllowModelOnlyCompanies { get; set; }
    /// <summary>Days a public search result may be reused across organizations (no tenant data is stored in it).</summary>
    public int CacheDays { get; set; } = 30;
    /// <summary>Technical ceiling of billable provider requests for one search when no entitlement defines one.</summary>
    public int MaxQueriesPerSearch { get; set; } = 60;
    /// <summary>Billable provider requests granted per company of depth (0.25 = 25 requests for depth 100).</summary>
    public double QueriesPerDepthCompany { get; set; } = 0.25;
    /// <summary>Share of a search's request budget reserved for company discovery; the rest is for selective contact enrichment.</summary>
    public double DiscoveryShare { get; set; } = 0.8;
    public int ResultsPerQuery { get; set; } = 10;
    /// <summary>Max pages (billable requests) of one query; a further page is fetched only while the previous one still produced new companies.</summary>
    public int MaxPagesPerQuery { get; set; } = 3;
    public int MinNewDomainsToPaginate { get; set; } = 4;
    public int PlannedQueries { get; set; } = 14;
    public int ClassifyBatchSize { get; set; } = 25;
    /// <summary>Global provider guard shared by every organization (SerpAPI Starter: 1000/month, 200/hour). Stay below the plan.</summary>
    public int GlobalHourlyLimit { get; set; } = 150;
    public int GlobalMonthlyLimit { get; set; } = 900;
    /// <summary>Selective LinkedIn lookups per contact (one billable request each) only for contacts at or above this fit (0-100).</summary>
    public int LinkedInLookupMinFit { get; set; } = 70;
    public int LinkedInLookupNamesPerQuery { get; set; } = 3;
    public int LinkedInLookupsPerSearch { get; set; } = 15;
}
