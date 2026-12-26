using System.Text.RegularExpressions;
using LeadSphere.Discovery.Function.Infrastructure;
using LeadSphere.Discovery.Function.Models;
using LeadSphere.Discovery.Function.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LeadSphere.Discovery.Function.Services;

public interface ILinkedInPeopleDiscoveryService
{
    Task<IReadOnlyList<AiContactData>> DiscoverDecisionMakersAsync(
        string companyName,
        string? domain,
        string? linkedInCompanyUrl,
        CancellationToken cancellationToken,
        string? country = null);
    Task<IReadOnlyList<AiContactData>> DiscoverMatchingPeopleAsync(
        SearchRecord search,
        WebSearchContext? context,
        int maxContacts,
        CancellationToken cancellationToken);
}

public sealed class LinkedInPeopleDiscoveryService : ILinkedInPeopleDiscoveryService
{
    private static readonly Regex LinkedInProfileRegex = new(
        @"https?://(?:[\w.-]+\.)?linkedin\.com/in/[\w%-]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TitleParseRegex = new(
        @"^(.+?)\s[-–|]\s(.+?)(?:\s[-–|]\s|$)",
        RegexOptions.Compiled);

    private static readonly Regex AtCompanyRegex = new(
        @"^(.+?)\s[-–|]\s(.+?)\s(?:at|@|en)\s",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] DecisionQueries =
    [
        "CEO OR Founder OR \"Co-Founder\" OR President OR Owner",
        "\"VP\" OR \"Vice President\" OR Director OR \"Head of\"",
        "CTO OR CFO OR CMO OR COO OR CRO OR \"Managing Director\"",
        "\"Head of Sales\" OR \"Sales Director\" OR \"Commercial Director\" OR \"Business Development\"",
        "\"General Manager\" OR \"Country Manager\" OR \"Regional Director\" OR Partner",
        "CHRO OR \"Head of HR\" OR \"Head of Marketing\" OR \"Head of Operations\""
    ];

    private readonly IWebSearchService _webSearch;
    private readonly ILocationResolutionService _locations;
    private readonly DiscoveryOptions _options;
    private readonly ILogger<LinkedInPeopleDiscoveryService> _logger;

    public LinkedInPeopleDiscoveryService(
        IWebSearchService webSearch,
        ILocationResolutionService locations,
        IOptions<DiscoveryOptions> options,
        ILogger<LinkedInPeopleDiscoveryService> logger)
    {
        _webSearch = webSearch;
        _locations = locations;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<AiContactData>> DiscoverDecisionMakersAsync(
        string companyName,
        string? domain,
        string? linkedInCompanyUrl,
        CancellationToken cancellationToken,
        string? country = null)
    {
        var contacts = new List<AiContactData>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cleanName = CleanCompanyName(companyName);
        var targetCount = Math.Min(_options.MaxContactsPerCompany, 12);

        var roleClause = string.Join(" OR ", DecisionQueries);
        var place = string.IsNullOrWhiteSpace(country) ? "" : $" \"{country}\"";
        var query = $"site:linkedin.com/in \"{cleanName}\"{place} ({roleClause})";
        await CollectFromQueryAsync(query, linkedInCompanyUrl, contacts, seenUrls, maxResults: 10, cancellationToken);

        _logger.LogInformation("Discovered {Count} LinkedIn decision-makers for {Company}", contacts.Count, cleanName);
        return ContactQualityFilter.MergeAndRank(contacts, [], linkedInCompanyUrl).Take(targetCount).ToList();
    }

    public async Task<IReadOnlyList<AiContactData>> DiscoverMatchingPeopleAsync(
        SearchRecord search,
        WebSearchContext? context,
        int maxContacts,
        CancellationToken cancellationToken)
    {
        var contacts = new List<AiContactData>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var intent = SearchIntentResolver.Resolve(
            search,
            await _locations.ResolveAsync(SearchIntentResolver.RawLocation(search), cancellationToken));
        var profile = TrimForQuery(intent.Profile);
        var location = intent.Location;
        var industry = intent.Industry;

        var queries = new List<string>();
        if (!string.IsNullOrWhiteSpace(profile))
            queries.Add($"site:linkedin.com/in {profile} {location}".Trim());
        if (!string.IsNullOrWhiteSpace(industry))
            queries.Add($"site:linkedin.com/in \"{industry}\" {location}".Trim());
        if (!string.IsNullOrWhiteSpace(profile))
            queries.Add($"{profile} linkedin {location}".Trim());
        if (!string.IsNullOrWhiteSpace(industry) && !string.IsNullOrWhiteSpace(location))
            queries.Add($"site:linkedin.com/in {industry} {location} profile");

        foreach (var query in queries
            .Select(q => q.Trim())
            .Where(q => q.Length >= 8)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(Math.Max(1, _options.MaxSearchQueries)))
        {
            await CollectFromQueryAsync(
                query,
                linkedInCompanyUrl: null,
                contacts,
                seenUrls,
                maxResults: 15,
                cancellationToken,
                context,
                requireDecisionMaker: false);
        }

        _logger.LogInformation(
            "Discovered {Count} profile-matching people for search {SearchId}",
            contacts.Count,
            search.Id);
        return contacts.Take(Math.Max(1, maxContacts)).ToList();
    }

    private static string TrimForQuery(string? profile)
    {
        profile = (profile ?? string.Empty).Trim();
        return profile.Length > 80 ? profile[..80] : profile;
    }

    private async Task CollectFromQueryAsync(
        string query,
        string? linkedInCompanyUrl,
        List<AiContactData> contacts,
        HashSet<string> seenUrls,
        int maxResults,
        CancellationToken cancellationToken,
        WebSearchContext? context = null,
        bool requireDecisionMaker = true)
    {
        try
        {
            var results = await _webSearch.SearchAsync(query, maxResults, context, cancellationToken);
            foreach (var contact in ParseResults(results, linkedInCompanyUrl, requireDecisionMaker))
            {
                if (string.IsNullOrWhiteSpace(contact.LinkedInUrl) || !seenUrls.Add(contact.LinkedInUrl))
                    continue;

                contacts.Add(contact);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "LinkedIn people search failed for query {Query}", query);
        }
    }

    private static IEnumerable<AiContactData> ParseResults(
        IReadOnlyList<WebSearchResult> results,
        string? linkedInCompanyUrl,
        bool requireDecisionMaker = true)
    {
        foreach (var result in results)
        {
            var profileMatch = LinkedInProfileRegex.Match(result.Url);
            if (!profileMatch.Success)
                continue;

            var profileUrl = LinkedInContactUrl.NormalizePersonal(profileMatch.Value, linkedInCompanyUrl);
            if (profileUrl is null)
                continue;
            var title = result.Title.Trim();

            var (fullName, jobTitle) = ParseLinkedInTitle(title);
            if (string.IsNullOrWhiteSpace(fullName) && !requireDecisionMaker)
            {
                var cleaned = title.Replace("| LinkedIn", "", StringComparison.OrdinalIgnoreCase).Trim();
                if (IsValidParsedName(cleaned) && !cleaned.Contains(" – ", StringComparison.Ordinal) && !cleaned.Contains(" - ", StringComparison.Ordinal))
                    fullName = cleaned;
            }
            if (string.IsNullOrWhiteSpace(fullName))
                continue;

            if (requireDecisionMaker && !ContactQualityFilter.IsDecisionMakerTitle(jobTitle))
                continue;

            var parts = fullName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            yield return new AiContactData
            {
                FirstName = parts.Length > 0 ? parts[0] : null,
                LastName = parts.Length > 1 ? string.Join(' ', parts.Skip(1)) : null,
                FullName = fullName,
                JobTitle = jobTitle,
                LinkedInUrl = profileUrl,
                SourceTitle = title,
                SourceSnippet = result.Snippet
            };
        }
    }

    private static (string? FullName, string? JobTitle) ParseLinkedInTitle(string title)
    {
        title = title.Replace("| LinkedIn", "", StringComparison.OrdinalIgnoreCase).Trim();

        var match = TitleParseRegex.Match(title);
        if (match.Success)
        {
            var name = match.Groups[1].Value.Trim();
            var job = match.Groups[2].Value.Trim();
            if (IsValidParsedName(name))
                return (name, job);
        }

        var atMatch = AtCompanyRegex.Match(title);
        if (atMatch.Success)
        {
            var name = atMatch.Groups[1].Value.Trim();
            var job = atMatch.Groups[2].Value.Trim();
            if (IsValidParsedName(name))
                return (name, job);
        }

        return (null, null);
    }

    private static bool IsValidParsedName(string name) =>
        !name.Contains("LinkedIn", StringComparison.OrdinalIgnoreCase) && name.Length >= 3;

    private static string CleanCompanyName(string name)
    {
        name = Regex.Replace(name, @"\s[-|–].*$", string.Empty).Trim();
        name = Regex.Replace(name, @"\b(Inc|LLC|Ltd|S\.A\.|SA|Corp|Corporation|Company)\b\.?", "", RegexOptions.IgnoreCase).Trim();
        return name;
    }
}
