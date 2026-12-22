namespace LeadSphere.Discovery.Function.Intelligence;

public enum IntelScope { Org, Global }

/// <summary>Where a record came from. The policy for each source decides whether it may be stored and whether it may ever leave the organization that found it.</summary>
public static class IntelSources
{
    public const string CompanySite = "company_site";           // fetched from the company's own public pages (robots.txt respected)
    public const string SearchResult = "search_result";         // a search provider result (SerpAPI): terms of reuse NOT confirmed
    public const string LinkedInSearchResult = "linkedin_search_result"; // a LinkedIn profile URL seen in search results: never shared
}

public sealed class SourcePolicy
{
    public bool CanStore { get; set; } = true;
    /// <summary>True only when reuse across organizations is legally confirmed for this source. Even then both global switches in <see cref="IntelOptions"/> must be on.</summary>
    public bool ReuseCrossTenant { get; set; }
    public int RetentionDays { get; set; } = 365;
    public string Note { get; set; } = "";
}

public sealed class IntelOptions
{
    /// <summary>Record public company/contact intelligence and reuse it inside the organization that found it (org scope).</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>OFF until reuse rights (SerpAPI terms, underlying sources, privacy law) are confirmed. When off, nothing is ever read from or written to the global scope.</summary>
    public bool CrossTenantCompanyReuse { get; set; }
    /// <summary>Personal data (names, titles, channels) additionally needs its own switch: it carries privacy obligations that company data does not.</summary>
    public bool CrossTenantContactReuse { get; set; }

    // Freshness policies (days). After the window the datum is re-verified instead of trusted.
    public int CompanyIdentityDays { get; set; } = 180;
    public int CompanyAttributesDays { get; set; } = 120;
    public int ContactEmploymentDays { get; set; } = 90;
    public int EmailDays { get; set; } = 90;
    public int LinkedInDays { get; set; } = 180;
    public int BuyingSignalDays { get; set; } = 30;

    public int MaxLocalCandidates { get; set; } = 80;
    public int MinTermMatches { get; set; } = 1;

    public Dictionary<string, SourcePolicy> Sources { get; set; } = new()
    {
        [IntelSources.CompanySite] = new() { CanStore = true, ReuseCrossTenant = true, RetentionDays = 365, Note = "Own public pages; still subject to privacy review for personal data." },
        [IntelSources.SearchResult] = new() { CanStore = true, ReuseCrossTenant = false, RetentionDays = 180, Note = "SerpAPI/Google results: commercial redistribution rights unconfirmed." },
        [IntelSources.LinkedInSearchResult] = new() { CanStore = true, ReuseCrossTenant = false, RetentionDays = 180, Note = "LinkedIn data is never shared across organizations." },
    };

    public SourcePolicy PolicyFor(string source) => Sources.TryGetValue(source, out var p) ? p : new SourcePolicy { CanStore = false };
}

/// <summary>
/// Public, independently sourced company facts. By construction there is NO field for an ICP, a Fit Score, a search, a campaign, a note, a CRM state or
/// delivery history: those live only in the tenant tables.
/// </summary>
public sealed class IntelCompany
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public IntelScope Scope { get; set; }
    public Guid? OrgId { get; set; }
    public string Domain { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Industry { get; set; }
    public string? Location { get; set; }
    public string? SizeHint { get; set; }
    public string? Description { get; set; }
    public string SourceType { get; set; } = IntelSources.SearchResult;
    public string? SourceUrl { get; set; }
    public DateTimeOffset FirstSeenAt { get; set; }
    public DateTimeOffset IdentityVerifiedAt { get; set; }
    public DateTimeOffset AttributesVerifiedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public string Status { get; set; } = "active";
    /// <summary>Company-level channels (corporate emails/phones published by the company itself): never presented as an individual's channel.</summary>
    public List<IntelChannel> Channels { get; set; } = [];
}

public sealed class IntelChannel
{
    /// <summary>email | phone | linkedin</summary>
    public string Kind { get; set; } = "";
    public string Value { get; set; } = "";
    /// <summary>email: found | inferred | verified. phone: direct | corporate. linkedin: verified | potential.</summary>
    public string Class { get; set; } = "";
    public string? Pattern { get; set; }
    public string SourceType { get; set; } = IntelSources.CompanySite;
    public DateTimeOffset VerifiedAt { get; set; }
}

public sealed class IntelContact
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public IntelScope Scope { get; set; }
    public Guid? OrgId { get; set; }
    public string Domain { get; set; } = "";
    public string FullName { get; set; } = "";
    public string? Title { get; set; }
    public string? Department { get; set; }
    public string? Seniority { get; set; }
    public string? Location { get; set; }
    public string EvidenceQuote { get; set; } = "";
    public string EvidenceUrl { get; set; } = "";
    public string SourceType { get; set; } = IntelSources.CompanySite;
    public DateTimeOffset FirstSeenAt { get; set; }
    public DateTimeOffset VerifiedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public List<IntelChannel> Channels { get; set; } = [];
}

public sealed class IntelSignal
{
    public string Domain { get; set; } = "";
    public string Summary { get; set; } = "";
    public string EvidenceUrl { get; set; } = "";
    public DateTimeOffset ObservedAt { get; set; }
    public DateTimeOffset ValidUntil { get; set; }
    public IntelScope Scope { get; set; }
    public Guid? OrgId { get; set; }
}
