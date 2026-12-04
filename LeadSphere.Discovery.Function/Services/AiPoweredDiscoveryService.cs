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
        ILogger<AiPoweredDiscoveryService> logger)
    {
        _companies = companies;
        _contacts = contacts;
        _httpClientFactory = httpClientFactory;
        _openAi = openAi.Value;
        _options = options.Value;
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
        var batchSize = isPretest
            ? maxCompanies
            : Math.Clamp(_options.CompaniesPerBatch, 5, 50);
        var maxBatches = isPretest
            ? 1
            : Math.Max(1, _options.MaxResearchBatches);
        var minTarget = isPretest
            ? maxCompanies
            : Math.Clamp(_options.MinCompaniesTarget, 1, maxCompanies);

        var companiesInserted = 0;
        var contactsInserted = 0;
        var seenDomains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var emptyEnrichment = new CompanyEnrichmentData();
        var emptyBatches = 0;

        _logger.LogInformation(
            "AIPoweredSearch {SearchId} model-only research: target {Target}, batchSize {BatchSize}, maxBatches {MaxBatches}",
            search.Id,
            minTarget,
            batchSize,
            maxBatches);

        for (var batch = 1; batch <= maxBatches && companiesInserted < maxCompanies; batch++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await tryAbort(message, companiesInserted, contactsInserted, cancellationToken))
                return (companiesInserted, contactsInserted);

            var remaining = maxCompanies - companiesInserted;
            var askFor = Math.Min(batchSize, remaining);
            var leads = await ResearchBatchAsync(
                search,
                askFor,
                seenDomains,
                seenNames,
                companiesInserted,
                minTarget,
                cancellationToken);

            _logger.LogInformation(
                "AIPoweredSearch {SearchId} batch {Batch}/{MaxBatches}: model returned {Count} leads (inserted {Inserted}/{Target})",
                search.Id,
                batch,
                maxBatches,
                leads.Count,
                companiesInserted,
                minTarget);

            if (leads.Count == 0)
            {
                emptyBatches++;
                if (emptyBatches >= 2)
                    break;
                continue;
            }

            emptyBatches = 0;
            var insertedThisBatch = 0;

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

                var companyId = await _companies.InsertAsync(
                    message.OrgId,
                    message.SearchId,
                    lead.Company,
                    new AiExtractionResult
                    {
                        Company = lead.Company,
                        Contacts = [],
                        FitScore = lead.FitScore,
                        ConfidenceScore = lead.ConfidenceScore,
                        AiSummary = lead.AiSummary
                    },
                    emptyEnrichment,
                    cancellationToken);
                companiesInserted++;
                insertedThisBatch++;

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

            if (companiesInserted >= minTarget)
                break;
            if (insertedThisBatch == 0 && batch >= 3)
                break;
        }

        _logger.LogInformation(
            "AIPoweredSearch {SearchId} finished model-only research: {Companies} companies, {Contacts} contacts (target {Target})",
            search.Id,
            companiesInserted,
            contactsInserted,
            minTarget);

        if (!isPretest && companiesInserted == 0)
        {
            throw new InvalidOperationException(
                "AIPoweredSearch inserted 0 companies from leadsphere-discovery. Check OpenAI deployment/config and the search profile.");
        }

        return (companiesInserted, contactsInserted);
    }

    private async Task<List<SynthesizedLead>> ResearchBatchAsync(
        SearchRecord search,
        int askFor,
        IReadOnlyCollection<string> seenDomains,
        IReadOnlyCollection<string> seenNames,
        int inserted,
        int target,
        CancellationToken cancellationToken)
    {
        var systemPrompt = """
            You are LeadSphere's B2B research agent (same job as a senior SDR researcher).
            Return ONLY valid JSON:
            {
              "companies": [
                {
                  "company": {
                    "name": "string",
                    "website": "https://...",
                    "domain": "example.com",
                    "industry": "string|null",
                    "location": "city/region",
                    "address": "street address or null",
                    "description": "1-2 sentences",
                    "employeeCount": number|null
                  },
                  "email": "public company inbox or null",
                  "phone": "public phone or null",
                  "buySignal": "why this company fits the ICP",
                  "sourceUrl": "company website or known public source",
                  "fitScore": 0.0-1.0,
                  "confidenceScore": 0.0-1.0,
                  "aiSummary": "one sentence"
                }
              ]
            }

            Rules:
            - Produce REAL operating companies that match the ICP. Prefer well-known / publicly findable firms.
            - Do NOT use SerpAPI-style search tooling. Use your research knowledge to list concrete companies.
            - Prefer companies with a real website domain.
            - Company inboxes (info@, hello@, sales@, contact@) are allowed when commonly used; do not invent personal emails.
            - Do not invent street addresses or phone numbers you are not reasonably confident about — omit instead.
            - Never repeat companies already listed as excluded.
            - Honor geo/industry constraints from the profile.
            - Fill the requested batch size when possible.
            """;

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

        userPrompt.AppendLine($"Already inserted: {inserted}");
        userPrompt.AppendLine($"Target company count: {target}");
        userPrompt.AppendLine($"Return exactly {askFor} NEW companies in this batch when possible.");
        if (seenNames.Count > 0)
        {
            userPrompt.AppendLine("Exclude these company names (already have):");
            foreach (var name in seenNames.Take(80))
                userPrompt.AppendLine($"- {name}");
        }

        if (seenDomains.Count > 0)
        {
            userPrompt.AppendLine("Exclude these domains (already have):");
            foreach (var domain in seenDomains.Take(80))
                userPrompt.AppendLine($"- {domain}");
        }

        var content = await CompleteJsonAsync(systemPrompt, userPrompt.ToString(), cancellationToken);
        if (string.IsNullOrWhiteSpace(content))
            return [];

        try
        {
            var parsed = JsonSerializer.Deserialize<ResearchBatch>(content, JsonDefaults.Web);
            return parsed?.Companies?
                .Where(c => c.Company is not null && !string.IsNullOrWhiteSpace(c.Company.Name))
                .Take(askFor)
                .ToList()
                ?? [];
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse AIPowered research batch JSON");
            return [];
        }
    }

    private static bool IsRejectedByFeedback(SearchRecord search, string? domain, string? name)
    {
        var feedback = search.FeedbackSignals;
        return feedback?.RejectsCompany(domain, name) == true;
    }

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

    private async Task<string?> CompleteJsonAsync(string systemPrompt, string userPrompt, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_openAi.ApiKey))
            throw new InvalidOperationException("OpenAI:ApiKey is not configured.");

        var useAzure = string.Equals(_openAi.Provider, "Azure", StringComparison.OrdinalIgnoreCase);
        object requestBody = useAzure
            ? new
            {
                temperature = 0.4,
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
                temperature = 0.4,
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

    private sealed class ResearchBatch
    {
        public List<SynthesizedLead> Companies { get; set; } = [];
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
