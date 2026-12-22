using System.Text;
using System.Text.Json;
using LeadSphere.Discovery.Function.Billing;
using LeadSphere.Discovery.Function.Infrastructure;
using LeadSphere.Discovery.Function.Models;
using LeadSphere.Discovery.Function.Options;
using LeadSphere.Discovery.Function.Repositories;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nexa.Billing.Client;

namespace LeadSphere.Discovery.Function.Services;

/// <summary>A stored company that still needs its individual contacts discovered.</summary>
public sealed record ContactTarget(Guid CompanyId, string Name, string Domain, double? CompanyFit, string? BuySignal, string? Summary, string? ModelEmail, string? ModelPhone);

public sealed record ContactStageResult(int Processed, int WithContacts, int ContactsInserted, int StillPending, bool Denied);

public static class JobStages
{
    public const string VerifyingCompanies = "verifying_companies";
    public const string DiscoveringCompanies = "discovering_companies";
    public const string FindingDecisionMakers = "finding_decision_makers";
    public const string CalculatingFit = "calculating_fit";
    public const string EnrichingContacts = "enriching_contacts";
    public const string Completed = "completed";
    public const string PartiallyCompleted = "partially_completed";
}

public interface IAiContactDiscoveryService
{
    /// <summary>Target buying-committee roles for this search (ICP-derived; falls back to a documented default when the model gives nothing usable).</summary>
    Task<RoleProfile> BuildRoleProfileAsync(SearchRecord search, CancellationToken cancellationToken);

    /// <summary>
    /// Finds, verifies, scores and stores the individual contacts of the given companies. Evidence comes only from each company's own public
    /// pages; every model call is metered with its real tokens. Never throws for one company's failure: that company stays pending.
    /// </summary>
    Task<ContactStageResult> DiscoverAsync(DiscoveryJobMessage message, SearchRecord search, IReadOnlyList<ContactTarget> targets, RoleProfile profile,
        string? locationHint, Func<string, Task> reportStage, Func<Task<bool>> isCancelled, CancellationToken cancellationToken);
}

public sealed class AiContactDiscoveryService : IAiContactDiscoveryService
{
    private readonly IContactEvidenceCollector _collector;
    private readonly ICompanyRepository _companies;
    private readonly IContactRepository _contacts;
    private readonly IEmailValidationService _emailValidation;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly OpenAiOptions _openAi;
    private readonly AIPoweredSearchOptions _options;
    private readonly IDiscoveryAiMeter? _meter;
    private readonly LeadSphere.Discovery.Function.Research.IResearchProvider? _research;
    private readonly LeadSphere.Discovery.Function.Research.ResearchOptions _researchOptions;
    private readonly ILogger<AiContactDiscoveryService> _logger;
    private readonly LeadSphere.Discovery.Function.Intelligence.IIntelligence? _intel;

    public AiContactDiscoveryService(
        IContactEvidenceCollector collector,
        ICompanyRepository companies,
        IContactRepository contacts,
        IEmailValidationService emailValidation,
        IHttpClientFactory httpClientFactory,
        IOptions<OpenAiOptions> openAi,
        IOptions<AIPoweredSearchOptions> options,
        ILogger<AiContactDiscoveryService> logger,
        IDiscoveryAiMeter? meter = null,
        LeadSphere.Discovery.Function.Research.IResearchProvider? research = null,
        IOptions<LeadSphere.Discovery.Function.Research.ResearchOptions>? researchOptions = null,
        LeadSphere.Discovery.Function.Intelligence.IIntelligence? intelligence = null)
    {
        _intel = intelligence;
        _research = research;
        _researchOptions = researchOptions?.Value ?? new LeadSphere.Discovery.Function.Research.ResearchOptions();
        _collector = collector;
        _companies = companies;
        _contacts = contacts;
        _emailValidation = emailValidation;
        _httpClientFactory = httpClientFactory;
        _openAi = openAi.Value;
        _options = options.Value;
        _meter = meter;
        _logger = logger;
    }

    // ───────────────────────── role profile ─────────────────────────

    public async Task<RoleProfile> BuildRoleProfileAsync(SearchRecord search, CancellationToken cancellationToken)
    {
        var icp = IcpText(search);
        var fallback = RoleProfile.Default(icp);
        const string system = """
            You turn a B2B search profile (ICP) into the buying-committee roles worth contacting at the target companies.
            Return ONLY JSON: {"roles":[{"label":"CTO / Technology leadership","keywords":["cto","chief technology","head of engineering"],"weight":100}],
            "departments":["engineering","procurement"]}
            Rules: 4 to 10 roles. weight is 40-100 (100 = the person who most likely buys what the ICP sells). keywords are lower-case job-title phrases
            in English and Spanish (no names). departments only from: executive, engineering, procurement, sales, marketing, hr, finance, operations, legal.
            """;
        try
        {
            var (content, _) = await ChatAsync("ai_roles", system, "Search profile (ICP):\n" + icp, 1500, cancellationToken);
            if (string.IsNullOrWhiteSpace(content)) return fallback;
            using var doc = JsonDocument.Parse(StripFence(content));
            var roles = new List<TargetRole>();
            if (doc.RootElement.TryGetProperty("roles", out var arr) && arr.ValueKind == JsonValueKind.Array)
                foreach (var r in arr.EnumerateArray().Take(12))
                {
                    var label = Str(r, "label");
                    var keys = r.TryGetProperty("keywords", out var k) && k.ValueKind == JsonValueKind.Array
                        ? k.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => ContactFitScorer.Normalize(x.GetString()!).Trim()).Where(x => x.Length >= 2).Distinct().Take(20).ToList()
                        : [];
                    var weight = r.TryGetProperty("weight", out var w) && w.TryGetInt32(out var wi) ? Math.Clamp(wi, 40, 100) : 70;
                    if (label is not null && keys.Count > 0) roles.Add(new TargetRole(label, keys, weight));
                }
            var allowed = new HashSet<string> { "executive", "engineering", "procurement", "sales", "marketing", "hr", "finance", "operations", "legal" };
            var depts = doc.RootElement.TryGetProperty("departments", out var d) && d.ValueKind == JsonValueKind.Array
                ? d.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!.ToLowerInvariant()).Where(allowed.Contains).Distinct().ToList()
                : [];
            if (roles.Count < 2) return fallback;
            // Founders/owners/CEOs are always on the buying committee of a small or mid-size company.
            if (!roles.Any(r => r.Keywords.Contains("ceo"))) roles.Add(fallback.Roles[0]);
            if (!depts.Contains("executive")) depts.Add("executive");
            return new RoleProfile(roles, depts);
        }
        catch (BillingDeniedException) { throw; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Role profile for search {SearchId} fell back to the default buying committee", search.Id);
            return fallback;
        }
    }

    // ───────────────────────── contact discovery ─────────────────────────

    private sealed record Collected(ContactTarget Target, CompanyEvidence Evidence, List<ProposedContact> Proposed, string Status, List<LeadSphere.Discovery.Function.Intelligence.IntelContact>? Reused = null);

    public async Task<ContactStageResult> DiscoverAsync(DiscoveryJobMessage message, SearchRecord search, IReadOnlyList<ContactTarget> targets, RoleProfile profile,
        string? locationHint, Func<string, Task> reportStage, Func<Task<bool>> isCancelled, CancellationToken cancellationToken)
    {
        if (targets.Count == 0) return new ContactStageResult(0, 0, 0, 0, false);

        // Pass A: public pages + one metered model call per company (bounded parallelism, soft time budget).
        await reportStage(JobStages.FindingDecisionMakers);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(Math.Max(30, _options.ContactStageBudgetSeconds)));
        var gate = new SemaphoreSlim(Math.Clamp(_options.ContactDiscoveryConcurrency, 1, 8));
        var denied = false;
        var collected = new List<Collected>();
        var sync = new object();

        var tasks = targets.Select(async target =>
        {
            await gate.WaitAsync(budget.Token).ConfigureAwait(false);
            try
            {
                if (budget.IsCancellationRequested || denied) return;
                var item = await CollectAsync(target, search, profile, budget.Token);
                if (item is not null) lock (sync) collected.Add(item);
            }
            catch (BillingDeniedException)
            {
                denied = true;
                budget.Cancel();
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { /* soft budget: the company stays pending */ }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Contact discovery for {Domain} failed; it stays pending", target.Domain);
            }
            finally { gate.Release(); }
        }).ToList();
        try { await Task.WhenAll(tasks); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        cancellationToken.ThrowIfCancellationRequested();

        // Pass B: verify against the evidence, score, validate emails, store. Sequential and idempotent per company.
        await reportStage(JobStages.CalculatingFit);
        var prepared = collected.Select(c => (c, contacts: c.Reused is not null ? Personalize(c, profile) : Prepare(c, search, profile))).ToList();
        await reportStage(JobStages.EnrichingContacts);
        await LookupLinkedInAsync(prepared.SelectMany(p => p.contacts.Select(ct => (company: p.c.Target, contact: ct))).ToList(), locationHint, cancellationToken);
        var inserted = 0;
        var withContacts = 0;
        foreach (var (c, list) in prepared)
        {
            if (await isCancelled()) break;
            var count = 0;
            foreach (var contact in list)
            {
                EmailValidationResult? validation = null;
                if (!string.IsNullOrWhiteSpace(contact.Email))
                {
                    validation = await _emailValidation.ValidateAsync(contact.Email, cancellationToken);
                    if (validation.Status is "invalid" or "disposable")
                    {
                        // The address is published but cannot receive mail: keep the person, drop the dead address.
                        contact.Email = null;
                        contact.Provenance!.EmailStatus = "unavailable";
                        validation = null;
                    }
                }
                if (contact.Provenance?.InferredEmail is { } inferred)
                {
                    // MX only proves the domain can receive mail: the address stays an inference either way, but a domain that cannot receive mail has none.
                    var mx = await _emailValidation.ValidateAsync(inferred, cancellationToken);
                    if (!mx.HasMxRecord) { contact.Provenance.InferredEmail = null; contact.Provenance.EmailPattern = null; contact.Provenance.EmailPatternExample = null; contact.Provenance.EmailStatus = "unavailable"; }
                }
                if (await _contacts.InsertEvidenceContactAsync(message.OrgId, message.SearchId, c.Target.CompanyId, contact, validation, locationHint, cancellationToken))
                {
                    count++;
                    if (_intel is { Enabled: true } && c.Reused is null)
                        try { await _intel.RecordContactAsync(message.OrgId, c.Target.Domain, contact, cancellationToken); }
                        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Intelligence write-back failed for a contact of {Domain}", c.Target.Domain); }
                }
            }
            inserted += count;
            if (count > 0) withContacts++;
            if (_intel is { Enabled: true } && c.Reused is null && c.Status == "ok")
                try { await _intel.RefreshCompanyAsync(message.OrgId, c.Target.Domain, cancellationToken); await _intel.RecordCompanyChannelsAsync(message.OrgId, c.Target.Domain, c.Evidence.Emails.Where(e => GenericEmailFilter.IsGeneric(e) && (e.EndsWith("@" + c.Evidence.Domain) || e.EndsWith("." + c.Evidence.Domain))).Take(3), c.Evidence.Phones.Values.Take(2), cancellationToken); }
                catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Intelligence channel write-back failed for {Domain}", c.Target.Domain); }
            await MarkAsync(message.OrgId, c, count, cancellationToken);
        }

        var pending = targets.Count - collected.Count;
        return new ContactStageResult(collected.Count, withContacts, inserted, pending, denied);
    }

    /// <summary>
    /// Selective enrichment: only the best-fitting contacts without a LinkedIn profile are looked up, ONE provider request per company, within the search's research budget.
    /// A result is accepted only when its title carries the person's full name and the company; it is then marked "search_result", never "published".
    /// </summary>
    private async Task LookupLinkedInAsync(List<(ContactTarget company, AiContactData contact)> items, string? locationHint, CancellationToken ct)
    {
        if (_research is null || !_researchOptions.HybridEnabled) return;
        var scope = DiscoveryBillingScope.Current;
        // One request per COMPANY: the query names up to LinkedInLookupNamesPerQuery of its best contacts, and every returned profile is matched
        // against each of them (full name in the title + company). Companies are served best contact first, within the search's research budget.
        var eligible = items
            .Where(i => string.IsNullOrWhiteSpace(i.contact.LinkedInUrl) && (i.contact.Provenance?.FitScore100 ?? 0) >= _researchOptions.LinkedInLookupMinFit)
            .OrderByDescending(i => i.contact.Provenance!.FitScore100);
        // Per person (default): one request each, best fit first. Per company (LinkedInLookupPerPerson=false): one request naming up to LinkedInLookupNamesPerQuery people.
        var groups = _researchOptions.LinkedInLookupPerPerson
            ? eligible.Select(i => new List<(ContactTarget company, AiContactData contact)> { i }).Take(_researchOptions.LinkedInLookupsPerSearch)
            : eligible
                .GroupBy(i => i.company.CompanyId)
                .Select(g => g.Take(Math.Max(1, _researchOptions.LinkedInLookupNamesPerQuery)).ToList())
                .OrderByDescending(g => g[0].contact.Provenance!.FitScore100)
                .Take(_researchOptions.LinkedInLookupsPerSearch);
        foreach (var group in groups)
        {
            if (ct.IsCancellationRequested || scope?.ResearchBudgetExhausted == true) break;
            var company = group[0].company;
            try
            {
                var names = string.Join(" OR ", group.Select(g => $"\"{g.contact.FullName}\""));
                var query = group.Count == 1
                    ? $"\"{group[0].contact.FullName}\" \"{company.Name}\" site:linkedin.com/in"
                    : $"site:linkedin.com/in \"{company.Name}\" ({names})";
                var set = await _research.SearchAsync(query, new WebSearchContext { CountryCode = "us", Language = "en" }, ct);
                if (set.Limitation is not null) break;
                foreach (var (_, contact) in group)
                {
                    var url = LinkedInLookup.Match(set.Results, contact.FullName!, company.Name, company.Domain);
                    if (url is null) continue;
                    contact.LinkedInUrl = url;
                    contact.Provenance!.LinkedInStatus = "potential";
                    contact.Provenance.Confidence = Math.Min(0.95, contact.Provenance.Confidence + 0.05);
                }
            }
            catch (BillingDeniedException) { break; }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "LinkedIn lookup failed for {Company}", company.Name); }
        }
    }

    private async Task<Collected?> CollectAsync(ContactTarget target, SearchRecord search, RoleProfile profile, CancellationToken ct)
    {
        // Untrusted host: the collector refuses anything that is not a plain public DNS name, and every connection (redirects included) is
        // restricted to public addresses by PublicHostGuard.ConnectAsync.
        if (_intel is { Enabled: true })
        {
            // Local first: contacts whose employment evidence is still fresh are reused (no crawl, no model call); the Fit Score is recomputed for THIS search below.
            var known = await _intel.GetFreshContactsAsync(search.OrgId, target.Domain, ct);
            if (known.Count > 0)
            {
                var reusedEvidence = new CompanyEvidence { Domain = target.Domain };
                foreach (var ch in await _intel.GetCompanyChannelsAsync(search.OrgId, target.Domain, ct))
                    if (ch.Kind == "email") reusedEvidence.Emails.Add(ch.Value); else if (ch.Kind == "phone") reusedEvidence.Phones[new string(ch.Value.Where(char.IsDigit).ToArray())] = ch.Value;
                return new Collected(target, reusedEvidence, [], "ok", known.ToList());
            }
        }
        var evidence = await _collector.CollectAsync(target.Domain, ct);
        if (evidence.Blocked) return new Collected(target, evidence, [], "unsafe_host");
        if (evidence.RobotsDisallowed) return new Collected(target, evidence, [], "robots_disallowed");
        if (evidence.IsEmpty) return new Collected(target, evidence, [], "no_public_pages");

        var proposed = await ProposeAsync(target, search, profile, evidence, ct);
        if (proposed is null) return null; // model call failed: stays pending, retried by the end-of-search sweep
        return new Collected(target, evidence, proposed, "ok");
    }

    private List<AiContactData> Prepare(Collected c, SearchRecord search, RoleProfile profile)
    {
        var now = DateTimeOffset.UtcNow;
        var verified = c.Proposed
            .Select(p => ContactEvidenceVerifier.Verify(p, c.Evidence))
            .Where(v => v is not null).Select(v => v!)
            .GroupBy(v => ContactFitScorer.Normalize(v.FullName))
            .Select(g => g.First())
            .ToList();

        var result = new List<AiContactData>();
        foreach (var v in verified)
        {
            var fit = ContactFitScorer.Score(v.JobTitle, profile, c.Target.CompanyFit, !string.IsNullOrWhiteSpace(c.Target.BuySignal));
            if (fit.Score < _options.MinContactFitScore) continue;
            var parts = v.FullName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            // Data confidence (separate from the Fit Score): how much of the record the source itself supports.
            var confidence = 0.55 + (v.OnTeamPage ? 0.15 : 0) + (v.Email is not null ? 0.1 : 0) + (v.LinkedInUrl is not null ? 0.1 : 0) + (v.Phone is not null ? 0.05 : 0);
            result.Add(new AiContactData
            {
                FullName = v.FullName,
                FirstName = parts[0],
                LastName = parts.Length > 1 ? string.Join(' ', parts.Skip(1)) : null,
                JobTitle = v.JobTitle,
                Email = v.Email,
                Phone = v.Phone,
                LinkedInUrl = v.LinkedInUrl,
                FitScore = Math.Round(fit.Score / 100.0, 2),
                AiSummary = fit.Reason,
                Provenance = new ContactProvenance
                {
                    Evidence = v.Evidence,
                    SourceUrl = v.SourceUrl,
                    Department = fit.Department,
                    Seniority = fit.Seniority.ToString().ToLowerInvariant(),
                    Location = v.Location,
                    EmailStatus = v.Email is null ? "unavailable" : "published",
                    PhoneStatus = v.Phone is null ? "unavailable" : "direct",
                    LinkedInStatus = v.LinkedInUrl is null ? "unavailable" : "verified",
                    FitScore100 = fit.Score,
                    FitReason = fit.Reason,
                    Confidence = Math.Min(0.95, confidence),
                    VerifiedAt = now,
                },
            });
        }
        // Probable emails: from the company's own published pattern, else (AssumeEmailPattern) the most common one; one address per person, always labelled "inferred".
        var pattern = EmailPatternInference.Observe(verified.Where(v => v.Email is not null).Select(v => (v.FullName, v.Email!)), c.Target.Domain);
        if (pattern is null && _researchOptions.AssumeEmailPattern) pattern = EmailPatternInference.Assume();
        if (pattern is not null)
            foreach (var contact in result.Where(r => string.IsNullOrWhiteSpace(r.Email)))
            {
                var guess = EmailPatternInference.Apply(pattern, contact.FullName!, c.Target.Domain);
                if (guess is null) continue;
                contact.Provenance!.InferredEmail = guess;
                contact.Provenance.EmailPattern = pattern.Name;
                contact.Provenance.EmailPatternExample = pattern.ExampleEmail;
                contact.Provenance.EmailStatus = "inferred";
            }

        ApplyPhoneFallback(result, c);

        return result.OrderByDescending(x => x.Provenance!.FitScore100).ThenByDescending(x => x.Provenance!.Confidence).Take(Math.Max(1, _options.MaxContactsPerCompany)).ToList();
    }

    /// <summary>Company main line for people with no direct number: labelled "company" (never "direct").</summary>
    private void ApplyPhoneFallback(List<AiContactData> contacts, Collected c)
    {
        if (!_researchOptions.CompanyPhoneFallback) return;
        var line = c.Evidence.Phones.Values.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(line)) return;
        foreach (var contact in contacts.Where(r => string.IsNullOrWhiteSpace(r.Phone)))
        {
            contact.Phone = line;
            if (contact.Provenance is not null) contact.Provenance.PhoneStatus = "company";
        }
    }

    /// <summary>Builds this search's contacts from previously verified public intelligence. Only the Fit Score is search-specific; evidence, channels and their classes are as verified at the source.</summary>
    private List<AiContactData> Personalize(Collected c, RoleProfile profile)
    {
        var result = new List<AiContactData>();
        foreach (var k in c.Reused!)
        {
            var fit = ContactFitScorer.Score(k.Title ?? "", profile, c.Target.CompanyFit, !string.IsNullOrWhiteSpace(c.Target.BuySignal));
            if (fit.Score < _options.MinContactFitScore) continue;
            var email = k.Channels.FirstOrDefault(x => x.Kind == "email" && x.Class is "found" or "verified");
            var inferred = email is null ? k.Channels.FirstOrDefault(x => x.Kind == "email" && x.Class == "inferred") : null;
            var phone = k.Channels.FirstOrDefault(x => x.Kind == "phone" && x.Class == "direct");
            var li = k.Channels.FirstOrDefault(x => x.Kind == "linkedin");
            var parts = k.FullName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            result.Add(new AiContactData
            {
                FullName = k.FullName, FirstName = parts[0], LastName = parts.Length > 1 ? string.Join(' ', parts.Skip(1)) : null, JobTitle = k.Title,
                Email = email?.Value, Phone = phone?.Value, LinkedInUrl = li?.Value,
                FitScore = Math.Round(fit.Score / 100.0, 2), AiSummary = fit.Reason,
                Provenance = new ContactProvenance
                {
                    Evidence = k.EvidenceQuote, SourceUrl = k.EvidenceUrl, Department = fit.Department, Seniority = fit.Seniority.ToString().ToLowerInvariant(), Location = k.Location,
                    EmailStatus = email is not null ? (email.Class == "verified" ? "verified" : "published") : inferred is not null ? "inferred" : "unavailable",
                    InferredEmail = inferred?.Value, EmailPattern = inferred?.Pattern,
                    PhoneStatus = phone is null ? "unavailable" : "direct",
                    LinkedInStatus = li is null ? "unavailable" : li.Class == "potential" ? "potential" : "verified",
                    FitScore100 = fit.Score, FitReason = fit.Reason,
                    Confidence = Math.Min(0.95, 0.55 + (email is not null ? 0.1 : 0) + (li is not null ? 0.1 : 0) + (phone is not null ? 0.05 : 0)), VerifiedAt = k.VerifiedAt,
                },
            });
        }
        ApplyPhoneFallback(result, c);
        return result.OrderByDescending(x => x.Provenance!.FitScore100).Take(Math.Max(1, _options.MaxContactsPerCompany)).ToList();
    }

    private async Task MarkAsync(Guid orgId, Collected c, int stored, CancellationToken ct)
    {
        var status = c.Status switch
        {
            "ok" => stored > 0 ? "found" : "none_found",
            var other => other,
        };
        var discovery = JsonSerializer.Serialize(new { status, contacts = stored, at = DateTimeOffset.UtcNow, pages = c.Evidence.Pages.Count });
        await _companies.MarkContactDiscoveryAsync(orgId, c.Target.CompanyId, discovery, JsonSerializer.Serialize(Channels(c)), ct);
    }

    /// <summary>
    /// Company-level contact channels (NOT individual prospects): generic inboxes and switchboards found on the site are "published"; anything
    /// the model volunteered that the site does not show is "unverified".
    /// </summary>
    private static object Channels(Collected c)
    {
        var emails = new List<object>();
        var phones = new List<object>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in c.Evidence.Emails.Where(e => GenericEmailFilter.IsGeneric(e) && (e.EndsWith("@" + c.Evidence.Domain) || e.EndsWith("." + c.Evidence.Domain))).Take(3))
            if (seen.Add(e)) emails.Add(new { value = e, status = "published" });
        if (!string.IsNullOrWhiteSpace(c.Target.ModelEmail) && c.Target.ModelEmail.Contains('@') && seen.Add(c.Target.ModelEmail.Trim().ToLowerInvariant()))
            emails.Add(new { value = c.Target.ModelEmail.Trim().ToLowerInvariant(), status = "unverified" });
        foreach (var kv in c.Evidence.Phones.Take(2)) phones.Add(new { value = kv.Value, status = "published" });
        if (phones.Count == 0 && !string.IsNullOrWhiteSpace(c.Target.ModelPhone)) phones.Add(new { value = c.Target.ModelPhone.Trim(), status = "unverified" });
        return new { emails, phones };
    }

    // ───────────────────────── model calls ─────────────────────────

    private async Task<List<ProposedContact>?> ProposeAsync(ContactTarget target, SearchRecord search, RoleProfile profile, CompanyEvidence evidence, CancellationToken ct)
    {
        const string system = """
            You extract the NAMED PEOPLE of one company from text fetched from that company's own website. You never use outside knowledge.
            Return ONLY JSON: {"contacts":[{"fullName":"Jane Doe","jobTitle":"Chief Technology Officer","location":null,"email":null,"phone":null,
            "linkedInUrl":null,"evidenceQuote":"exact text copied from the page that names the person and the title"}]}
            Rules:
            - Only people who are explicitly named in the page text together with a job title, and who work for THIS company (leaders, managers, staff on team/about/contact pages).
            - Skip testimonial authors, customers, partners, investors at other firms, blog authors and anyone whose employer is not this company.
            - evidenceQuote MUST be copied verbatim from the text (max 220 characters) and contain the person's name next to their title.
            - jobTitle exactly as written on the page. fullName exactly as written (first and last name).
            - email / phone / linkedInUrl: ONLY if the value is listed below under "found on the site" AND clearly belongs to that person. Otherwise null. Never guess, never build an email from a pattern, never use a company inbox or main phone number.
            - location only if written next to the person. Otherwise null.
            - If no person qualifies return {"contacts":[]}. Do not invent people to fill the list. At most 15 people.
            """;
        var user = new StringBuilder();
        user.AppendLine($"Company: {target.Name} ({target.Domain})");
        user.AppendLine("Why we are researching it (ICP): " + Trim(IcpText(search), 600));
        user.AppendLine("Roles that matter most for this search: " + string.Join(", ", profile.Roles.OrderByDescending(r => r.Weight).Take(8).Select(r => r.Label)));
        user.AppendLine();
        if (evidence.Emails.Count > 0) user.AppendLine("Emails found on the site: " + string.Join(", ", evidence.Emails.Take(40)));
        if (evidence.Phones.Count > 0) user.AppendLine("Phones found on the site: " + string.Join(", ", evidence.Phones.Values.Take(20)));
        if (evidence.LinkedIn.Count > 0)
            user.AppendLine("Personal LinkedIn links found on the site: " + string.Join(" | ", evidence.LinkedIn.Take(30).Select(l => $"{l.AnchorName ?? "?"} → {l.Url}")));
        user.AppendLine();
        user.AppendLine("PAGE TEXT:");
        user.AppendLine(evidence.CombinedText);

        var (content, finish) = await ChatAsync("ai_contacts", system, user.ToString(), 6000, ct);
        if (string.IsNullOrWhiteSpace(content))
            return string.Equals(finish, "length", StringComparison.OrdinalIgnoreCase) ? [] : null;
        return Parse(content);
    }

    public static List<ProposedContact> Parse(string content)
    {
        try
        {
            using var doc = JsonDocument.Parse(StripFence(content));
            var root = doc.RootElement;
            JsonElement arr = default;
            if (root.ValueKind == JsonValueKind.Array) arr = root;
            else if (!(root.TryGetProperty("contacts", out arr) && arr.ValueKind == JsonValueKind.Array)) return [];
            return arr.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).Take(20).Select(e => new ProposedContact
            {
                FullName = Str(e, "fullName"),
                JobTitle = Str(e, "jobTitle"),
                Location = Str(e, "location"),
                Email = Str(e, "email"),
                Phone = Str(e, "phone"),
                LinkedInUrl = Str(e, "linkedInUrl"),
                EvidenceQuote = Str(e, "evidenceQuote"),
            }).ToList();
        }
        catch (JsonException) { return []; }
    }

    private async Task<(string? Content, string? Finish)> ChatAsync(string operation, string system, string user, int maxTokens, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_openAi.ApiKey)) throw new InvalidOperationException("OpenAI:ApiKey is not configured.");
        var useAzure = string.Equals(_openAi.Provider, "Azure", StringComparison.OrdinalIgnoreCase);
        var payload = new Dictionary<string, object?>
        {
            ["messages"] = new object[] { new { role = "system", content = system }, new { role = "user", content = user } },
            ["max_completion_tokens"] = maxTokens,
            ["response_format"] = new { type = "json_object" },
            // Structured extraction from supplied text needs little reasoning; configurable per operation (see OpenAI:ReasoningEffort).
            ["reasoning_effort"] = _openAi.ReasoningEffortFor(operation) ?? "low",
        };
        if (!useAzure) payload["model"] = _openAi.Model;

        var client = _httpClientFactory.CreateClient("OpenAI");
        using var request = new HttpRequestMessage(HttpMethod.Post, useAzure
            ? new Uri($"{_openAi.Endpoint.TrimEnd('/')}/openai/deployments/{_openAi.Deployment}/chat/completions?api-version={_openAi.ApiVersion}")
            : new Uri(new Uri(_openAi.BaseUrl, UriKind.Absolute), "chat/completions"));
        if (useAzure) request.Headers.TryAddWithoutValidation("api-key", _openAi.ApiKey);
        else request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {_openAi.ApiKey}");
        request.Content = new StringContent(JsonSerializer.Serialize(payload, JsonDefaults.Web), Encoding.UTF8, "application/json");

        async Task<(int Status, string Body)> Send(CancellationToken token)
        {
            // HttpRequestMessage is single-use: a metered call is sent exactly once.
            using var response = await client.SendAsync(request, token);
            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(token));
        }

        var (status, body) = _meter is null
            ? await Send(ct)
            : await _meter.InvokeAsync(operation, _openAi.Deployment, system, user, maxTokens, Send, ct);
        if (status is < 200 or >= 300)
        {
            _logger.LogWarning("{Operation} model call failed with status {Status}", operation, status);
            return (null, null);
        }
        using var doc = JsonDocument.Parse(body);
        var choice = doc.RootElement.GetProperty("choices")[0];
        var finish = choice.TryGetProperty("finish_reason", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;
        var text = choice.GetProperty("message").TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        return (text, finish);
    }

    // ───────────────────────── helpers ─────────────────────────

    private static string IcpText(SearchRecord search)
    {
        var sb = new StringBuilder(SearchFeedbackSignals.OriginalProfile(search.ProfileDescription));
        if (search.Criteria is not null)
        {
            if (!string.IsNullOrWhiteSpace(search.Criteria.Industry)) sb.Append(" Industry: ").Append(search.Criteria.Industry).Append('.');
            if (!string.IsNullOrWhiteSpace(search.Criteria.Tags)) sb.Append(" Tags: ").Append(search.Criteria.Tags).Append('.');
            if (!string.IsNullOrWhiteSpace(search.Criteria.Notes)) sb.Append(" Notes: ").Append(search.Criteria.Notes).Append('.');
        }
        return sb.ToString();
    }

    private static string Trim(string value, int max) => value.Length <= max ? value : value[..max];

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(p.GetString()) ? p.GetString()!.Trim() : null;

    private static string StripFence(string content)
    {
        var t = content.Trim();
        if (!t.StartsWith("```", StringComparison.Ordinal)) return t;
        var nl = t.IndexOf('\n');
        if (nl < 0) return t;
        t = t[(nl + 1)..];
        var end = t.LastIndexOf("```", StringComparison.Ordinal);
        return (end >= 0 ? t[..end] : t).Trim();
    }
}


/// <summary>Accepts a LinkedIn profile from search results only when its title shows the person's full name and the company.</summary>
public static class LinkedInLookup
{
    public static string? Match(IEnumerable<WebSearchResult> results, string fullName, string companyName, string domain)
    {
        var nameTokens = Tokens(fullName);
        if (nameTokens.Length < 2) return null;
        var companyTokens = Tokens(companyName).Where(t => t.Length >= 3).ToArray();
        var label = Tokens(domain.Split('.')[0]).FirstOrDefault();
        foreach (var r in results)
        {
            var url = LinkedInContactUrl.NormalizePersonal(r.Url);
            if (url is null) continue;
            var text = " " + string.Join(' ', Tokens((r.Title ?? "") + " " + (r.Snippet ?? ""))) + " ";
            var title = " " + string.Join(' ', Tokens(r.Title ?? "")) + " ";
            if (!nameTokens.All(t => title.Contains(" " + t + " "))) continue;
            var companyHit = (companyTokens.Length > 0 && companyTokens.Any(t => text.Contains(" " + t + " "))) || (label is { Length: >= 4 } && text.Contains(label));
            if (companyHit) return url;
        }
        return null;
    }

    private static string[] Tokens(string value) =>
        System.Text.RegularExpressions.Regex.Split(ContactFitScorer.Normalize(value), @"[^a-z0-9]+").Where(t => t.Length > 0).ToArray();
}
