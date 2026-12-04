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

public sealed class AiPoweredDiscoveryService : IAiPoweredDiscoveryService
{
    private readonly IWebSearchService _webSearch;
    private readonly IWebScraperService _webScraper;
    private readonly ICompanyRepository _companies;
    private readonly IContactRepository _contacts;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly OpenAiOptions _openAi;
    private readonly AIPoweredSearchOptions _options;
    private readonly WebSearchOptions _webSearchOptions;
    private readonly ILogger<AiPoweredDiscoveryService> _logger;

    public AiPoweredDiscoveryService(
        IWebSearchService webSearch,
        IWebScraperService webScraper,
        ICompanyRepository companies,
        IContactRepository contacts,
        IHttpClientFactory httpClientFactory,
        IOptions<OpenAiOptions> openAi,
        IOptions<AIPoweredSearchOptions> options,
        IOptions<WebSearchOptions> webSearchOptions,
        ILogger<AiPoweredDiscoveryService> logger)
    {
        _webSearch = webSearch;
        _webScraper = webScraper;
        _companies = companies;
        _contacts = contacts;
        _httpClientFactory = httpClientFactory;
        _openAi = openAi.Value;
        _options = options.Value;
        _webSearchOptions = webSearchOptions.Value;
        _logger = logger;
    }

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
        var maxQueriesPerPass = isPretest ? 2 : Math.Max(1, _options.MaxSearchQueries);
        var maxPerQuery = Math.Clamp(_options.MaxResultsPerSearchQuery, 1, 10);
        var webBudget = Math.Max(1, _options.MaxWebSearchCallsPerSearch);
        var maxPasses = isPretest ? 1 : Math.Max(1, _options.MaxResearchPasses);
        var minTarget = isPretest
            ? maxCompanies
            : Math.Clamp(_options.MinCompaniesTarget, 1, maxCompanies);

        var companiesInserted = 0;
        var contactsInserted = 0;
        var webCalls = 0;
        var webHits = 0;
        var seenDomains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedQueries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pendingResults = new Queue<WebSearchResult>();
        var emptyEnrichment = new CompanyEnrichmentData();
        var providers = ResolveProviderChain(); // mutated at runtime to drop/promote providers
        if (providers.Count == 0)
        {
            throw new InvalidOperationException(
                "AIPoweredSearch needs WebSearch Bing, Google CSE, or SerpApi credentials configured.");
        }

        _logger.LogInformation(
            "AIPoweredSearch {SearchId} provider chain: {Providers}",
            search.Id,
            string.Join(" -> ", providers));

        for (var pass = 1; pass <= maxPasses; pass++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await tryAbort(message, companiesInserted, contactsInserted, cancellationToken))
                return (companiesInserted, contactsInserted);
            if (companiesInserted >= maxCompanies || webCalls >= webBudget)
                break;

            var queriesNeeded = Math.Min(
                maxQueriesPerPass,
                Math.Max(1, webBudget - webCalls));
            var plan = pass == 1
                ? await PlanAsync(search, queriesNeeded, cancellationToken)
                : await PlanExpansionAsync(
                    search,
                    queriesNeeded,
                    usedQueries,
                    seenDomains,
                    companiesInserted,
                    minTarget,
                    cancellationToken);

            _logger.LogInformation(
                "AIPoweredSearch {SearchId} pass {Pass}/{MaxPasses}: {SegmentCount} segments, {QueryCount} queries (inserted {Inserted}/{Target})",
                search.Id,
                pass,
                maxPasses,
                plan.Segments.Count,
                plan.Queries.Count,
                companiesInserted,
                minTarget);

            foreach (var query in plan.Queries)
            {
                if (string.IsNullOrWhiteSpace(query) || !usedQueries.Add(query.Trim()))
                    continue;
                if (webCalls >= webBudget || companiesInserted >= maxCompanies)
                    break;
                if (await tryAbort(message, companiesInserted, contactsInserted, cancellationToken))
                    return (companiesInserted, contactsInserted);

                var batch = await CheapSearchAsync(query, maxPerQuery, searchContext, providers, cancellationToken);
                webCalls++;
                webHits += batch.Count;
                foreach (var hit in batch)
                    pendingResults.Enqueue(hit);

                // Insert as we go so the UI shows companies during a long run (do not wait for all queries).
                (companiesInserted, contactsInserted) = await ProcessPendingAsync(
                    message,
                    search,
                    locationHint,
                    pendingResults,
                    seenDomains,
                    emptyEnrichment,
                    companiesInserted,
                    contactsInserted,
                    maxCompanies,
                    tryAbort,
                    cancellationToken);
            }

            (companiesInserted, contactsInserted) = await ProcessPendingAsync(
                message,
                search,
                locationHint,
                pendingResults,
                seenDomains,
                emptyEnrichment,
                companiesInserted,
                contactsInserted,
                maxCompanies,
                tryAbort,
                cancellationToken);

            if (companiesInserted >= minTarget || webCalls >= webBudget)
                break;
        }

        _logger.LogInformation(
            "AIPoweredSearch {SearchId} inserted {Companies} companies and {Contacts} contacts (target {Target}, webCalls {WebCalls}/{Budget}, webHits {WebHits})",
            search.Id,
            companiesInserted,
            contactsInserted,
            minTarget,
            webCalls,
            webBudget,
            webHits);

        if (!isPretest && companiesInserted == 0)
        {
            throw new InvalidOperationException(
                webHits == 0
                    ? "AIPoweredSearch finished with 0 web hits. Check Bing/Google/SerpApi keys and OpenAI leadsphere-discovery deployment."
                    : "AIPoweredSearch found web pages but inserted 0 companies after scrape/extract. Check OpenAI leadsphere-discovery responses and fit filters.");
        }

        return (companiesInserted, contactsInserted);
    }

    private async Task<(int CompaniesInserted, int ContactsInserted)> ProcessPendingAsync(
        DiscoveryJobMessage message,
        SearchRecord search,
        string? locationHint,
        Queue<WebSearchResult> pendingResults,
        HashSet<string> seenDomains,
        CompanyEnrichmentData emptyEnrichment,
        int companiesInserted,
        int contactsInserted,
        int maxCompanies,
        Func<DiscoveryJobMessage, int, int, CancellationToken, Task<bool>> tryAbort,
        CancellationToken cancellationToken)
    {
        while (pendingResults.Count > 0 && companiesInserted < maxCompanies)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await tryAbort(message, companiesInserted, contactsInserted, cancellationToken))
                return (companiesInserted, contactsInserted);

            var result = pendingResults.Dequeue();
            var domain = DomainNormalizer.ExtractDomain(result.Url);
            if (string.IsNullOrWhiteSpace(domain) || !seenDomains.Add(domain))
                continue;
            if (await _companies.ExistsByDomainAsync(message.OrgId, domain, cancellationToken))
                continue;

            var candidate = await _webScraper.ScrapeCompanyAsync(result, locationHint, cancellationToken);
            var card = await SynthesizeLeadAsync(search, candidate, result, cancellationToken)
                ?? HeuristicLead(candidate, result, domain);
            if (card?.Company is null || string.IsNullOrWhiteSpace(card.Company.Name))
                continue;
            if (IsRejectedByFeedback(search, domain, card.Company.Name))
                continue;
            if (card.FitScore is < 0.25)
                continue;

            card.Company.Domain ??= domain;
            card.Company.Website ??= candidate.Website ?? result.Url;

            var companyId = await _companies.InsertAsync(
                message.OrgId,
                message.SearchId,
                card.Company,
                new AiExtractionResult
                {
                    Company = card.Company,
                    Contacts = [],
                    FitScore = card.FitScore,
                    ConfidenceScore = card.ConfidenceScore,
                    AiSummary = card.AiSummary
                },
                emptyEnrichment,
                cancellationToken);
            companiesInserted++;

            if (!string.IsNullOrWhiteSpace(card.Email) || !string.IsNullOrWhiteSpace(card.Phone))
            {
                var contact = new AiContactData
                {
                    FullName = card.Company.Name,
                    FirstName = card.Company.Name,
                    Email = card.Email,
                    Phone = card.Phone,
                    JobTitle = "Company contact",
                    AiSummary = card.BuySignal
                };
                var inserted = await _contacts.InsertAsync(
                    message.OrgId,
                    message.SearchId,
                    companyId,
                    contact,
                    emailValidation: null,
                    locationHint,
                    companyLinkedInUrl: null,
                    cancellationToken);
                if (inserted)
                    contactsInserted++;
            }
        }

        return (companiesInserted, contactsInserted);
    }

    private static bool IsRejectedByFeedback(SearchRecord search, string? domain, string? name)
    {
        var feedback = search.FeedbackSignals;
        return feedback?.RejectsCompany(domain, name) == true;
    }

    private static SynthesizedLead HeuristicLead(CompanyCandidate candidate, WebSearchResult result, string domain)
    {
        var name = FirstNonEmpty(candidate.Name, result.Title, domain) ?? domain;
        return new SynthesizedLead
        {
            Company = new AiCompanyData
            {
                Name = CleanCompanyName(name),
                Website = candidate.Website ?? result.Url,
                Domain = domain,
                Industry = candidate.Industry,
                Location = candidate.Location,
                Address = candidate.Address,
                Description = FirstNonEmpty(candidate.Description, result.Snippet)
            },
            Email = candidate.Emails.FirstOrDefault(),
            Phone = candidate.Phones.FirstOrDefault(),
            BuySignal = "Matched from web search / site scrape",
            SourceUrl = result.Url,
            FitScore = 0.55,
            ConfidenceScore = 0.4,
            AiSummary = FirstNonEmpty(result.Snippet, candidate.Description) ?? name
        };
    }

    private static string CleanCompanyName(string name)
    {
        var cleaned = name.Trim();
        var separators = new[] { " | ", " - ", " – ", " — " };
        foreach (var sep in separators)
        {
            var idx = cleaned.IndexOf(sep, StringComparison.Ordinal);
            if (idx > 2)
                cleaned = cleaned[..idx].Trim();
        }

        return cleaned.Length > 120 ? cleaned[..120].Trim() : cleaned;
    }

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

    private async Task<IReadOnlyList<WebSearchResult>> CheapSearchAsync(
        string query,
        int maxResults,
        WebSearchContext context,
        List<string> providers,
        CancellationToken cancellationToken)
    {
        Exception? lastError = null;
        for (var i = 0; i < providers.Count; i++)
        {
            var provider = providers[i];
            try
            {
                var results = await _webSearch.SearchAsync(
                    query,
                    maxResults,
                    context,
                    cancellationToken,
                    countAgainstBudget: false,
                    providerOverride: provider);
                if (results.Count > 0)
                {
                    // Stick with the provider that works for the rest of this job.
                    if (i > 0)
                    {
                        providers.RemoveAt(i);
                        providers.Insert(0, provider);
                        _logger.LogInformation("AIPoweredSearch promoting working provider {Provider}", provider);
                    }

                    return results;
                }

                _logger.LogInformation(
                    "AIPoweredSearch provider {Provider} returned 0 hits for query '{Query}'",
                    provider,
                    query);
            }
            catch (Exception ex)
            {
                lastError = ex;
                _logger.LogWarning(ex, "AIPoweredSearch provider {Provider} failed for query '{Query}'", provider, query);
                // Drop broken providers so later queries do not keep timing out on them.
                providers.RemoveAt(i);
                i--;
            }
        }

        if (lastError is not null)
        {
            _logger.LogWarning(
                lastError,
                "AIPoweredSearch all providers failed for query '{Query}'",
                query);
        }

        return [];
    }

    private List<string> ResolveProviderChain()
    {
        var chain = new List<string>();
        var preferred = string.IsNullOrWhiteSpace(_options.PreferredWebProvider)
            ? _webSearchOptions.Provider
            : _options.PreferredWebProvider;
        preferred = preferred.Trim().ToLowerInvariant();

        void Add(string provider)
        {
            if (chain.Contains(provider, StringComparer.OrdinalIgnoreCase))
                return;
            if (provider is "bing" && string.IsNullOrWhiteSpace(_webSearchOptions.Bing.ApiKey))
                return;
            if (provider is "google"
                && (string.IsNullOrWhiteSpace(_webSearchOptions.Google.ApiKey)
                    || string.IsNullOrWhiteSpace(_webSearchOptions.Google.SearchEngineId)))
                return;
            if (provider is "serpapi" && string.IsNullOrWhiteSpace(_webSearchOptions.SerpApi.ApiKey))
                return;
            chain.Add(provider);
        }

        // Prefer the Function's configured provider first (dev already uses SerpApi).
        if (preferred.Contains("serp", StringComparison.Ordinal))
        {
            Add("serpapi");
            Add("bing");
            Add("google");
        }
        else if (preferred.Contains("google", StringComparison.Ordinal))
        {
            Add("google");
            Add("bing");
            Add("serpapi");
        }
        else
        {
            Add("bing");
            Add("google");
            Add("serpapi");
        }

        return chain;
    }

    private async Task<ResearchPlan> PlanAsync(SearchRecord search, int maxQueries, CancellationToken cancellationToken)
    {
        var systemPrompt = """
            You are a senior B2B sales researcher planning company discovery for LeadSphere.
            Return ONLY valid JSON:
            {
              "segments": ["short segment label"],
              "queries": ["web search query"]
            }

            Goals:
            - Maximize unique company website hits that match the ICP (aim for hundreds, up to ~500 companies).
            - Cover multiple angles: niches, buyer types, service lines, geographies, and synonyms.

            Query craft rules:
            - Write concrete Bing/Google-style queries that surface company websites.
            - Include location and industry/role terms from the profile when present.
            - Mix patterns: "companies in {geo}", "{niche} agency {geo}", "{service} nearshore", "top {industry} firms {geo}", "{industry} directory {geo}".
            - Prefer operators that reduce junk: -linkedin -jobs -salary -hiring -glassdoor -indeed when useful.
            - Do NOT invent company names. Do NOT target LinkedIn people pages or job boards as the primary result.
            - Vary vocabulary (agency / studio / firm / provider / vendor / software / services).
            - Produce as many strong queries as Max queries allows (fill the budget).
            """;

        var userPrompt = BuildPlanUserPrompt(search, maxQueries, expansion: false, usedQueries: null, seenDomains: null, inserted: 0, target: 0);
        return await ParsePlanAsync(systemPrompt, userPrompt, search, maxQueries, cancellationToken);
    }

    private async Task<ResearchPlan> PlanExpansionAsync(
        SearchRecord search,
        int maxQueries,
        IReadOnlyCollection<string> usedQueries,
        IReadOnlyCollection<string> seenDomains,
        int inserted,
        int target,
        CancellationToken cancellationToken)
    {
        var systemPrompt = """
            You are expanding a B2B company discovery research plan because the first pass found too few matching companies.
            Return ONLY valid JSON:
            {
              "segments": ["short segment label"],
              "queries": ["web search query"]
            }

            Expansion rules:
            - Invent NEW query angles not already tried. Do not repeat prior queries.
            - Avoid chasing domains already collected.
            - Dig into adjacent niches, alternate geos (cities/states inside the target), language variants, and directory-style searches.
            - Prefer queries likely to return fresh company websites (directories, "list of", associations, "near me"/local business patterns when geo-local).
            - Still exclude LinkedIn/job board primary results with -linkedin -jobs when useful.
            - Fill Max queries with high-yield alternatives.
            """;

        var userPrompt = BuildPlanUserPrompt(search, maxQueries, expansion: true, usedQueries, seenDomains, inserted, target);
        return await ParsePlanAsync(systemPrompt, userPrompt, search, maxQueries, cancellationToken);
    }

    private string BuildPlanUserPrompt(
        SearchRecord search,
        int maxQueries,
        bool expansion,
        IReadOnlyCollection<string>? usedQueries,
        IReadOnlyCollection<string>? seenDomains,
        int inserted,
        int target)
    {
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

        AppendFeedbackBlock(userPrompt, search);
        userPrompt.AppendLine($"Max queries: {maxQueries}");
        userPrompt.AppendLine($"Max segments: {_options.MaxSegments}");

        if (expansion)
        {
            userPrompt.AppendLine($"Already inserted companies: {inserted}");
            userPrompt.AppendLine($"Target company count: {target}");
            userPrompt.AppendLine("Queries already used (do not repeat):");
            foreach (var q in usedQueries!.Take(40))
                userPrompt.AppendLine($"- {q}");
            userPrompt.AppendLine("Domains already found (avoid hunting these):");
            foreach (var d in seenDomains!.Take(60))
                userPrompt.AppendLine($"- {d}");
        }

        return userPrompt.ToString();
    }

    private async Task<ResearchPlan> ParsePlanAsync(
        string systemPrompt,
        string userPrompt,
        SearchRecord search,
        int maxQueries,
        CancellationToken cancellationToken)
    {
        var content = await CompleteJsonAsync(systemPrompt, userPrompt, cancellationToken);
        if (string.IsNullOrWhiteSpace(content))
            return FallbackPlan(search, maxQueries);

        try
        {
            var parsed = JsonSerializer.Deserialize<ResearchPlan>(content, JsonDefaults.Web) ?? FallbackPlan(search, maxQueries);
            if (parsed.Queries.Count == 0)
                return FallbackPlan(search, maxQueries);
            parsed.Segments = parsed.Segments.Where(s => !string.IsNullOrWhiteSpace(s)).Take(_options.MaxSegments).ToList();
            parsed.Queries = parsed.Queries
                .Where(q => !string.IsNullOrWhiteSpace(q))
                .Select(q => q.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(maxQueries)
                .ToList();
            return parsed;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse AIPoweredSearch plan JSON; using fallback queries");
            return FallbackPlan(search, maxQueries);
        }
    }

    private static ResearchPlan FallbackPlan(SearchRecord search, int maxQueries)
    {
        var industry = search.Criteria?.Industry?.Trim();
        var location = search.Criteria?.Location?.Trim();
        var profile = SearchFeedbackSignals.OriginalProfile(search.ProfileDescription);
        var seed = string.IsNullOrWhiteSpace(industry) ? "B2B companies" : industry;
        var geo = string.IsNullOrWhiteSpace(location) ? string.Empty : location;
        var queries = new List<string>
        {
            $"{seed} {geo} company -linkedin -jobs".Trim(),
            $"{seed} {geo} agency OR firm OR provider -jobs".Trim(),
            $"top {seed} companies {geo}".Trim(),
            $"{seed} directory {geo} -linkedin".Trim(),
            $"{seed} services {geo} -salary -glassdoor".Trim(),
            string.IsNullOrWhiteSpace(profile) || profile.Length > 140
                ? $"{seed} nearshore outsourcing {geo}".Trim()
                : profile
        };
        return new ResearchPlan
        {
            Segments = ["Primary ICP", "Directory / lists"],
            Queries = queries.Where(q => q.Length >= 8).Distinct(StringComparer.OrdinalIgnoreCase).Take(maxQueries).ToList()
        };
    }

    private async Task<SynthesizedLead?> SynthesizeLeadAsync(
        SearchRecord search,
        CompanyCandidate candidate,
        WebSearchResult result,
        CancellationToken cancellationToken)
    {
        var systemPrompt = """
            You are LeadSphere's B2B lead extractor. Build ONE company lead card from scraped website text.
            Return ONLY valid JSON:
            {
              "company": {
                "name": "string",
                "website": "string|null",
                "domain": "string|null",
                "industry": "string|null",
                "location": "city and region only",
                "address": "street address if present else null",
                "description": "string|null",
                "employeeCount": number|null
              },
              "email": "company email if visible else null",
              "phone": "company phone if visible else null",
              "buySignal": "short why this company fits the ICP, or null",
              "sourceUrl": "url used",
              "fitScore": number,
              "confidenceScore": number,
              "aiSummary": "one sentence"
            }

            Hard rules:
            - Never invent address, phone, or email. Copy only what appears in the text/hints.
            - Company inboxes (info@, hello@, sales@, contact@) ARE allowed and preferred when present.
            - fitScore 0-1 for ICP + geo match. Use <0.35 for directories, blogs, job boards, or clear mismatches.
            - Honor geographic constraints exactly (city means city; state means whole state).
            - If thumbs-up / thumbs-down / written feedback are present, treat them as the strongest signal.
            - If the page is not a real operating company, set company.name to "".
            - Prefer concise factual aiSummary; buySignal should state the sales-relevant fit reason.
            """;

        var userPrompt = new StringBuilder();
        userPrompt.AppendLine("Search profile (ICP):");
        userPrompt.AppendLine(SearchFeedbackSignals.OriginalProfile(search.ProfileDescription));
        if (search.Criteria is not null)
        {
            userPrompt.AppendLine($"Industry: {search.Criteria.Industry}");
            userPrompt.AppendLine($"Location: {search.Criteria.Location}");
            userPrompt.AppendLine($"Company size: {search.Criteria.EmployeeMin}-{search.Criteria.EmployeeMax}");
        }

        AppendFeedbackBlock(userPrompt, search);
        userPrompt.AppendLine($"Source URL: {result.Url}");
        userPrompt.AppendLine($"Title: {result.Title}");
        userPrompt.AppendLine($"Snippet: {result.Snippet}");
        if (candidate.Emails.Count > 0)
            userPrompt.AppendLine($"Emails found while scraping: {string.Join(", ", candidate.Emails.Take(8))}");
        if (candidate.Phones.Count > 0)
            userPrompt.AppendLine($"Phones found while scraping: {string.Join(", ", candidate.Phones.Take(8))}");
        if (!string.IsNullOrWhiteSpace(candidate.Address))
            userPrompt.AppendLine($"Street address found on the website: {candidate.Address}");
        userPrompt.AppendLine("Scraped text:");
        userPrompt.AppendLine((candidate.RawText ?? string.Empty).Length > 12000
            ? candidate.RawText![..12000]
            : candidate.RawText ?? string.Empty);

        var content = await CompleteJsonAsync(systemPrompt, userPrompt.ToString(), cancellationToken);
        if (string.IsNullOrWhiteSpace(content))
            return null;

        try
        {
            return JsonSerializer.Deserialize<SynthesizedLead>(content, JsonDefaults.Web);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse synthesized lead for {Url}", result.Url);
            return null;
        }
    }

    private static void AppendFeedbackBlock(StringBuilder userPrompt, SearchRecord search)
    {
        var feedback = search.FeedbackSignals;
        if (feedback?.HasAny == true)
            userPrompt.AppendLine(feedback.ToPromptBlock());
    }

    private async Task<string?> CompleteJsonAsync(string systemPrompt, string userPrompt, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_openAi.ApiKey))
            throw new InvalidOperationException("OpenAI:ApiKey is not configured.");

        var useAzure = string.Equals(_openAi.Provider, "Azure", StringComparison.OrdinalIgnoreCase);
        object requestBody = useAzure
            ? new
            {
                temperature = 0.2,
                response_format = new { type = "json_object" },
                messages = new object[]
                {
                    new { role = "system", content = systemPrompt },
                    new { role = "user", content = userPrompt }
                }
            }
            : new
            {
                model = _openAi.Model,
                temperature = 0.2,
                response_format = new { type = "json_object" },
                messages = new object[]
                {
                    new { role = "system", content = systemPrompt },
                    new { role = "user", content = userPrompt }
                }
            };

        var client = _httpClientFactory.CreateClient("OpenAI");
        using var request = new HttpRequestMessage(HttpMethod.Post, BuildChatCompletionsEndpoint(useAzure));
        if (useAzure)
            request.Headers.TryAddWithoutValidation("api-key", _openAi.ApiKey);
        else
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {_openAi.ApiKey}");

        request.Content = new StringContent(JsonSerializer.Serialize(requestBody, JsonDefaults.Web), Encoding.UTF8, "application/json");

        using var response = await client.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("AIPowered OpenAI request failed with status {StatusCode}: {Body}", (int)response.StatusCode, errorBody);
            return null;
        }

        using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        return document.RootElement
            .GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("content")
            .GetString();
    }

    private Uri BuildChatCompletionsEndpoint(bool useAzure)
    {
        if (!useAzure)
            return new Uri(new Uri(_openAi.BaseUrl, UriKind.Absolute), "chat/completions");

        var resource = _openAi.Endpoint.TrimEnd('/');
        return new Uri($"{resource}/openai/deployments/{_openAi.Deployment}/chat/completions?api-version={_openAi.ApiVersion}");
    }

    private sealed class ResearchPlan
    {
        public List<string> Segments { get; set; } = [];
        public List<string> Queries { get; set; } = [];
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
