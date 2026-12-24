using System.Diagnostics;
using LeadSphere.Discovery.Function.Models;
using LeadSphere.Discovery.Function.Options;
using LeadSphere.Discovery.Function.Repositories;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LeadSphere.Discovery.Function.Services;

/// <summary>
/// Contacts for companies found by AI Search, using the SAME pipeline as the original web search: decision makers from LinkedIn results, plus the
/// email / phone / profile links published on the company's own website. A company with no reachable person keeps one "Company contact" row.
/// LinkedIn lookups are bounded by the per-job web search budget (<see cref="DiscoveryOptions.MaxWebSearchCallsPerSearch"/>).
/// </summary>
public interface ICompanyContactStage
{
    Task<int> RunAsync(DiscoveryJobMessage message, IReadOnlyList<ContactTarget> targets, string? locationHint, CancellationToken cancellationToken);
}

public sealed class CompanyContactStage : ICompanyContactStage
{
    private const int ScrapeParallelism = 6;

    private readonly IWebScraperService _scraper;
    private readonly ILinkedInPeopleDiscoveryService _people;
    private readonly IContactDataEnrichmentService _enrichment;
    private readonly IEmailValidationService _emails;
    private readonly IContactRepository _contacts;
    private readonly DiscoveryOptions _options;
    private readonly ILogger<CompanyContactStage> _logger;
    private readonly Stopwatch _clock = new();

    public CompanyContactStage(IWebScraperService scraper, ILinkedInPeopleDiscoveryService people, IContactDataEnrichmentService enrichment,
        IEmailValidationService emails, IContactRepository contacts, IOptions<DiscoveryOptions> options, ILogger<CompanyContactStage> logger)
    { _scraper = scraper; _people = people; _enrichment = enrichment; _emails = emails; _contacts = contacts; _options = options.Value; _logger = logger; }

    public async Task<int> RunAsync(DiscoveryJobMessage message, IReadOnlyList<ContactTarget> targets, string? locationHint, CancellationToken cancellationToken)
    {
        if (!_clock.IsRunning) _clock.Start();
        using var gate = new SemaphoreSlim(ScrapeParallelism);
        var sites = await Task.WhenAll(targets.Select(async t =>
        {
            await gate.WaitAsync(cancellationToken);
            try { return (Target: t, Site: await ScrapeAsync(t, locationHint, cancellationToken)); }
            finally { gate.Release(); }
        }));

        var inserted = 0;
        foreach (var (target, site) in sites)
        {
            var companyLinkedIn = site?.SocialLinks.GetValueOrDefault("linkedin");
            var stored = 0;
            if (site is not null)
            {
                try
                {
                    var found = await _people.DiscoverDecisionMakersAsync(target.Name, target.Domain, companyLinkedIn, cancellationToken);
                    var people = ContactQualityFilter.MergeAndRank(found, site.WebsiteLinkedInContacts, companyLinkedIn)
                        .Take(Math.Max(1, _options.MaxContactsPerCompany)).ToList();
                    await _enrichment.EnrichAsync(people, site, target.Name, locationHint, cancellationToken, allowWebLookup: false);
                    foreach (var person in people.Where(ContactQualityFilter.IsQualityContact).Where(ContactQualityFilter.HasReachableChannel))
                    {
                        var validation = string.IsNullOrWhiteSpace(person.Email) ? null : await _emails.ValidateAsync(person.Email!, cancellationToken);
                        if (validation?.Status is "invalid" or "disposable") continue;
                        if (await _contacts.InsertAsync(message.OrgId, message.SearchId, target.CompanyId, person, validation, locationHint, companyLinkedIn, cancellationToken))
                            stored++;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not Nexa.Billing.Client.BillingDeniedException)
                {
                    _logger.LogWarning(ex, "Contact lookup failed for {Domain}", target.Domain);
                }
            }

            if (stored == 0)
            {
                var email = target.ModelEmail ?? site?.Emails.FirstOrDefault();
                var phone = site?.Phones.FirstOrDefault() ?? target.ModelPhone;
                if (!string.IsNullOrWhiteSpace(email) || !string.IsNullOrWhiteSpace(phone))
                {
                    var company = new AiContactData { FullName = target.Name, FirstName = target.Name, Email = email, Phone = phone, JobTitle = "Company contact", AiSummary = target.BuySignal };
                    if (await _contacts.InsertAsync(message.OrgId, message.SearchId, target.CompanyId, company, emailValidation: null, locationHint, companyLinkedIn, cancellationToken))
                        stored++;
                }
            }
            inserted += stored;
        }
        return inserted;
    }

    /// <summary>Null when the site cannot be read or the time budget is spent (the company then keeps the researched contact).</summary>
    private async Task<CompanyCandidate?> ScrapeAsync(ContactTarget target, string? locationHint, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(target.Domain) || _clock.Elapsed.TotalSeconds > _options.WebsiteContactsMaxSeconds) return null;
        try
        {
            return await _scraper.ScrapeCompanyAsync(new WebSearchResult { Title = target.Name, Url = $"https://{target.Domain}", Snippet = target.Summary }, locationHint, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not read the website of {Domain}", target.Domain);
            return null;
        }
    }
}
