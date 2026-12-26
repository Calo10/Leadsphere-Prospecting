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
                    var (brand, country) = ContactVerification.SplitCountry(ContactVerification.CleanName(target.Name), target.Name);
                    var found = await _people.DiscoverDecisionMakersAsync(brand, target.Domain, companyLinkedIn, cancellationToken, country);
                    // Only people whose own headline places them at this company (the search also returns anyone who merely mentions it).
                    var employed = found.Where(p => ContactVerification.WorksAt(p, brand, target.Domain)).ToList();
                    var people = ContactQualityFilter.MergeAndRank(employed, site.WebsiteLinkedInContacts, companyLinkedIn)
                        .Take(Math.Max(1, _options.MaxContactsPerCompany)).ToList();
                    // No guessed addresses and no per-person web lookups: only what the company publishes.
                    await _enrichment.EnrichAsync(people, site, target.Name, locationHint, cancellationToken, allowWebLookup: false, allowGuess: false);
                    var inbox = await CompanyInboxAsync(target, site, cancellationToken);
                    var line = ContactVerification.CompanyPhone(site);
                    foreach (var person in people.Where(ContactQualityFilter.IsQualityContact))
                    {
                        person.Email = string.IsNullOrWhiteSpace(person.Email) ? inbox : person.Email;
                        person.Phone = line;
                        if (!ContactQualityFilter.HasReachableChannel(person)) continue;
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
                // Published on the site first; the researched address only if its domain really receives mail.
                var email = await CompanyInboxAsync(target, site, cancellationToken);
                var phone = site is null ? null : ContactVerification.CompanyPhone(site);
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

    /// <summary>The company's general address: published on its site first, else the researched one, only when the company site actually answers.</summary>
    private async Task<string?> CompanyInboxAsync(ContactTarget target, CompanyCandidate? site, CancellationToken cancellationToken)
    {
        var published = site is null ? null : ContactVerification.CompanyEmail(site);
        // A site we could not read proves nothing about the domain: never store a researched address for it.
        if (published is not null || string.IsNullOrEmpty(site?.HomepageHtml) || string.IsNullOrWhiteSpace(target.ModelEmail)) return published;
        return (await _emails.ValidateAsync(target.ModelEmail!, cancellationToken)).Status is "valid" or "risky" ? target.ModelEmail : null;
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

/// <summary>Rules that keep only contact data that can be traced to the company.</summary>
public static class ContactVerification
{
    private static readonly string[] InboxOrder = ["sales", "ventas", "info", "contact", "contacto", "hello", "hola"];

    private static readonly string[] Countries =
    [
        "Costa Rica", "Panamá", "Panama", "Guatemala", "El Salvador", "Honduras", "Nicaragua", "República Dominicana", "Dominican Republic", "Puerto Rico",
        "México", "Mexico", "Colombia", "Perú", "Peru", "Chile", "Argentina", "Ecuador", "Uruguay", "Paraguay", "Bolivia", "Venezuela", "Brasil", "Brazil",
        "United States", "Canada", "España", "Spain",
    ];

    /// <summary>"Grey Group Costa Rica" is a company ("Grey Group") in a place: searching the whole string finds nobody.</summary>
    public static (string Brand, string? Country) SplitCountry(string cleanName, string fullName)
    {
        var country = Countries.FirstOrDefault(c => fullName.Contains(c, StringComparison.OrdinalIgnoreCase));
        if (country is null) return (cleanName, null);
        var brand = System.Text.RegularExpressions.Regex.Replace(cleanName, System.Text.RegularExpressions.Regex.Escape(country), "", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim(' ', '-', ',');
        return brand.Length >= 3 ? (brand, country) : (cleanName, null);
    }

    public static bool WorksAt(AiContactData person, string companyName, string domain)
    {
        var headline = Normalize(person.SourceTitle);
        var snippet = Normalize(person.SourceSnippet);
        var names = new[] { Normalize(CleanName(companyName)), Normalize(domain.Split('.')[0]) }.Where(n => n.Length >= 4).Distinct().ToList();
        if (System.Text.RegularExpressions.Regex.IsMatch(headline, @"\b(former|formerly|ex|anterior)\b")) return false;
        // The headline names the company, or the profile snippet states it as the current experience.
        return names.Any(n => Contains(headline, n) || Contains(snippet, "experience " + n) || Contains(snippet, "experiencia " + n));
    }

    public static string? CompanyEmail(CompanyCandidate site) =>
        InboxOrder.Select(p => site.PublishedEmails.FirstOrDefault(e => e.StartsWith(p + "@", StringComparison.OrdinalIgnoreCase))).FirstOrDefault(e => e is not null);

    public static string? CompanyPhone(CompanyCandidate site) =>
        site.TelPhones.FirstOrDefault(IsPlausiblePhone) ?? site.Phones.FirstOrDefault(p => p.StartsWith('+') && IsPlausiblePhone(p));

    public static bool IsPlausiblePhone(string phone)
    {
        var digits = new string(phone.Where(char.IsDigit).ToArray());
        return digits.Length is >= 8 and <= 13 && !System.Text.RegularExpressions.Regex.IsMatch(digits, @"(20[12]\d){2}");
    }

    public static string CleanName(string name) =>
        System.Text.RegularExpressions.Regex.Replace(System.Text.RegularExpressions.Regex.Replace(name, @"\s*[\(\|–].*$| - .*$", ""), @"\b(inc|llc|ltd|s\.a\.|sa|corp|corporation|company)\b\.?|\s+CR$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();

    private static string Normalize(string? value) =>
        string.Join(' ', System.Text.RegularExpressions.Regex.Split((value ?? "").ToLowerInvariant(), @"[^\p{L}\p{Nd}]+").Where(t => t.Length > 0));

    private static bool Contains(string haystack, string needle) => (" " + haystack + " ").Contains(" " + needle + " ", StringComparison.Ordinal);
}
