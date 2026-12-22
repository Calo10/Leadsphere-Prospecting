using System.Text.RegularExpressions;
using LeadSphere.Discovery.Function.Models;
using LeadSphere.Discovery.Function.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LeadSphere.Discovery.Function.Intelligence;

public sealed record LocalCompany(IntelCompany Company, bool AttributesStale, string? FreshSignal);

public interface IIntelligence
{
    bool Enabled { get; }
    /// <summary>Candidates already known to this organization (and, only when enabled and permitted, to everyone), pre-filtered by the ICP's vocabulary. Never a provider call.</summary>
    Task<IReadOnlyList<LocalCompany>> FindCompaniesAsync(Guid orgId, string icpText, CancellationToken ct);
    Task RecordCompanyAsync(Guid orgId, string domain, string name, string? industry, string? location, string? description, string sourceType, string? sourceUrl, string? buySignal, CancellationToken ct);
    /// <summary>Contacts whose employment evidence is inside the freshness window, with only their fresh channels.</summary>
    Task<IReadOnlyList<IntelContact>> GetFreshContactsAsync(Guid orgId, string domain, CancellationToken ct);
    Task RecordContactAsync(Guid orgId, string domain, AiContactData contact, CancellationToken ct);
    /// <summary>Called when the company's own pages were just read successfully: re-verifies identity and attributes at zero provider cost.</summary>
    Task RefreshCompanyAsync(Guid orgId, string domain, CancellationToken ct);
    /// <summary>Corporate emails and phones the company published itself (company channels).</summary>
    Task<IReadOnlyList<IntelChannel>> GetCompanyChannelsAsync(Guid orgId, string domain, CancellationToken ct);
    Task RecordCompanyChannelsAsync(Guid orgId, string domain, IEnumerable<string> emails, IEnumerable<string> phones, CancellationToken ct);
}

public sealed class IntelligenceService : IIntelligence
{
    private static readonly HashSet<string> Stop = new(StringComparer.OrdinalIgnoreCase)
    {
        "that", "with", "their", "from", "which", "have", "that", "need", "needs", "looking", "companies", "company", "businesses", "business", "organizations", "organization",
        "united", "states", "recently", "clear", "opportunities", "dedicated", "team", "teams", "into", "also", "more", "than", "such", "like", "about", "using", "technology",
        "providers", "small", "mid", "size", "mid-size", "services", "service", "growing", "based", "across", "within", "other", "these", "those", "where", "while", "lack",
    };

    private readonly IIntelStore _store;
    private readonly IntelOptions _o;
    private readonly ILogger<IntelligenceService> _logger;
    private readonly Func<DateTimeOffset> _now;

    public IntelligenceService(IIntelStore store, IOptions<IntelOptions> options, ILogger<IntelligenceService> logger, Func<DateTimeOffset>? clock = null)
    { _store = store; _o = options.Value; _logger = logger; _now = clock ?? (() => DateTimeOffset.UtcNow); }

    public bool Enabled => _o.Enabled;
    private bool GlobalCompanies => _o.CrossTenantCompanyReuse;
    private bool GlobalContacts => _o.CrossTenantContactReuse && _o.CrossTenantCompanyReuse;

    internal static IReadOnlyCollection<string> Terms(string icp) =>
        Regex.Split(icp.ToLowerInvariant(), "[^a-z0-9]+").Where(t => t.Length >= 4 && !Stop.Contains(t)).Distinct().Take(24).ToList();

    public async Task<IReadOnlyList<LocalCompany>> FindCompaniesAsync(Guid orgId, string icpText, CancellationToken ct)
    {
        if (!Enabled) return [];
        var terms = Terms(icpText);
        if (terms.Count == 0) return [];
        var now = _now();
        var rows = await _store.SearchCompaniesAsync(orgId, GlobalCompanies, terms, Math.Max(1, _o.MinTermMatches), _o.MaxLocalCandidates * 2, ct);
        var list = new List<LocalCompany>();
        foreach (var c in rows.GroupBy(r => r.Domain).Select(g => g.OrderByDescending(r => r.Scope == IntelScope.Org).ThenByDescending(r => r.AttributesVerifiedAt).First()))
        {
            // Identity (the domain still being that company) past its window is not trusted: live discovery re-establishes it. Attributes past their window are flagged.
            if (c.IdentityVerifiedAt.AddDays(_o.CompanyIdentityDays) <= now) continue;
            var signals = await _store.GetSignalsAsync(orgId, GlobalCompanies, c.Domain, now, ct);
            var signal = signals.OrderByDescending(s => s.ObservedAt).FirstOrDefault();
            list.Add(new LocalCompany(c, c.AttributesVerifiedAt.AddDays(_o.CompanyAttributesDays) <= now, signal is null ? null : $"{signal.Summary} (observed {signal.ObservedAt:yyyy-MM-dd})"));
            if (list.Count >= _o.MaxLocalCandidates) break;
        }
        return list;
    }

    public async Task RecordCompanyAsync(Guid orgId, string domain, string name, string? industry, string? location, string? description, string sourceType, string? sourceUrl, string? buySignal, CancellationToken ct)
    {
        domain = IntelNormalizer.Domain(domain);
        if (!Enabled || string.IsNullOrWhiteSpace(domain)) return;
        // A company (or organization) that asked not to be recorded again is never re-introduced by live discovery.
        if (await _store.IsSuppressedAsync(orgId, domain, null, ct)) return;
        var policy = _o.PolicyFor(sourceType);
        if (!policy.CanStore) return;
        var now = _now();
        var isGlobal = GlobalCompanies && policy.ReuseCrossTenant;
        var company = new IntelCompany
        {
            Scope = isGlobal ? IntelScope.Global : IntelScope.Org, OrgId = isGlobal ? null : orgId, Domain = domain, Name = name.Trim(), Industry = industry, Location = location,
            Description = description is { Length: > 1000 } d ? d[..1000] : description, SourceType = sourceType, SourceUrl = sourceUrl, FirstSeenAt = now,
            IdentityVerifiedAt = now, AttributesVerifiedAt = now, ExpiresAt = now.AddDays(policy.RetentionDays),
        };
        await _store.UpsertCompanyAsync(company, ct);
        // A buying signal is a dated observation with its evidence, valid for BuyingSignalDays: it is never inferred from the existence of the company.
        if (!string.IsNullOrWhiteSpace(buySignal) && !string.IsNullOrWhiteSpace(sourceUrl))
            await _store.UpsertSignalAsync(new IntelSignal { Domain = company.Domain, Summary = buySignal.Trim(), EvidenceUrl = sourceUrl, ObservedAt = now, ValidUntil = now.AddDays(_o.BuyingSignalDays), Scope = company.Scope, OrgId = company.OrgId }, ct);
    }

    public async Task RefreshCompanyAsync(Guid orgId, string domain, CancellationToken ct)
    {
        if (!Enabled) return;
        var now = _now();
        await _store.TouchCompanyAsync(orgId, GlobalCompanies, IntelNormalizer.Domain(domain), now, now.AddDays(_o.PolicyFor(IntelSources.CompanySite).RetentionDays), ct);
    }

    public async Task<IReadOnlyList<IntelContact>> GetFreshContactsAsync(Guid orgId, string domain, CancellationToken ct)
    {
        if (!Enabled) return [];
        var now = _now();
        domain = IntelNormalizer.Domain(domain);
        var rows = await _store.GetContactsAsync(orgId, GlobalContacts, domain, ct);
        var result = new List<IntelContact>();
        foreach (var c in rows.GroupBy(r => r.FullName.ToLowerInvariant()).Select(g => g.OrderByDescending(r => r.Scope == IntelScope.Org).First()))
        {
            if (c.VerifiedAt.AddDays(_o.ContactEmploymentDays) <= now) continue; // employment is re-verified on the company's site, not trusted
            c.Channels = c.Channels.Where(ch => ch.Kind switch
            {
                "email" => ch.VerifiedAt.AddDays(_o.EmailDays) > now,
                "linkedin" => ch.VerifiedAt.AddDays(_o.LinkedInDays) > now,
                _ => true,
            }).ToList();
            result.Add(c);
        }
        return result;
    }

    public async Task RecordContactAsync(Guid orgId, string domain, AiContactData contact, CancellationToken ct)
    {
        if (!Enabled || contact.Provenance is not { } pv || string.IsNullOrWhiteSpace(contact.FullName) || string.IsNullOrWhiteSpace(pv.Evidence)) return;
        domain = IntelNormalizer.Domain(domain);
        if (await _store.IsSuppressedAsync(orgId, domain, contact.FullName, ct)) return;
        var site = _o.PolicyFor(IntelSources.CompanySite);
        if (!site.CanStore) return;
        var now = _now();
        var channels = new List<IntelChannel>();
        if (!string.IsNullOrWhiteSpace(contact.Email) && pv.EmailStatus is "published" or "verified")
            channels.Add(new IntelChannel { Kind = "email", Value = contact.Email!, Class = pv.EmailStatus == "verified" ? "verified" : "found", SourceType = IntelSources.CompanySite, VerifiedAt = now });
        else if (pv.InferredEmail is not null)
            channels.Add(new IntelChannel { Kind = "email", Value = pv.InferredEmail, Class = "inferred", Pattern = pv.EmailPattern, SourceType = IntelSources.CompanySite, VerifiedAt = now });
        if (!string.IsNullOrWhiteSpace(contact.Phone) && pv.PhoneStatus == "direct")
            channels.Add(new IntelChannel { Kind = "phone", Value = contact.Phone!, Class = "direct", SourceType = IntelSources.CompanySite, VerifiedAt = now });
        if (!string.IsNullOrWhiteSpace(contact.LinkedInUrl))
            channels.Add(new IntelChannel { Kind = "linkedin", Value = contact.LinkedInUrl!, Class = pv.LinkedInStatus == "potential" ? "potential" : "verified",
                SourceType = pv.LinkedInStatus == "potential" ? IntelSources.LinkedInSearchResult : IntelSources.CompanySite, VerifiedAt = now });

        IntelContact Build(IntelScope scope, IEnumerable<IntelChannel> chans) => new()
        {
            Scope = scope, OrgId = scope == IntelScope.Org ? orgId : null, Domain = domain, FullName = contact.FullName!, Title = contact.JobTitle, Department = pv.Department, Seniority = pv.Seniority,
            Location = pv.Location, EvidenceQuote = pv.Evidence, EvidenceUrl = pv.SourceUrl, SourceType = IntelSources.CompanySite, FirstSeenAt = now, VerifiedAt = now, ExpiresAt = now.AddDays(site.RetentionDays), Channels = chans.ToList(),
        };

        // The organization always keeps its own full copy. A shared copy exists only when personal-data reuse is enabled AND permitted, and carries only channels whose source allows sharing.
        await _store.UpsertContactAsync(Build(IntelScope.Org, channels), ct);
        if (GlobalContacts && site.ReuseCrossTenant)
            await _store.UpsertContactAsync(Build(IntelScope.Global, channels.Where(ch => _o.PolicyFor(ch.SourceType).ReuseCrossTenant)), ct);
    }

    public async Task<IReadOnlyList<IntelChannel>> GetCompanyChannelsAsync(Guid orgId, string domain, CancellationToken ct)
    {
        if (!Enabled) return [];
        domain = IntelNormalizer.Domain(domain);
        var rows = await _store.SearchCompaniesAsync(orgId, GlobalCompanies, [domain], 1, 5, ct);
        return rows.Where(r => r.Domain == domain).OrderByDescending(r => r.Scope == IntelScope.Org).FirstOrDefault()?.Channels ?? [];
    }

    public async Task RecordCompanyChannelsAsync(Guid orgId, string domain, IEnumerable<string> emails, IEnumerable<string> phones, CancellationToken ct)
    {
        if (!Enabled) return;
        var now = _now();
        var channels = emails.Select(e => new IntelChannel { Kind = "email", Value = e, Class = "corporate", SourceType = IntelSources.CompanySite, VerifiedAt = now })
            .Concat(phones.Select(p => new IntelChannel { Kind = "phone", Value = p, Class = "corporate", SourceType = IntelSources.CompanySite, VerifiedAt = now })).ToList();
        if (channels.Count == 0) return;
        domain = IntelNormalizer.Domain(domain);
        await _store.SetCompanyChannelsAsync(IntelScope.Org, orgId, domain, channels, ct);
        if (GlobalCompanies && _o.PolicyFor(IntelSources.CompanySite).ReuseCrossTenant)
            await _store.SetCompanyChannelsAsync(IntelScope.Global, null, domain, channels, ct);
    }
}
