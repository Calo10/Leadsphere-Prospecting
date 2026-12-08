using System.Text.Json;
using LeadSphere.Discovery.Function.Models;
using LeadSphere.Discovery.Function.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LeadSphere.Discovery.Function.Services;

public interface IWebSearchService
{
    Task<IReadOnlyList<WebSearchResult>> SearchAsync(
        string query,
        int maxResults,
        WebSearchContext? context,
        CancellationToken cancellationToken,
        bool countAgainstBudget = true,
        string? providerOverride = null);
}

public sealed class WebSearchService : IWebSearchService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly WebSearchOptions _options;
    private readonly DiscoveryOptions _discovery;
    private readonly ILogger<WebSearchService> _logger;
    private readonly LeadSphere.Discovery.Function.Billing.IProviderMeter? _meter;
    private int _calls;

    // Provider/operation ids priced in Nexa (provider_usage_pricing). Bing has no price (API retired 2025-08-11): refused unless Disabled.
    internal const string SerpApiProvider = "serpapi";
    internal const string SerpApiOperation = "google_search";
    internal const string GoogleCseProvider = "google_cse";
    internal const string BingProvider = "bing";
    internal const string WebSearchOperation = "web_search";

    public WebSearchService(
        IHttpClientFactory httpClientFactory,
        IOptions<WebSearchOptions> options,
        IOptions<DiscoveryOptions> discovery,
        ILogger<WebSearchService> logger,
        LeadSphere.Discovery.Function.Billing.IProviderMeter? meter = null)
    {
        _meter = meter;
        _httpClientFactory = httpClientFactory;
        _options = options.Value;
        _discovery = discovery.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<WebSearchResult>> SearchAsync(
        string query,
        int maxResults,
        WebSearchContext? context,
        CancellationToken cancellationToken,
        bool countAgainstBudget = true,
        string? providerOverride = null)
    {
        if (countAgainstBudget)
        {
            var budget = Math.Max(0, _discovery.MaxWebSearchCallsPerSearch)
                + Math.Max(0, LeadSphere.Discovery.Function.Billing.DiscoveryBillingScope.Current?.ExtraWebSearchCalls ?? 0);
            var used = Interlocked.Increment(ref _calls);
            if (budget > 0 && used > budget)
            {
                if (used == budget + 1)
                {
                    _logger.LogWarning(
                        "Web search budget reached ({Budget} calls) for this discovery job; skipping remaining queries",
                        budget);
                }

                return [];
            }
        }

        var provider = string.IsNullOrWhiteSpace(providerOverride)
            ? _options.Provider.Trim()
            : providerOverride.Trim();
        return provider.ToLowerInvariant() switch
        {
            "serpapi" => await SearchSerpApiAsync(query, maxResults, context, cancellationToken),
            "google" => await SearchGoogleAsync(query, maxResults, context, cancellationToken),
            "bing" => await SearchBingAsync(query, maxResults, context, cancellationToken),
            _ => throw new InvalidOperationException($"Unsupported web search provider '{provider}'.")
        };
    }

    private async Task<IReadOnlyList<WebSearchResult>> SearchSerpApiAsync(
        string query,
        int maxResults,
        WebSearchContext? context,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_options.SerpApi.ApiKey))
            throw new InvalidOperationException("WebSearch:SerpApi:ApiKey is not configured.");

        var num = Math.Clamp(maxResults, 1, 10);
        var trimmedQuery = query.Length > 200 ? query[..200] : query;
        var url = BuildSerpApiUrl(trimmedQuery, num, context);

        // SerpApi bills successful searches only (HTTP 2xx without an "error" field); a 400 or an error body costs nothing.
        var (status, body) = await MeteredGetAsync(SerpApiProvider, SerpApiOperation, url, null,
            (code, text) => code is >= 200 and < 300 && !HasSerpApiError(text), cancellationToken);

        if (status is < 200 or >= 300)
        {
            _logger.LogWarning(
                "SerpAPI {Status} for query '{Query}'. Body={Body}",
                status,
                trimmedQuery,
                Truncate(body, 400));

            if (status == 400 && !string.IsNullOrWhiteSpace(context?.Location))
            {
                _logger.LogInformation("Retrying SerpAPI without location after 400.");
                return await SearchSerpApiAsync(
                    trimmedQuery,
                    maxResults,
                    new WebSearchContext
                    {
                        Location = null,
                        CountryCode = context.CountryCode,
                        Language = context.Language,
                        Start = context.Start
                    },
                    cancellationToken);
            }

            return [];
        }

        using var document = JsonDocument.Parse(body);
        if (document.RootElement.TryGetProperty("error", out var error)
            && error.ValueKind == JsonValueKind.String)
        {
            _logger.LogWarning("SerpAPI error for query '{Query}': {Error}", trimmedQuery, error.GetString());
            return [];
        }

        if (!document.RootElement.TryGetProperty("organic_results", out var organic))
            return [];

        return organic.EnumerateArray()
            .Take(maxResults)
            .Select(item => new WebSearchResult
            {
                Title = item.TryGetProperty("title", out var title) ? title.GetString() ?? string.Empty : string.Empty,
                Url = item.TryGetProperty("link", out var link) ? link.GetString() ?? string.Empty : string.Empty,
                Snippet = item.TryGetProperty("snippet", out var snippet) ? snippet.GetString() : null,
                Domain = item.TryGetProperty("displayed_link", out var domain) ? domain.GetString() : null
            })
            .Where(r => !string.IsNullOrWhiteSpace(r.Url) && !DomainNormalizer.IsBlockedUrl(r.Url))
            .ToList();
    }

    private string BuildSerpApiUrl(string query, int num, WebSearchContext? context)
    {
        var url =
            $"https://serpapi.com/search.json?engine=google&q={Uri.EscapeDataString(query)}&num={num}&api_key={Uri.EscapeDataString(_options.SerpApi.ApiKey)}";

        if (!string.IsNullOrWhiteSpace(context?.Location))
            url += $"&location={Uri.EscapeDataString(context.Location)}";
        if (!string.IsNullOrWhiteSpace(context?.CountryCode))
            url += $"&gl={Uri.EscapeDataString(context.CountryCode.Trim().ToLowerInvariant())}";
        if (!string.IsNullOrWhiteSpace(context?.Language))
            url += $"&hl={Uri.EscapeDataString(context.Language.Trim().ToLowerInvariant())}";
        if (context?.Start is > 0)
            url += $"&start={context.Start.Value}";

        return url;
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max];

    private async Task<IReadOnlyList<WebSearchResult>> SearchGoogleAsync(
        string query,
        int maxResults,
        WebSearchContext? context,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_options.Google.ApiKey) || string.IsNullOrWhiteSpace(_options.Google.SearchEngineId))
            throw new InvalidOperationException("WebSearch:Google ApiKey and SearchEngineId must be configured.");

        var url = $"https://www.googleapis.com/customsearch/v1?key={Uri.EscapeDataString(_options.Google.ApiKey)}&cx={Uri.EscapeDataString(_options.Google.SearchEngineId)}&q={Uri.EscapeDataString(query)}&num={Math.Min(maxResults, 10)}";
        var (status, body) = await MeteredGetAsync(GoogleCseProvider, WebSearchOperation, url, null, (code, _) => code is >= 200 and < 300, cancellationToken);
        if (status is < 200 or >= 300)
            throw new HttpRequestException($"Google Custom Search returned {status}.");

        using var document = JsonDocument.Parse(body);
        if (!document.RootElement.TryGetProperty("items", out var items))
            return [];

        return items.EnumerateArray()
            .Take(maxResults)
            .Select(item => new WebSearchResult
            {
                Title = item.TryGetProperty("title", out var title) ? title.GetString() ?? string.Empty : string.Empty,
                Url = item.TryGetProperty("link", out var link) ? link.GetString() ?? string.Empty : string.Empty,
                Snippet = item.TryGetProperty("snippet", out var snippet) ? snippet.GetString() : null,
                Domain = item.TryGetProperty("displayLink", out var domain) ? domain.GetString() : null
            })
            .Where(r => !string.IsNullOrWhiteSpace(r.Url) && !DomainNormalizer.IsBlockedUrl(r.Url))
            .ToList();
    }

    private async Task<IReadOnlyList<WebSearchResult>> SearchBingAsync(
        string query,
        int maxResults,
        WebSearchContext? context,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_options.Bing.ApiKey))
            throw new InvalidOperationException("WebSearch:Bing:ApiKey is not configured.");

        var url = $"https://api.bing.microsoft.com/v7.0/search?q={Uri.EscapeDataString(query)}&count={maxResults}";
        var (status, body) = await MeteredGetAsync(BingProvider, WebSearchOperation, url, _options.Bing.ApiKey, (code, _) => code is >= 200 and < 300, cancellationToken);
        if (status is < 200 or >= 300)
            throw new HttpRequestException($"Bing Search returned {status}.");

        using var document = JsonDocument.Parse(body);
        if (!document.RootElement.TryGetProperty("webPages", out var webPages) ||
            !webPages.TryGetProperty("value", out var values))
            return [];

        return values.EnumerateArray()
            .Take(maxResults)
            .Select(item => new WebSearchResult
            {
                Title = item.TryGetProperty("name", out var title) ? title.GetString() ?? string.Empty : string.Empty,
                Url = item.TryGetProperty("url", out var link) ? link.GetString() ?? string.Empty : string.Empty,
                Snippet = item.TryGetProperty("snippet", out var snippet) ? snippet.GetString() : null,
                Domain = item.TryGetProperty("displayUrl", out var domain) ? domain.GetString() : null
            })
            .Where(r => !string.IsNullOrWhiteSpace(r.Url) && !DomainNormalizer.IsBlockedUrl(r.Url))
            .ToList();
    }

    private HttpClient CreateClient() => _httpClientFactory.CreateClient("WebSearch");

    private static bool HasSerpApiError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out _);
        }
        catch (JsonException)
        {
            return true;
        }
    }

    /// <summary>
    /// One HTTP call to a paid provider = one metered unit (reserve → call → confirm with what the provider billed). A refusal (Enforced:
    /// budget exhausted, pricing missing, billing unreachable) throws <see cref="Nexa.Billing.Client.BillingDeniedException"/> WITHOUT calling the provider.
    /// </summary>
    private async Task<(int Status, string Body)> MeteredGetAsync(string provider, string operation, string url, string? bingKey,
        Func<int, string, bool> billed, CancellationToken ct)
    {
        async Task<((int, string) Result, bool Billed)> Send(CancellationToken token)
        {
            var client = CreateClient();
            if (bingKey is not null) client.DefaultRequestHeaders.TryAddWithoutValidation("Ocp-Apim-Subscription-Key", bingKey);
            using var response = await client.GetAsync(url, token);
            var text = await response.Content.ReadAsStringAsync(token);
            var code = (int)response.StatusCode;
            return ((code, text), billed(code, text));
        }

        if (_meter is null) return (await Send(ct)).Result;
        var outcome = await _meter.InvokeAsync(provider, operation, Send, ct);
        if (outcome is { } done) return done.Result;
        var denial = LeadSphere.Discovery.Function.Billing.DiscoveryBillingScope.Current?.Denied
            ?? new Nexa.Billing.Client.BillingDenial(Nexa.Billing.Client.BillingErrorCodes.FeatureUnavailable, "This data source is not available.", "leadsphere",
                LeadSphere.Discovery.Function.Billing.ProviderMeter.BudgetFeature, null, null, 1, null, false, null, "no_billing_scope");
        throw new Nexa.Billing.Client.BillingDeniedException(denial);
    }
}

public static class WebSearchQueryBuilder
{
    public static IReadOnlyList<string> BuildQueries(SearchRecord search, int maxQueries = 6)
    {
        var intent = SearchIntentResolver.Resolve(search);
        var queries = new List<string>();
        var industry = intent.Industry;
        var location = intent.Location;
        var profile = TrimProfile(intent.Profile);

        if (!string.IsNullOrWhiteSpace(location))
            queries.Add($"{industry} en {location}");

        queries.Add($"{industry} {location}".Trim());

        if (!string.IsNullOrWhiteSpace(profile) && profile.Length <= 120)
            queries.Add(profile);

        foreach (var englishVariant in SearchIntentResolver.EnglishIndustryVariants(industry))
        {
            if (!string.IsNullOrWhiteSpace(location))
                queries.Add($"{englishVariant} {location}");
        }

        if (!string.IsNullOrWhiteSpace(location))
            queries.Add($"{industry} empresa {location} servicios");

        queries.Add($"{industry} company {location} -jobs -wikipedia".Trim());

        return queries
            .Select(q => q.Trim())
            .Where(q => q.Length >= 8)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(maxQueries)
            .ToList();
    }

    private static string TrimProfile(string profile)
    {
        profile = profile.Trim();
        return profile.Length > 120 ? profile[..120] : profile;
    }
}

public static class DomainNormalizer
{
    private static readonly HashSet<string> DirectoryHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "linkedin.com", "facebook.com", "twitter.com", "x.com", "instagram.com",
        "youtube.com", "wikipedia.org", "crunchbase.com", "glassdoor.com",
        "indeed.com", "yelp.com", "yellowpages.com", "bbb.org", "mapquest.com",
        "tripadvisor.com"
    };

    private static readonly string[] BlockedHostSuffixes = [".gov", ".mil", ".edu"];

    public static bool IsBlockedUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return true;

        return IsBlockedHost(uri.Host);
    }

    public static bool IsDirectoryOrSocialUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url)
        && Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && IsDirectoryOrSocialHost(uri.Host);

    public static bool IsBlockedHost(string host)
    {
        host = NormalizeHost(host);

        if (host.Contains(".gov", StringComparison.Ordinal) || host.EndsWith(".gov", StringComparison.Ordinal))
            return true;

        return BlockedHostSuffixes.Any(suffix => host.EndsWith(suffix, StringComparison.Ordinal));
    }

    public static bool IsDirectoryOrSocialHost(string host)
    {
        host = NormalizeHost(host);
        if (DirectoryHosts.Contains(host))
            return true;

        return host.EndsWith(".linkedin.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".facebook.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".instagram.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".crunchbase.com", StringComparison.OrdinalIgnoreCase);
    }

    public static string? ExtractDomain(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return null;

        var host = NormalizeHost(uri.Host);
        if (IsDirectoryOrSocialHost(host) || IsBlockedHost(host))
            return null;

        return host;
    }

    public static IReadOnlyList<WebSearchResult> DeduplicateByDomain(IEnumerable<WebSearchResult> results)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var output = new List<WebSearchResult>();

        foreach (var result in results)
        {
            if (IsDirectoryOrSocialUrl(result.Url) || IsBlockedUrl(result.Url))
                continue;

            var domain = ExtractDomain(result.Url);
            if (string.IsNullOrWhiteSpace(domain) && !string.IsNullOrWhiteSpace(result.Domain))
            {
                domain = NormalizeHost(result.Domain);
                if (IsDirectoryOrSocialHost(domain) || IsBlockedHost(domain))
                    domain = null;
            }

            if (string.IsNullOrWhiteSpace(domain))
                continue;

            if (!seen.Add(domain))
                continue;

            result.Domain = domain;
            output.Add(result);
        }

        return output;
    }

    private static string NormalizeHost(string host)
    {
        host = host.Trim().ToLowerInvariant();
        if (host.StartsWith("www."))
            host = host[4..];
        return host;
    }
}
