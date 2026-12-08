using System.Text;
using System.Text.Json;
using LeadSphere.Discovery.Function.Infrastructure;
using LeadSphere.Discovery.Function.Models;
using LeadSphere.Discovery.Function.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LeadSphere.Discovery.Function.Services;

public interface IOpenAiExtractionService
{
    Task<AiExtractionResult> ExtractAsync(SearchRecord search, CompanyCandidate candidate, CancellationToken cancellationToken);
    Task ScoreContactsAsync(SearchRecord search, IList<AiContactData> contacts, CancellationToken cancellationToken);
}

public sealed class OpenAiExtractionService : IOpenAiExtractionService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILocationResolutionService _locations;
    private readonly OpenAiOptions _options;
    private readonly ILogger<OpenAiExtractionService> _logger;

    public OpenAiExtractionService(
        IHttpClientFactory httpClientFactory,
        ILocationResolutionService locations,
        IOptions<OpenAiOptions> options,
        ILogger<OpenAiExtractionService> logger,
        LeadSphere.Discovery.Function.Billing.IDiscoveryAiMeter? meter = null)
    {
        _meter = meter;
        _httpClientFactory = httpClientFactory;
        _locations = locations;
        _options = options.Value;
        _logger = logger;
    }

    private readonly LeadSphere.Discovery.Function.Billing.IDiscoveryAiMeter? _meter;

    public async Task<AiExtractionResult> ExtractAsync(SearchRecord search, CompanyCandidate candidate, CancellationToken cancellationToken)
    {
        var systemPrompt = """
            You extract structured B2B prospecting data from scraped website text for sales prospecting.
            Return ONLY valid JSON with this shape:
            {
              "company": {
                "name": "string",
                "website": "string|null",
                "domain": "string|null",
                "industry": "string|null",
                "location": "city and region only, e.g. Miami, FL",
                "address": "full street address if visible on the site, e.g. 1200 Brickell Ave, Suite 400, Miami, FL 33131",
                "description": "string|null",
                "employeeCount": number|null
              },
              "contacts": [
                {
                  "firstName": "string|null",
                  "lastName": "string|null",
                  "fullName": "string|null",
                  "email": "string|null",
                  "phone": "string|null",
                  "jobTitle": "string|null",
                  "linkedInUrl": "string|null"
                }
              ],
              "fitScore": number,
              "confidenceScore": number,
              "aiSummary": "string"
            }
            Rules:
            - fitScore must reflect how well the company matches the search industry/profile AND the geographic target (0-1). Use scores below 0.4 for poor matches or companies clearly outside the requested area.
            - If the search profile includes USER FEEDBACK or THUMBS UP / THUMBS DOWN examples, those are the strongest signal. Prefer companies similar to thumbs up and reject ones similar to thumbs down, even if they loosely match the original description.
            - NEVER invent contacts from generic inboxes (hello@, info@, contact@, support@, sales@, admin@).
            - Only include contacts that are real named individuals with decision-maker titles (CEO, Founder, VP, Director, Head of, CRO, General Manager, etc.).
            - Each contact MUST have a full name and either a personal email, phone, or LinkedIn profile URL.
            - Prefer contacts with email and/or phone. Assign emails/phones from the scraped lists when the name clearly matches.
            - If a personal email like first.last@domain appears near a person name, attach it to that contact.
            - If a phone appears on contact/about pages, attach it to the most relevant decision-maker when reasonable.
            - linkedInUrl MUST be that person's own profile (linkedin.com/in/username).
            - NEVER copy the company LinkedIn page (linkedin.com/company/...) onto a contact.
            - NEVER reuse the same LinkedIn URL for multiple contacts unless you are certain it is the same person.
            - If you only know the company LinkedIn page, omit linkedInUrl for the contact.
            - Extract every named decision-maker visible on team, leadership, about, or management pages (up to 10).
            - If no real decision-makers are found, return an empty contacts array.
            - Omit fields you do not know instead of returning null or empty strings.
            - Phone numbers should be digits with optional country code when known.
            - location is city/region only. Never put a street address in location.
            - address must be a real street address copied from the website (number + street, plus city when available). Do not invent it. Do not copy the search location into address. Omit address if the page has no street address.
            - Honor the geographic constraint exactly. A city/neighborhood target means that place, not the whole state. A state target means the whole state.
            """;

        var userPrompt = new StringBuilder();
        userPrompt.AppendLine("Search profile:");
        userPrompt.AppendLine(SearchFeedbackSignals.OriginalProfile(search.ProfileDescription));
        if (search.Criteria is not null)
        {
            userPrompt.AppendLine($"Industry: {search.Criteria.Industry}");
            userPrompt.AppendLine($"Location: {search.Criteria.Location}");
            userPrompt.AppendLine($"Company size: {search.Criteria.EmployeeMin}-{search.Criteria.EmployeeMax}");
        }
        await AppendGeoConstraintAsync(userPrompt, search, cancellationToken);
        AppendFeedback(userPrompt, search);

        userPrompt.AppendLine();
        userPrompt.AppendLine("Scraped candidate:");
        userPrompt.AppendLine($"Name hint: {candidate.Name}");
        userPrompt.AppendLine($"Domain: {candidate.Domain}");
        userPrompt.AppendLine($"Website: {candidate.Website}");
        userPrompt.AppendLine($"Emails: {string.Join(", ", candidate.Emails)}");
        userPrompt.AppendLine($"Phones: {string.Join(", ", candidate.Phones)}");
        if (!string.IsNullOrWhiteSpace(candidate.Address))
            userPrompt.AppendLine($"Street address found on the website: {candidate.Address}");
        userPrompt.AppendLine($"People hints: {string.Join(", ", candidate.PossiblePeopleNames)}");
        userPrompt.AppendLine($"Job title hints: {string.Join(", ", candidate.JobTitles)}");
        if (candidate.LinkedInContacts.Count > 0)
        {
            userPrompt.AppendLine("Personal LinkedIn profiles of people at this company (use these for contacts, never the company page):");
            foreach (var person in candidate.LinkedInContacts)
                userPrompt.AppendLine($"- {person.FullName} | {person.JobTitle} | {person.LinkedInUrl}");
        }
        if (candidate.SocialLinks.Count > 0)
        {
            userPrompt.AppendLine("Company social profiles (company pages only — do NOT copy these onto contacts):");
            foreach (var (platform, url) in candidate.SocialLinks)
            {
                var label = string.Equals(platform, "linkedin", StringComparison.OrdinalIgnoreCase)
                    ? "linkedin company page"
                    : platform;
                userPrompt.AppendLine($"- {label}: {url}");
            }
        }
        if (candidate.Emails.Count > 0)
            userPrompt.AppendLine($"Personal emails (non-generic only): {string.Join(", ", candidate.Emails)}");
        userPrompt.AppendLine();
        userPrompt.AppendLine("Page text:");
        userPrompt.AppendLine(candidate.RawText ?? candidate.Description ?? string.Empty);

        var messageContent = await CompleteJsonAsync(systemPrompt, userPrompt.ToString(), cancellationToken, "extract_company");
        if (string.IsNullOrWhiteSpace(messageContent))
            return new AiExtractionResult();

        var result = JsonSerializer.Deserialize<AiExtractionResult>(messageContent, JsonDefaults.Web) ?? new AiExtractionResult();

        if (result.Company is not null)
        {
            result.Company.Domain ??= candidate.Domain;
            result.Company.Website ??= candidate.Website;
            if (string.IsNullOrWhiteSpace(result.Company.Name))
                result.Company.Name = candidate.Name;

            result.Company.Address = AddressExtractor.Normalize(result.Company.Address)
                ?? candidate.Address;
            if (string.IsNullOrWhiteSpace(result.Company.Location) && !string.IsNullOrWhiteSpace(result.Company.Address))
                result.Company.Location = AddressExtractor.LocalityFromFormatted(result.Company.Address);
        }

        var companyLinkedIn = candidate.SocialLinks.GetValueOrDefault("linkedin");
        foreach (var contact in result.Contacts)
            contact.LinkedInUrl = LinkedInContactUrl.NormalizePersonal(contact.LinkedInUrl, companyLinkedIn);

        return result;
    }

    public async Task ScoreContactsAsync(SearchRecord search, IList<AiContactData> contacts, CancellationToken cancellationToken)
    {
        if (contacts.Count == 0)
            return;

        const int batchSize = 25;
        for (var offset = 0; offset < contacts.Count; offset += batchSize)
        {
            var batch = contacts.Skip(offset).Take(batchSize).ToList();
            await ScoreContactBatchAsync(search, batch, cancellationToken);
        }
    }

    private async Task ScoreContactBatchAsync(
        SearchRecord search,
        IReadOnlyList<AiContactData> batch,
        CancellationToken cancellationToken)
    {
        var systemPrompt = """
            You score people for B2B sales prospecting against a search profile.
            Return ONLY valid JSON with this shape:
            {
              "scores": [
                { "index": 0, "fitScore": 0.82, "aiSummary": "string" }
              ]
            }
            Rules:
            - fitScore must reflect how well the person matches the search industry/profile and desired role (0-1).
            - Use scores below 0.4 for poor matches (wrong industry, junior/unrelated title, or weak evidence).
            - If the search profile includes USER FEEDBACK or THUMBS UP / THUMBS DOWN examples, those are the strongest signal. Prefer people similar to thumbs up and reject ones similar to thumbs down, even if they loosely match the original description.
            - Score every contact by its 0-based index. Do not skip indexes.
            - aiSummary must be one short sentence explaining the score.
            """;

        var userPrompt = new StringBuilder();
        userPrompt.AppendLine("Search profile:");
        userPrompt.AppendLine(SearchFeedbackSignals.OriginalProfile(search.ProfileDescription));
        if (search.Criteria is not null)
        {
            userPrompt.AppendLine($"Industry: {search.Criteria.Industry}");
            userPrompt.AppendLine($"Location: {search.Criteria.Location}");
        }
        await AppendGeoConstraintAsync(userPrompt, search, cancellationToken);
        AppendFeedback(userPrompt, search);

        userPrompt.AppendLine();
        userPrompt.AppendLine("People to score:");
        for (var i = 0; i < batch.Count; i++)
        {
            var contact = batch[i];
            var name = string.IsNullOrWhiteSpace(contact.FullName)
                ? string.Join(' ', new[] { contact.FirstName, contact.LastName }.Where(s => !string.IsNullOrWhiteSpace(s))).Trim()
                : contact.FullName;
            userPrompt.AppendLine(
                $"{i}. name={name}; title={contact.JobTitle}; linkedIn={contact.LinkedInUrl}");
        }

        try
        {
            var messageContent = await CompleteJsonAsync(systemPrompt, userPrompt.ToString(), cancellationToken, "score_contacts");
            if (string.IsNullOrWhiteSpace(messageContent))
                return;

            var parsed = JsonSerializer.Deserialize<ContactFitScoreResponse>(messageContent, JsonDefaults.Web);
            if (parsed?.Scores is null)
                return;

            foreach (var item in parsed.Scores)
            {
                if (item.Index < 0 || item.Index >= batch.Count || !item.FitScore.HasValue)
                    continue;

                batch[item.Index].FitScore = Math.Clamp(item.FitScore.Value, 0, 1);
                batch[item.Index].AiSummary = ValueNormalizer.Text(item.AiSummary);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to score {Count} contacts for search {SearchId}", batch.Count, search.Id);
        }
    }

    private async Task AppendGeoConstraintAsync(StringBuilder userPrompt, SearchRecord search, CancellationToken cancellationToken)
    {
        var geo = await _locations.ResolveAsync(SearchIntentResolver.RawLocation(search), cancellationToken);
        var label = LocationConstraint.ConstraintLabel(geo);
        if (string.IsNullOrWhiteSpace(label))
            return;

        userPrompt.AppendLine($"Resolved location: {geo!.QueryLabel}");
        userPrompt.AppendLine($"Geographic constraint: {label}");
    }

    private static void AppendFeedback(StringBuilder userPrompt, SearchRecord search)
    {
        var signals = search.FeedbackSignals;
        if (signals is null)
            return;
        userPrompt.Append(signals.ToPromptBlock());
    }

    private async Task<string?> CompleteJsonAsync(string systemPrompt, string userPrompt, CancellationToken cancellationToken, string operation = "extract")
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey))
            throw new InvalidOperationException("OpenAI:ApiKey is not configured.");

        var useAzure = string.Equals(_options.Provider, "Azure", StringComparison.OrdinalIgnoreCase);

        // Reasoning deployments (e.g. leadsphere-discovery) reject temperature / max_tokens.
        var messages = new object[]
        {
            new { role = "system", content = systemPrompt },
            new { role = "user", content = userPrompt }
        };
        var payload = new Dictionary<string, object?>
        {
            ["messages"] = messages,
            ["response_format"] = new { type = "json_object" },
            ["max_completion_tokens"] = 4000
        };
        if (_options.ReasoningEffortFor(operation) is { } effort)
            payload["reasoning_effort"] = effort;
        if (!useAzure)
            payload["model"] = _options.Model;

        var client = _httpClientFactory.CreateClient("OpenAI");
        using var request = new HttpRequestMessage(HttpMethod.Post, BuildChatCompletionsEndpoint(useAzure));
        if (useAzure)
            request.Headers.TryAddWithoutValidation("api-key", _options.ApiKey);
        else
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {_options.ApiKey}");

        request.Content = new StringContent(JsonSerializer.Serialize(payload, JsonDefaults.Web), Encoding.UTF8, "application/json");

        async Task<(int Status, string Body)> Send(CancellationToken token)
        {
            using var response = await client.SendAsync(request, token);
            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(token));
        }

        // Billing: every provider invocation is reserved and confirmed with the provider-reported usage (pass-through when disabled).
        var (status, body) = _meter is null
            ? await Send(cancellationToken)
            : await _meter.InvokeAsync(operation, _options.Deployment, systemPrompt, userPrompt, 4000, Send, cancellationToken);
        if (status is < 200 or >= 300)
        {
            _logger.LogError("OpenAI request failed with status {StatusCode}: {Body}", status, body.Length > 1500 ? body[..1500] : body);
            throw new HttpRequestException($"OpenAI request failed with status {status}.", null, (System.Net.HttpStatusCode)status);
        }

        using var document = JsonDocument.Parse(body);
        return document.RootElement
            .GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("content")
            .GetString();
    }

    private Uri BuildChatCompletionsEndpoint(bool useAzure)
    {
        if (!useAzure)
            return new Uri(new Uri(_options.BaseUrl, UriKind.Absolute), "chat/completions");

        var resource = _options.Endpoint.TrimEnd('/');
        return new Uri($"{resource}/openai/deployments/{_options.Deployment}/chat/completions?api-version={_options.ApiVersion}");
    }

    private sealed class ContactFitScoreResponse
    {
        public List<ContactFitScoreItem> Scores { get; set; } = [];
    }

    private sealed class ContactFitScoreItem
    {
        public int Index { get; set; }
        public double? FitScore { get; set; }
        public string? AiSummary { get; set; }
    }
}
