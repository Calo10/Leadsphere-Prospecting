namespace LeadSphere.Discovery.Function.Models;

public sealed class CompanyCandidate
{
    /// <summary>Every address published on the company's own site (including info@/sales@).</summary>
    public List<string> PublishedEmails { get; set; } = [];
    /// <summary>Numbers the site itself marks as telephone links.</summary>
    public List<string> TelPhones { get; set; } = [];
    public string Name { get; set; } = string.Empty;
    public string? Website { get; set; }
    public string? Domain { get; set; }
    public string? Industry { get; set; }
    public string? Location { get; set; }
    public string? Address { get; set; }
    public string? Description { get; set; }
    public int? EmployeeCount { get; set; }
    public List<string> Emails { get; set; } = [];
    public List<string> Phones { get; set; } = [];
    public List<string> PossiblePeopleNames { get; set; } = [];
    public List<string> JobTitles { get; set; } = [];
    public string? SourceUrl { get; set; }
    public string? RawText { get; set; }
    public string? HomepageHtml { get; set; }
    public List<string> LogoCandidateUrls { get; set; } = [];
    public Dictionary<string, string> SocialLinks { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<AiContactData> WebsiteLinkedInContacts { get; set; } = [];
    public List<AiContactData> LinkedInContacts { get; set; } = [];
}

public sealed class WebSearchResult
{
    public string Title { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string? Snippet { get; set; }
    public string? Domain { get; set; }
}

public sealed class AiExtractionResult
{
    public AiCompanyData? Company { get; set; }
    public List<AiContactData> Contacts { get; set; } = [];
    public double? FitScore { get; set; }
    public double? ConfidenceScore { get; set; }
    public string? AiSummary { get; set; }
    /// <summary>Why the company is a prospect now (AI Search research); used by the contact Fit Score rubric.</summary>
    public string? BuySignal { get; set; }
}

public sealed class AiCompanyData
{
    public string Name { get; set; } = string.Empty;
    public string? Website { get; set; }
    public string? Domain { get; set; }
    public string? Industry { get; set; }
    public string? Location { get; set; }
    public string? Address { get; set; }
    public string? Description { get; set; }
    public int? EmployeeCount { get; set; }
}

public sealed class AiContactData
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? FullName { get; set; }
    public string? Email { get; set; }
    public string? Phone { get; set; }
    public string? JobTitle { get; set; }
    public string? LinkedInUrl { get; set; }
    /// <summary>Raw search-result headline and snippet the person came from, used to check they really work at the company.</summary>
    public string? SourceTitle { get; set; }
    public string? SourceSnippet { get; set; }
    public double? FitScore { get; set; }
    public string? AiSummary { get; set; }
    /// <summary>Evidence-backed discovery details (AI Search only): where each data point comes from and how it was verified.</summary>
    public ContactProvenance? Provenance { get; set; }
}

/// <summary>
/// Source and verification state of an individual contact found by AI Search. Every field here is derived from text actually fetched from the
/// company's own site (never generated): <c>published</c> = present on a public company page, <c>unavailable</c> = not found.
/// Email patterns are used only when observed on the company's own pages, and only as a labelled inference.
/// </summary>
public sealed class ContactProvenance
{
    public string Evidence { get; set; } = string.Empty;
    public string SourceUrl { get; set; } = string.Empty;
    public string? Department { get; set; }
    public string? Seniority { get; set; }
    public string? Location { get; set; }
    /// <summary><c>published</c> (found on a public page), <c>inferred</c> (probable address from an observed company pattern, kept in <see cref="InferredEmail"/>, never in Email),
    /// <c>verified</c> (mailbox individually verified; no such verification method is connected yet), <c>unavailable</c>.</summary>
    public string EmailStatus { get; set; } = "unavailable";
    /// <summary><c>direct</c> (published for this person) or <c>unavailable</c>. Corporate numbers are company channels, never a contact phone.</summary>
    public string PhoneStatus { get; set; } = "unavailable";
    /// <summary><c>verified</c> (published on the company's page next to the person), <c>potential</c> (search result whose title carries name and company; needs confirmation) or <c>unavailable</c>.</summary>
    public string LinkedInStatus { get; set; } = "unavailable";
    public string? InferredEmail { get; set; }
    public string? EmailPattern { get; set; }
    public string? EmailPatternExample { get; set; }
    /// <summary>Contact Fit Score on a 0-100 scale (rubric in <c>ContactFitScorer</c>); <see cref="AiContactData.FitScore"/> carries the same value as 0-1.</summary>
    public int FitScore100 { get; set; }
    public string FitReason { get; set; } = string.Empty;
    /// <summary>Data confidence 0-1: how well the record is supported by its source (independent of the Fit Score).</summary>
    public double Confidence { get; set; }
    public DateTimeOffset VerifiedAt { get; set; }
}
