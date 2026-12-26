using System.Text;
using System.Text.Json;
using LeadSphere.Discovery.Function.Infrastructure;
using LeadSphere.Discovery.Function.Models;
using LeadSphere.Discovery.Function.Options;
using LeadSphere.Discovery.Function.Repositories;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LeadSphere.Discovery.Function.Services;

public interface IAiPoweredDiscoveryService
{
    Task<(int CompaniesInserted, int ContactsInserted)> RunAsync(
        DiscoveryJobMessage message,
        SearchRecord search,
        WebSearchContext searchContext,
        string? locationHint,
        bool isPretest,
        Func<DiscoveryJobMessage, int, int, CancellationToken, Task<bool>> tryAbort,
        CancellationToken cancellationToken);
}

/// <summary>
/// Claude-style AIPowered discovery: only Azure OpenAI (leadsphere-discovery) research loops.
/// No SerpAPI / Bing / Google CSE / scrape web-search path.
/// </summary>
/// <summary>The delivery used its time slice; progress is checkpointed and the message must be abandoned for redelivery.</summary>
public sealed class ResearchSliceElapsedException : Exception { public ResearchSliceElapsedException() : base("Research slice elapsed; resumable.") { } }

public sealed class AiPoweredDiscoveryService : IAiPoweredDiscoveryService
{
    private readonly ICompanyRepository _companies;
    private readonly IContactRepository _contacts;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly OpenAiOptions _openAi;
    private readonly AIPoweredSearchOptions _options;
    private readonly ILogger<AiPoweredDiscoveryService> _logger;

    public AiPoweredDiscoveryService(
        ICompanyRepository companies,
        IContactRepository contacts,
        IHttpClientFactory httpClientFactory,
        IOptions<OpenAiOptions> openAi,
        IOptions<AIPoweredSearchOptions> options,
        ILogger<AiPoweredDiscoveryService> logger,
        LeadSphere.Discovery.Function.Billing.IDiscoveryAiMeter? meter = null,
        IDiscoveryJobRepository? jobs = null,
        IAiContactDiscoveryService? contactDiscovery = null,
        LeadSphere.Discovery.Function.Research.IGroundedCompanyDiscovery? grounded = null,
        IOptions<LeadSphere.Discovery.Function.Research.ResearchOptions>? research = null,
        ICompanyContactStage? websiteContacts = null,
        IOptions<DiscoveryOptions>? discovery = null)
    {
        _websiteContacts = discovery?.Value.WebsiteContacts == false ? null : websiteContacts;
        _grounded = grounded;
        _research = research?.Value ?? new LeadSphere.Discovery.Function.Research.ResearchOptions();
        _contactDiscovery = contactDiscovery;
        _meter = meter;
        _jobs = jobs;
        _companies = companies;
        _contacts = contacts;
        _httpClientFactory = httpClientFactory;
        _openAi = openAi.Value;
        _options = options.Value;
        _logger = logger;
    }

    private readonly LeadSphere.Discovery.Function.Billing.IDiscoveryAiMeter? _meter;
    private readonly IDiscoveryJobRepository? _jobs;
    private readonly IAiContactDiscoveryService? _contactDiscovery;
    private readonly ICompanyContactStage? _websiteContacts;
    private readonly LeadSphere.Discovery.Function.Research.IGroundedCompanyDiscovery? _grounded;
    private readonly LeadSphere.Discovery.Function.Research.ResearchOptions _research;

    public async Task<(int CompaniesInserted, int ContactsInserted)> RunAsync(
        DiscoveryJobMessage message,
        SearchRecord search,
        WebSearchContext searchContext,
        string? locationHint,
        bool isPretest,
        Func<DiscoveryJobMessage, int, int, CancellationToken, Task<bool>> tryAbort,
        CancellationToken cancellationToken)
    {
        var maxCompanies = isPretest
            ? Math.Max(1, Math.Min(5, _options.MaxCompaniesPerSearch))
            : Math.Max(1, _options.MaxCompaniesPerSearch);
        var batchSize = isPretest
            ? maxCompanies
            : Math.Clamp(_options.CompaniesPerBatch, 5, 20);
        var maxBatches = isPretest
            ? 1
            : Math.Max(1, _options.MaxResearchBatches);
        var minTarget = isPretest
            ? maxCompanies
            : Math.Clamp(_options.MinCompaniesTarget, 1, maxCompanies);

        var sliceClock = System.Diagnostics.Stopwatch.StartNew();
        var companiesInserted = 0;
        var contactsInserted = 0;
        var seenDomains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var emptyEnrichment = new CompanyEnrichmentData();
        var staleBatches = 0;
        var maxStale = Math.Max(3, _options.MaxStaleBatches);
        var recoveries = 0;
        var maxRecoveries = Math.Max(0, _options.MaxRecoveryCalls);
        var lastOutcome = ResearchOutcome.Ok;
        var capacityReached = false;
        // Individual contacts: found from each company's own public pages after the company is stored (see AiContactDiscoveryService).
        var contactStageOn = _options.EnableContactDiscovery && _contactDiscovery is not null;
        RoleProfile? roleProfile = null;
        var contactsPending = 0;
        var contactDenied = false;

        _logger.LogInformation(
            "AIPoweredSearch {SearchId} model-only research: target {Target}, batchSize {BatchSize}, maxBatches {MaxBatches}",
            search.Id,
            minTarget,
            batchSize,
            maxBatches);

        // Hybrid research: companies come from real provider results (SerpAPI) classified by the model; the model alone is never a source of facts.
        var hybridOn = _grounded is not null && _research.HybridEnabled && !isPretest;
        // Never offer an organization a company it already holds as a new discovery (also keeps local candidates from being paid for twice).
        if (hybridOn) foreach (var held in await _companies.GetDomainsAsync(message.OrgId, cancellationToken)) seenDomains.Add(held);
        string? researchLimitation = null;
        var rscope = LeadSphere.Discovery.Function.Billing.DiscoveryBillingScope.Current;
        if (hybridOn && rscope is not null && rscope.ResearchQueryBudget is null)
        {
            var depth = rscope.MaxCompanies ?? minTarget;
            rscope.ResearchQueryBudget = Math.Min(Math.Max(1, _research.MaxQueriesPerSearch), (int)Math.Ceiling(depth * _research.QueriesPerDepthCompany));
        }
        var discoveryQueryCap = rscope?.ResearchQueryBudget is { } rb ? (int)Math.Ceiling(rb * _research.DiscoveryShare) : int.MaxValue;

        async Task ReportStageAsync(string stage)
        {
            if (_jobs is null || isPretest) return;
            try { await _jobs.SetStageAsync(message.OrgId, message.JobId, stage, cancellationToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Could not record stage {Stage}", stage); }
        }

        async Task<int> RunContactStageAsync(IReadOnlyList<ContactTarget> targets)
        {
            if (!contactStageOn || contactDenied || targets.Count == 0) return 0;
            try
            {
                roleProfile ??= await _contactDiscovery!.BuildRoleProfileAsync(search, cancellationToken);
                var result = await _contactDiscovery!.DiscoverAsync(message, search, targets, roleProfile, locationHint, ReportStageAsync,
                    async () => await tryAbort(message, companiesInserted, contactsInserted, cancellationToken), cancellationToken);
                contactsPending += result.StillPending;
                if (result.Denied) contactDenied = true;
                _logger.LogInformation(
                    "AIPoweredSearch {SearchId} contacts: {Processed}/{Targets} companies researched, {With} with contacts, {Contacts} contacts stored, {Pending} pending",
                    search.Id, result.Processed, targets.Count, result.WithContacts, result.ContactsInserted, result.StillPending);
                return result.ContactsInserted;
            }
            catch (Nexa.Billing.Client.BillingDeniedException)
            {
                contactDenied = true; // contacts stop; the companies already stored are kept (partially completed)
                return 0;
            }
        }

        // Resume: companies stored by an earlier delivery of this job whose contact discovery never finished.
        if (contactStageOn && !isPretest)
        {
            var carried = await _companies.GetPendingContactCompaniesAsync(message.OrgId, message.SearchId, cancellationToken);
            if (carried.Count > 0)
                contactsInserted += await RunContactStageAsync(carried.Select(c => new ContactTarget(c.Id, c.Name, c.Domain, c.FitScore, c.BuySignal, c.AiSummary, null, null)).ToList());
        }

        // Redelivery of a sliced hybrid search: what earlier deliveries stored counts toward the target (the plan checkpoint continues the research).
        if (hybridOn)
        {
            var existing = await _companies.CountBySearchAsync(message.OrgId, message.SearchId, cancellationToken);
            companiesInserted = Math.Min(existing, maxCompanies);
        }
        var slicedOut = false;

        for (var batch = 1; batch <= maxBatches && companiesInserted < maxCompanies; batch++)
        {
            if (hybridOn && sliceClock.Elapsed.TotalSeconds > Math.Max(60, _options.SliceSeconds) && message.DeliveryCount <= _options.MaxSliceDeliveries)
            {
                slicedOut = true;
                break;
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (await tryAbort(message, companiesInserted, contactsInserted, cancellationToken))
                return (companiesInserted, contactsInserted);

            await ReportStageAsync(JobStages.DiscoveringCompanies);
            var remaining = maxCompanies - companiesInserted;
            var askFor = Math.Min(batchSize, remaining);
            // Search depth (Enforced): companies analyzed by the whole logical search, redeliveries included. Never exceeded by a batch.
            var scope = LeadSphere.Discovery.Function.Billing.DiscoveryBillingScope.Current;
            if (scope?.MaxCompanies is not null)
            {
                askFor = Math.Min(askFor, scope.RemainingDepth(int.MaxValue));
                if (askFor <= 0)
                {
                    _logger.LogInformation("AIPoweredSearch {SearchId} reached the search depth of the plan ({Depth} companies analyzed)", search.Id, scope.MaxCompanies);
                    break;
                }
            }
            List<SynthesizedLead> leads;
            if (hybridOn)
            {
                LeadSphere.Discovery.Function.Research.GroundedBatch gb;
                try
                {
                    gb = await _grounded!.NextBatchAsync(search, searchContext, askFor, seenDomains, discoveryQueryCap, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not Nexa.Billing.Client.BillingDeniedException)
                {
                    _logger.LogWarning(ex, "AIPoweredSearch {SearchId} grounded research failed", search.Id);
                    researchLimitation = "provider_unavailable";
                    break;
                }
                await ReportStageAsync(JobStages.VerifyingCompanies);
                leads = gb.Leads.Select(g => new SynthesizedLead
                {
                    Company = g.Company, SourceUrl = g.SourceUrl, FitScore = g.Fit, ConfidenceScore = 0.8, AiSummary = g.Summary, BuySignal = g.BuySignal,
                }).ToList();
                if (rscope is not null) { rscope.LocalCandidates += gb.LocalCandidates; rscope.LocalAccepted += gb.LocalAccepted; }
                if (gb.LocalCandidates > 0 || gb.LocalAccepted > 0)
                    _logger.LogInformation("AIPoweredSearch {SearchId} local intelligence: {Candidates} candidates, {Accepted} accepted, {Requests} provider requests", search.Id, gb.LocalCandidates, gb.LocalAccepted, gb.Requests);
                if (gb.Limitation is not null) researchLimitation = gb.Limitation;
                if (leads.Count == 0) break;
            }
            else
            try
            {
                var (first, outcome) = await ResearchBatchAsync(
                    search,
                    askFor,
                    seenDomains,
                    seenNames,
                    companiesInserted,
                    minTarget,
                    batch,
                    cancellationToken);
                leads = first;
                // Bounded recovery (Phase 6.2): at most ONE extra call per batch and at most MaxRecoveryCalls per search. Every call is
                // metered with its real tokens; the customer's search unit is never charged again; depth and capacity still apply.
                if (outcome != ResearchOutcome.Ok && recoveries < maxRecoveries && !isPretest)
                {
                    recoveries++;
                    var retryAsk = outcome == ResearchOutcome.Truncated ? Math.Max(5, askFor / 2) : askFor;
                    var retryAngle = outcome == ResearchOutcome.GenuineEmpty
                        ? "No special angle: any further companies that match the ICP and are not excluded."
                        : null;
                    _logger.LogInformation("AIPoweredSearch {SearchId} batch {Batch}: {Outcome}; recovery {Used}/{Max} (ask {Ask})",
                        search.Id, batch, outcome, recoveries, maxRecoveries, retryAsk);
                    (leads, outcome) = await ResearchBatchAsync(search, retryAsk, seenDomains, seenNames, companiesInserted, minTarget, batch,
                        cancellationToken, retryAngle);
                }
                lastOutcome = outcome;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Keep going toward 500 even if one model call times out / fails.
                staleBatches++;
                _logger.LogWarning(
                    ex,
                    "AIPoweredSearch {SearchId} batch {Batch} model call failed; stale={Stale}/{MaxStale}, inserted={Inserted}",
                    search.Id,
                    batch,
                    staleBatches,
                    maxStale,
                    companiesInserted);
                if (staleBatches >= maxStale)
                    break;
                continue;
            }

            _logger.LogInformation(
                "AIPoweredSearch {SearchId} batch {Batch}/{MaxBatches}: model returned {Count} leads (inserted {Inserted}/{Target})",
                search.Id,
                batch,
                maxBatches,
                leads.Count,
                companiesInserted,
                minTarget);

            if (scope is not null)
            {
                // Everything the model returned was analyzed (paid), whether or not it is stored; never more than what was asked for.
                if (leads.Count > askFor) leads = leads.Take(askFor).ToList();
                scope.AnalyzedCompanies += leads.Count;
                await PersistAnalyzedAsync(message, scope, cancellationToken);
            }

            var insertedThisBatch = 0;
            var batchTargets = new List<ContactTarget>();
            foreach (var lead in leads)
            {
                if (companiesInserted >= maxCompanies)
                    break;
                if (await tryAbort(message, companiesInserted, contactsInserted, cancellationToken))
                    return (companiesInserted, contactsInserted);

                if (lead.Company is null || string.IsNullOrWhiteSpace(lead.Company.Name))
                    continue;
                if (lead.FitScore is < 0.25)
                    continue;

                var nameKey = lead.Company.Name.Trim();
                if (!seenNames.Add(nameKey))
                    continue;

                var domain = FirstNonEmpty(
                    lead.Company.Domain,
                    DomainNormalizer.ExtractDomain(lead.Company.Website),
                    DomainNormalizer.ExtractDomain(lead.SourceUrl));
                if (!string.IsNullOrWhiteSpace(domain))
                {
                    if (!seenDomains.Add(domain))
                        continue;
                    if (await _companies.ExistsByDomainAsync(message.OrgId, domain, cancellationToken))
                        continue;
                    lead.Company.Domain = domain;
                }

                if (IsRejectedByFeedback(search, domain, lead.Company.Name))
                    continue;

                lead.Company.Website ??= lead.SourceUrl;

                var storedId = await _companies.InsertWithinCapacityAsync(
                    message.OrgId,
                    message.SearchId,
                    lead.Company,
                    new AiExtractionResult
                    {
                        Company = lead.Company,
                        Contacts = [],
                        FitScore = lead.FitScore,
                        ConfidenceScore = lead.ConfidenceScore,
                        AiSummary = lead.AiSummary,
                        BuySignal = lead.BuySignal
                    },
                    emptyEnrichment,
                    scope?.ProspectLimit,
                    cancellationToken);
                if (storedId is not { } companyId)
                {
                    // Stored-prospect capacity full (checked atomically): stop before any further paid research.
                    capacityReached = true;
                    break;
                }
                companiesInserted++;
                insertedThisBatch++;

                // A generic company inbox or switchboard is a company channel, never an individual prospect: it is kept in the company's
                // metadata (status "unverified" until the site shows it) instead of a fake "Company contact" row.
                if (!contactStageOn && _websiteContacts is not null && !isPretest && search.TargetContacts && !string.IsNullOrWhiteSpace(lead.Company.Domain))
                {
                    batchTargets.Add(new ContactTarget(companyId, lead.Company.Name, lead.Company.Domain!, lead.FitScore, lead.BuySignal, lead.AiSummary, lead.Email, lead.Phone));
                }
                else if (!contactStageOn)
                {
                    // Original behaviour: the company's email / phone from research is stored as its contact.
                    if (!string.IsNullOrWhiteSpace(lead.Email) || !string.IsNullOrWhiteSpace(lead.Phone))
                    {
                        var contact = new AiContactData
                        {
                            FullName = lead.Company.Name,
                            FirstName = lead.Company.Name,
                            Email = lead.Email,
                            Phone = lead.Phone,
                            JobTitle = "Company contact",
                            AiSummary = lead.BuySignal
                        };
                        if (await _contacts.InsertAsync(message.OrgId, message.SearchId, companyId, contact, emailValidation: null, locationHint, companyLinkedInUrl: null, cancellationToken))
                            contactsInserted++;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(lead.Company.Domain))
                    batchTargets.Add(new ContactTarget(companyId, lead.Company.Name, lead.Company.Domain!, lead.FitScore, lead.BuySignal, lead.AiSummary, lead.Email, lead.Phone));
            }

            if (!contactStageOn && _websiteContacts is not null && batchTargets.Count > 0)
                contactsInserted += await _websiteContacts.RunAsync(message, batchTargets, locationHint, cancellationToken);
            else
                contactsInserted += await RunContactStageAsync(batchTargets);

            if (capacityReached)
            {
                _logger.LogInformation("AIPoweredSearch {SearchId} stopped: stored-prospect capacity reached", search.Id);
                LeadSphere.Discovery.Function.Billing.DiscoveryBillingScope.Current?.MarkCapacityReached();
                break;
            }

            if (insertedThisBatch == 0)
            {
                staleBatches++;
                _logger.LogInformation(
                    "AIPoweredSearch {SearchId} batch {Batch} inserted 0 new companies (duplicates/empty). stale={Stale}/{MaxStale}",
                    search.Id,
                    batch,
                    staleBatches,
                    maxStale);
                if (staleBatches >= maxStale)
                    break;
            }
            else
            {
                staleBatches = 0;
            }

            if (companiesInserted >= minTarget)
                break;
        }

        // Companies the time budget or a transient failure left without a verdict get one more pass before the search ends.
        if (contactStageOn && !contactDenied)
        {
            var leftovers = await _companies.GetPendingContactCompaniesAsync(message.OrgId, message.SearchId, cancellationToken);
            contactsPending = 0;
            contactsInserted += await RunContactStageAsync(leftovers.Select(c => new ContactTarget(c.Id, c.Name, c.Domain, c.FitScore, c.BuySignal, c.AiSummary, null, null)).ToList());
        }
        if (slicedOut && contactStageOn && !contactDenied)
        {
            // Checkpoint reached: finish the contacts of the companies already stored, then hand the rest of the research to the next delivery.
            var carriedOver = await _companies.GetPendingContactCompaniesAsync(message.OrgId, message.SearchId, cancellationToken);
            contactsInserted += await RunContactStageAsync(carriedOver.Select(c => new ContactTarget(c.Id, c.Name, c.Domain, c.FitScore, c.BuySignal, c.AiSummary, null, null)).ToList());
            _logger.LogInformation("AIPoweredSearch {SearchId} slice of {Seconds}s elapsed after {Companies} companies; continuing in the next delivery", search.Id, (int)sliceClock.Elapsed.TotalSeconds, companiesInserted);
            throw new ResearchSliceElapsedException();
        }
        var limited = researchLimitation is not null && researchLimitation != "queries_exhausted" && companiesInserted < minTarget;
        await ReportStageAsync(contactDenied || contactsPending > 0 || limited ? JobStages.PartiallyCompleted : JobStages.Completed);
        if (researchLimitation is not null)
            _logger.LogInformation("AIPoweredSearch {SearchId} research limitation: {Limitation}; {Requests} billable requests, {Hits} cache hits",
                search.Id, researchLimitation, rscope?.ResearchQueriesUsed ?? 0, rscope?.ResearchCacheHits ?? 0);

        _logger.LogInformation(
            "AIPoweredSearch {SearchId} finished model-only research: {Companies} companies, {Contacts} contacts (target {Target}); recoveries {Recoveries}, last outcome {Outcome}",
            search.Id,
            companiesInserted,
            contactsInserted,
            minTarget,
            recoveries,
            lastOutcome);

        if (!isPretest && companiesInserted == 0 && researchLimitation is null)
        {
            throw new InvalidOperationException(
                "AIPoweredSearch inserted 0 companies from leadsphere-discovery. Check OpenAI deployment/config and the search profile.");
        }

        return (companiesInserted, contactsInserted);
    }

    private async Task PersistAnalyzedAsync(DiscoveryJobMessage message, LeadSphere.Discovery.Function.Billing.DiscoveryBillingScope scope, CancellationToken ct)
    {
        if (_jobs is null) return;
        try { await _jobs.SetCompaniesAnalyzedAsync(message.OrgId, message.JobId, scope.AnalyzedCompanies, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogWarning(ex, "Could not persist analyzed-company counter of job {JobId}", message.JobId); }
    }

    private async Task<(List<SynthesizedLead> Leads, ResearchOutcome Outcome)> ResearchBatchAsync(
        SearchRecord search,
        int askFor,
        IReadOnlyCollection<string> seenDomains,
        IReadOnlyCollection<string> seenNames,
        int inserted,
        int target,
        int batchNumber,
        CancellationToken cancellationToken,
        string? angleOverride = null)
    {
        var systemPrompt = """
            You are LeadSphere's B2B research agent (same job as a senior SDR researcher).
            Return ONLY valid JSON (no markdown) with this exact shape:
            {
              "companies": [
                {
                  "name": "Acme Soft",
                  "website": "https://acmesoft.com",
                  "domain": "acmesoft.com",
                  "industry": "Software",
                  "location": "Bogotá, Colombia",
                  "address": null,
                  "description": "Nearshore product engineering studio.",
                  "employeeCount": 80,
                  "email": "info@acmesoft.com",
                  "phone": null,
                  "buySignal": "Sells nearshore software to US buyers",
                  "sourceUrl": "https://acmesoft.com",
                  "fitScore": 0.86,
                  "confidenceScore": 0.7,
                  "aiSummary": "LatAm nearshore software company"
                }
              ]
            }

            Rules:
            - Produce REAL operating companies that match the ICP.
            - Prefer companies with a real website/domain.
            - Company inboxes (info@, hello@, sales@, contact@) are allowed; omit personal emails.
            - Omit phone/address when unsure. Do not invent them.
            - Never repeat excluded names/domains. Every company in this batch MUST be new.
            - Honor geo/industry constraints.
            - Return as many companies as requested in this batch.
            - Diversify: different countries/cities, niches, company sizes, and service lines across batches.
            """;

        var angle = angleOverride ?? batchNumber switch
        {
            1 => "Focus on well-known / mid-market providers first.",
            2 => "Focus on smaller boutique / specialized firms not in the exclude list.",
            3 => "Focus on different countries/cities than the previous batch.",
            4 => "Focus on AI/agents, automation, or product studios matching the ICP.",
            5 => "Focus on staffing/staff-augmentation and dedicated team vendors.",
            _ => $"Focus on a fresh niche angle for batch {batchNumber}; avoid popular names already excluded."
        };

        var userPrompt = new StringBuilder();
        userPrompt.AppendLine("Search profile (ICP):");
        userPrompt.AppendLine(SearchFeedbackSignals.OriginalProfile(search.ProfileDescription));
        if (search.Criteria is not null)
        {
            userPrompt.AppendLine($"Industry: {search.Criteria.Industry}");
            userPrompt.AppendLine($"Location: {search.Criteria.Location}");
            userPrompt.AppendLine($"Company size: {search.Criteria.EmployeeMin}-{search.Criteria.EmployeeMax}");
            if (!string.IsNullOrWhiteSpace(search.Criteria.Tags))
                userPrompt.AppendLine($"Tags: {search.Criteria.Tags}");
            if (!string.IsNullOrWhiteSpace(search.Criteria.Notes))
                userPrompt.AppendLine($"Notes: {search.Criteria.Notes}");
        }

        var feedback = search.FeedbackSignals;
        if (feedback?.HasAny == true)
            userPrompt.AppendLine(feedback.ToPromptBlock());

        userPrompt.AppendLine($"Batch number: {batchNumber}");
        userPrompt.AppendLine($"Batch angle: {angle}");
        userPrompt.AppendLine($"Already inserted: {inserted}");
        userPrompt.AppendLine($"Target company count: {target}");
        userPrompt.AppendLine($"Return exactly {askFor} NEW companies in this batch when possible.");
        if (seenNames.Count > 0)
        {
            userPrompt.AppendLine("Exclude these company names (already have):");
            foreach (var name in seenNames.TakeLast(100))
                userPrompt.AppendLine($"- {name}");
        }

        if (seenDomains.Count > 0)
        {
            userPrompt.AppendLine("Exclude these domains (already have):");
            foreach (var domain in seenDomains.TakeLast(100))
                userPrompt.AppendLine($"- {domain}");
        }

        var (content, finish) = await CompleteJsonAsync(systemPrompt, userPrompt.ToString(), cancellationToken);
        var leads = string.IsNullOrWhiteSpace(content) ? [] : ParseResearchBatch(content);
        var outcome = ClassifyResearch(content, finish, leads.Count);
        if (outcome != ResearchOutcome.Ok)
        {
            _logger.LogWarning(
                "AIPowered research batch {Batch}: {Outcome} (finish {Finish}). Raw content preview: {Preview}",
                batchNumber, outcome, finish,
                content is null ? "(none)" : content.Length > 300 ? content[..300] : content);
        }

        return (leads.Take(askFor).ToList(), outcome);
    }

    /// <summary>Outcome of one research call: what came back, so failures are never mistaken for "no matching companies".</summary>
    public enum ResearchOutcome { Ok, GenuineEmpty, Truncated, ParseFailed, CallFailed }

    /// <summary>
    /// Classifies a research response. <c>finish_reason=length</c> = truncated (output budget spent, usually by reasoning); no content =
    /// call failed; content without a parseable company list = parse failure; a well-formed empty list = the model knows no further matches.
    /// </summary>
    public static ResearchOutcome ClassifyResearch(string? content, string? finishReason, int parsedCompanies)
    {
        if (parsedCompanies > 0) return ResearchOutcome.Ok;
        if (string.Equals(finishReason, "length", StringComparison.OrdinalIgnoreCase)) return ResearchOutcome.Truncated;
        if (string.IsNullOrWhiteSpace(content)) return ResearchOutcome.CallFailed;
        return IsEmptyCompanyList(content) ? ResearchOutcome.GenuineEmpty : ResearchOutcome.ParseFailed;
    }

    private static bool IsEmptyCompanyList(string content)
    {
        try
        {
            using var doc = JsonDocument.Parse(StripCodeFence(content));
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array) return root.GetArrayLength() == 0;
            return root.ValueKind == JsonValueKind.Object && TryGetArray(root, out var a, "companies", "Companies", "leads", "results", "items") && a.GetArrayLength() == 0;
        }
        catch (JsonException) { return false; }
    }

    private static List<SynthesizedLead> ParseResearchBatch(string content)
    {
        var json = StripCodeFence(content);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            JsonElement array;
            if (root.ValueKind == JsonValueKind.Array)
            {
                array = root;
            }
            else if (!TryGetArray(root, out array, "companies", "Companies", "leads", "results", "items"))
            {
                return [];
            }

            var leads = new List<SynthesizedLead>();
            foreach (var item in array.EnumerateArray())
            {
                var lead = MapLead(item);
                if (lead?.Company is not null && !string.IsNullOrWhiteSpace(lead.Company.Name))
                    leads.Add(lead);
            }

            return leads;
        }
        catch
        {
            return [];
        }
    }

    private static SynthesizedLead? MapLead(JsonElement item)
    {
        // Flat shape (preferred) or nested { company: {...}, email, ... }
        var companyEl = item;
        if (item.TryGetProperty("company", out var nested) || item.TryGetProperty("Company", out nested))
            companyEl = nested;

        var name = GetString(companyEl, "name", "Name");
        if (string.IsNullOrWhiteSpace(name))
            return null;

        return new SynthesizedLead
        {
            Company = new AiCompanyData
            {
                Name = name.Trim(),
                Website = GetString(companyEl, "website", "Website"),
                Domain = GetString(companyEl, "domain", "Domain"),
                Industry = GetString(companyEl, "industry", "Industry"),
                Location = GetString(companyEl, "location", "Location"),
                Address = GetString(companyEl, "address", "Address"),
                Description = GetString(companyEl, "description", "Description"),
                EmployeeCount = GetInt(companyEl, "employeeCount", "EmployeeCount")
            },
            Email = GetString(item, "email", "Email") ?? GetString(companyEl, "email", "Email"),
            Phone = GetString(item, "phone", "Phone") ?? GetString(companyEl, "phone", "Phone"),
            BuySignal = GetString(item, "buySignal", "BuySignal"),
            SourceUrl = GetString(item, "sourceUrl", "SourceUrl") ?? GetString(companyEl, "website", "Website"),
            FitScore = NormalizeScore(GetDouble(item, "fitScore", "FitScore") ?? 0.7),
            ConfidenceScore = NormalizeScore(GetDouble(item, "confidenceScore", "ConfidenceScore") ?? 0.6),
            AiSummary = GetString(item, "aiSummary", "AiSummary")
        };
    }

    private static double NormalizeScore(double score)
    {
        // Model sometimes returns 0-100 instead of 0-1.
        if (score > 1.0)
            score /= 100.0;
        return Math.Clamp(score, 0, 1);
    }

    private static bool TryGetArray(JsonElement root, out JsonElement array, params string[] names)
    {
        foreach (var name in names)
        {
            if (root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Array)
            {
                array = el;
                return true;
            }
        }

        array = default;
        return false;
    }

    private static string StripCodeFence(string content)
    {
        var trimmed = content.Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal))
            return trimmed;

        var firstNl = trimmed.IndexOf('\n');
        if (firstNl < 0)
            return trimmed;
        trimmed = trimmed[(firstNl + 1)..];
        var end = trimmed.LastIndexOf("```", StringComparison.Ordinal);
        if (end >= 0)
            trimmed = trimmed[..end];
        return trimmed.Trim();
    }

    private static string? GetString(JsonElement el, params string[] names)
    {
        foreach (var name in names)
        {
            if (el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                var value = prop.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                    return value;
            }
        }

        return null;
    }

    private static int? GetInt(JsonElement el, params string[] names)
    {
        foreach (var name in names)
        {
            if (!el.TryGetProperty(name, out var prop))
                continue;
            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var n))
                return n;
            if (prop.ValueKind == JsonValueKind.String && int.TryParse(prop.GetString(), out n))
                return n;
        }

        return null;
    }

    private static double? GetDouble(JsonElement el, params string[] names)
    {
        foreach (var name in names)
        {
            if (!el.TryGetProperty(name, out var prop))
                continue;
            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var n))
                return n;
            if (prop.ValueKind == JsonValueKind.String && double.TryParse(prop.GetString(), out n))
                return n;
        }

        return null;
    }

    private static bool IsRejectedByFeedback(SearchRecord search, string? domain, string? name)
    {
        var feedback = search.FeedbackSignals;
        return feedback?.RejectsCompany(domain, name) == true;
    }

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

    private async Task<(string? Content, string? Finish)> CompleteJsonAsync(string systemPrompt, string userPrompt, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_openAi.ApiKey))
            throw new InvalidOperationException("OpenAI:ApiKey is not configured.");

        var first = await SendChatAsync(systemPrompt, userPrompt, includeResponseFormat: true, cancellationToken);
        if (first.Status != 400)
            return (first.Content, first.Finish);

        // Only a 400 can mean "this deployment rejects response_format": retry once without it. Throttling (429) and server errors are
        // NOT repeated here (that used to pay for a second identical call); the batch recovery policy decides.
        _logger.LogWarning("AIPowered OpenAI request with response_format was rejected (400); retrying without it");
        var second = await SendChatAsync(systemPrompt, userPrompt, includeResponseFormat: false, cancellationToken);
        return (second.Content, second.Finish);
    }

    private async Task<(string? Content, string? Finish, int Status)> SendChatAsync(
        string systemPrompt,
        string userPrompt,
        bool includeResponseFormat,
        CancellationToken cancellationToken)
    {
        var useAzure = string.Equals(_openAi.Provider, "Azure", StringComparison.OrdinalIgnoreCase);

        // leadsphere-discovery (reasoning models) rejects temperature and max_tokens.
        // Use max_completion_tokens and omit temperature.
        var messages = new object[]
        {
            new { role = "system", content = systemPrompt },
            new { role = "user", content = userPrompt }
        };

        var payload = new Dictionary<string, object?>
        {
            ["messages"] = messages,
            ["max_completion_tokens"] = 8000
        };
        if (_openAi.ReasoningEffortFor("ai_research") is { } effort)
            payload["reasoning_effort"] = effort;
        if (!useAzure)
            payload["model"] = _openAi.Model;
        if (includeResponseFormat)
            payload["response_format"] = new { type = "json_object" };

        var client = _httpClientFactory.CreateClient("OpenAI");
        using var request = new HttpRequestMessage(HttpMethod.Post, BuildChatCompletionsEndpoint(useAzure));
        if (useAzure)
            request.Headers.TryAddWithoutValidation("api-key", _openAi.ApiKey);
        else
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {_openAi.ApiKey}");

        request.Content = new StringContent(JsonSerializer.Serialize(payload, JsonDefaults.Web), Encoding.UTF8, "application/json");

        async Task<(int Status, string Body)> Send(CancellationToken token)
        {
            using var response = await client.SendAsync(request, token);
            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(token));
        }

        // Billing: every research batch is reserved and confirmed with the provider-reported usage (pass-through when disabled).
        var (status, body) = _meter is null
            ? await Send(cancellationToken)
            : await _meter.InvokeAsync("ai_research", _openAi.Deployment, systemPrompt, userPrompt, 8000, Send, cancellationToken);
        if (status is < 200 or >= 300)
        {
            _logger.LogError(
                "AIPowered OpenAI request failed with status {StatusCode}: {Body}",
                status,
                body.Length > 1500 ? body[..1500] : body);
            return (null, null, status);
        }

        using var document = JsonDocument.Parse(body);
        var choice = document.RootElement.GetProperty("choices")[0];
        var finish = choice.TryGetProperty("finish_reason", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;
        var text = choice.GetProperty("message").TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        return (text, finish, status);
    }

    private Uri BuildChatCompletionsEndpoint(bool useAzure)
    {
        if (!useAzure)
            return new Uri(new Uri(_openAi.BaseUrl, UriKind.Absolute), "chat/completions");

        var resource = _openAi.Endpoint.TrimEnd('/');
        return new Uri($"{resource}/openai/deployments/{_openAi.Deployment}/chat/completions?api-version={_openAi.ApiVersion}");
    }

    private sealed class SynthesizedLead
    {
        public AiCompanyData? Company { get; set; }
        public string? Email { get; set; }
        public string? Phone { get; set; }
        public string? BuySignal { get; set; }
        public string? SourceUrl { get; set; }
        public double? FitScore { get; set; }
        public double? ConfidenceScore { get; set; }
        public string? AiSummary { get; set; }
    }
}
