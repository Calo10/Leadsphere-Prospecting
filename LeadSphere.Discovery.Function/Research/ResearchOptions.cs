namespace LeadSphere.Discovery.Function.Research;

/// <summary>Hybrid research (AI orchestrator + search provider). Section "Research".</summary>
public sealed class ResearchOptions
{
    public const string SectionName = "Research";

    /// <summary>When false AI Search keeps its previous model-only behaviour (no provider calls).</summary>
    public bool HybridEnabled { get; set; } = false;   // off: AI Search keeps its original model-research behaviour
    /// <summary>OFF until the provider's terms allow serving one customer's paid results to another. While off, cached provider responses are partitioned by organization: a cache hit is only ever free for the organization that paid for it.</summary>
    public bool CrossTenantCache { get; set; }
    /// <summary>The model may only add companies that a provider result supports. Keep false: the model is never a source of facts.</summary>
    public bool AllowModelOnlyCompanies { get; set; }
    /// <summary>Days a public search result may be reused across organizations (no tenant data is stored in it).</summary>
    public int CacheDays { get; set; } = 30;
    /// <summary>
    /// Technical runaway guard for ONE search, not a commercial limit: the commercial limits (searches, depth, Web Research Queries, tokens, budgets) come from the
    /// organization's Nexa entitlements. Sized from measurement (0.43-1.86 requests per delivered company, depth up to 300) so that it never cuts a plan's depth short.
    /// </summary>
    public int MaxQueriesPerSearch { get; set; } = 400;
    /// <summary>Per-search request guard per company of the plan's depth (1.0 = 100 requests for depth 100): about 1.4x the measured central cost of 0.72 requests per company.</summary>
    public double QueriesPerDepthCompany { get; set; } = 1.0;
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
    public int LinkedInLookupMinFit { get; set; } = 50;
    public int LinkedInLookupNamesPerQuery { get; set; } = 3;
    public int LinkedInLookupsPerSearch { get; set; } = 60;
    /// <summary>One billable request per person (72% hit rate measured) instead of one per company naming several people (lower recall).</summary>
    public bool LinkedInLookupPerPerson { get; set; } = true;
    /// <summary>When a company published no pattern, label the most common one (first.last@domain) as an "inferred" probable address (MX-checked, never outreach-eligible, never stored as the contact's email).</summary>
    public bool AssumeEmailPattern { get; set; } = true;
    /// <summary>A contact with no direct phone shows the company's main line (label "company line"); it is never presented as the person's direct number.</summary>
    public bool CompanyPhoneFallback { get; set; } = true;
}
