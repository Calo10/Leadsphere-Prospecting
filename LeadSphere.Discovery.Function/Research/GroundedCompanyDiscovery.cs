using System.Text;
using System.Text.Json;
using LeadSphere.Discovery.Function.Billing;
using LeadSphere.Discovery.Function.Intelligence;
using LeadSphere.Discovery.Function.Models;
using LeadSphere.Discovery.Function.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LeadSphere.Discovery.Function.Research;

public sealed record GroundedLead(AiCompanyData Company, double Fit, string? BuySignal, string? Summary, string SourceUrl, string Query, bool Local = false, bool Stale = false);

public sealed class GroundedBatch
{
    public List<GroundedLead> Leads { get; } = [];
    /// <summary>Why the provider could not go further: search_budget_exhausted, global_capacity_exhausted, queries_exhausted, ... (null = more is available).</summary>
    public string? Limitation { get; set; }
    public int Requests { get; set; }
    public int CacheHits { get; set; }
    /// <summary>Candidates read from the intelligence layer (no provider request) and how many of them the relevance evaluation accepted as companies.</summary>
    public int LocalCandidates { get; set; }
    public int LocalAccepted { get; set; }
    /// <summary>Local companies whose attributes are past their freshness window: served only when live research could not fill the request, flagged so they are re-verified.</summary>
    public int LocalStaleServed { get; set; }
}

public interface IGroundedCompanyDiscovery
{
    /// <summary>Next batch of companies supported by real provider results (domain = the result's own domain; the model never supplies it).</summary>
    Task<GroundedBatch> NextBatchAsync(SearchRecord search, WebSearchContext? context, int wanted, ISet<string> seenDomains, int maxRequests, CancellationToken ct);
}

/// <summary>
/// The AI orchestrator: the model plans queries and classifies REAL provider results; it is never the source of a company, domain or fact.
/// Query plan and pagination state are checkpointed in the research store, so a redelivered job continues where it stopped (and replays
/// cached pages for free).
/// </summary>
public sealed class GroundedCompanyDiscovery : IGroundedCompanyDiscovery
{
    private readonly IResearchProvider _provider;
    private readonly IModelJsonClient _model;
    private readonly IResearchStore _store;
    private readonly ResearchOptions _options;
    private readonly ILogger<GroundedCompanyDiscovery> _logger;

    private List<PlannedQuery>? _plan;
    private readonly List<Candidate> _pool = [];
    private readonly HashSet<string> _poolDomains = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Candidate> _localPool = [];
    private readonly List<Candidate> _stalePool = [];
    private bool _localLoaded;
    private readonly IIntelligence? _intel;
    private int _next;

    private sealed class PlannedQuery { public string Q { get; set; } = ""; public int Page { get; set; } public bool Done { get; set; } }
    private sealed record Candidate(string Domain, string Title, string Snippet, string Url, string Query, bool Local = false, bool Stale = false);

    public GroundedCompanyDiscovery(IResearchProvider provider, IModelJsonClient model, IResearchStore store, IOptions<ResearchOptions> options, ILogger<GroundedCompanyDiscovery> logger, IIntelligence? intelligence = null)
    {
        _intel = intelligence;
        _provider = provider;
        _model = model;
        _store = store;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<GroundedBatch> NextBatchAsync(SearchRecord search, WebSearchContext? context, int wanted, ISet<string> seenDomains, int maxRequests, CancellationToken ct)
    {
        var batch = new GroundedBatch();
        var scope = DiscoveryBillingScope.Current;
        var reqStart = scope?.ResearchQueriesUsed ?? 0;
        var hitStart = scope?.ResearchCacheHits ?? 0;

        // Local first: what the intelligence layer already knows is evaluated against THIS ICP (one metered classification, zero provider requests) before any live research.
        if (!_localLoaded && _intel is { Enabled: true })
        {
            _localLoaded = true;
            try
            {
                var icpText = new StringBuilder(SearchFeedbackSignals.OriginalProfile(search.ProfileDescription));
                if (search.Criteria is not null) icpText.Append(' ').Append(search.Criteria.Industry).Append(' ').Append(search.Criteria.Location).Append(' ').Append(search.Criteria.Tags);
                foreach (var l in await _intel.FindCompaniesAsync(search.OrgId, icpText.ToString(), ct))
                {
                    var domain = l.Company.Domain;
                    if (seenDomains.Contains(domain) || !_poolDomains.Add(domain)) continue; // already delivered to this organization or already pooled
                    var snippet = string.Join(" | ", new[] { l.Company.Description, l.Company.Industry, l.Company.Location, l.FreshSignal is null ? null : "Signal: " + l.FreshSignal }.Where(x => !string.IsNullOrWhiteSpace(x)));
                    // Fresh intelligence first; companies whose attributes are stale wait: live research (which refreshes them) gets the first chance to fill the request.
                    (l.AttributesStale ? _stalePool : _localPool).Add(new Candidate(domain, l.Company.Name, snippet, l.Company.SourceUrl ?? $"https://{domain}/", "local", true, l.AttributesStale));
                }
                batch.LocalCandidates = _localPool.Count + _stalePool.Count;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogWarning(ex, "Local intelligence lookup failed; continuing with live research"); }
        }
        while (batch.Leads.Count < wanted && _localPool.Count > 0)
        {
            var chunk = _localPool.Take(_options.ClassifyBatchSize).ToList();
            _localPool.RemoveRange(0, chunk.Count);
            var accepted = await ClassifyAsync(search, chunk, ct);
            foreach (var l in accepted) { if (seenDomains.Contains(l.Company.Domain!)) continue; batch.Leads.Add(l); batch.LocalAccepted++; }
        }
        if (batch.Leads.Count >= wanted) return batch;
        wanted -= batch.Leads.Count;

        // The query plan costs a model call: it is only built (or reloaded from its checkpoint) when live research is actually needed.
        _plan ??= await LoadOrBuildPlanAsync(search, context, ct);

        // Collect until the pool can fill the batch (candidates are cheap; classification keeps only real companies).
        var poolTarget = wanted * 2;
        while (_pool.Count < poolTarget && !ct.IsCancellationRequested)
        {
            if ((scope?.ResearchQueriesUsed ?? 0) >= maxRequests) { batch.Limitation = "search_budget_exhausted"; break; }
            var q = _plan.FirstOrDefault(p => !p.Done);
            if (q is null) { batch.Limitation = "queries_exhausted"; break; }
            var ctx = new WebSearchContext { Location = context?.Location, CountryCode = context?.CountryCode ?? "us", Language = context?.Language ?? "en", Start = q.Page == 0 ? null : q.Page * _options.ResultsPerQuery };
            var set = await _provider.SearchAsync(WithExclusions(q.Q), ctx, ct);
            if (set.Limitation is not null) { batch.Limitation = set.Limitation; break; }
            var fresh = 0;
            foreach (var r in set.Results)
            {
                var domain = CompanyHost(DomainNormalizer.ExtractDomain(r.Url));
                if (domain is null || seenDomains.Contains(domain) || !_poolDomains.Add(domain)) continue;
                _pool.Add(new Candidate(domain, r.Title, r.Snippet ?? "", r.Url, q.Q));
                fresh++;
            }
            q.Page++;
            // Adaptive pagination: a further page only while this one still produced enough new companies.
            if (fresh < _options.MinNewDomainsToPaginate || q.Page >= _options.MaxPagesPerQuery || set.Results.Count < FullPageThreshold) q.Done = true;
            await SavePlanAsync(search, ct);
        }

        // Classify in batches of real results.
        while (batch.Leads.Count < wanted && _pool.Count > 0)
        {
            var chunk = _pool.Take(_options.ClassifyBatchSize).ToList();
            _pool.RemoveRange(0, chunk.Count);
            var leads = await ClassifyAsync(search, chunk, ct);
            foreach (var l in leads) { if (seenDomains.Contains(l.Company.Domain!)) continue; batch.Leads.Add(l); }
        }
        // Live research could not fill the request (budget, capacity, no more queries): partial results are valid, so the stale local companies are offered as a flagged fallback.
        while (batch.Leads.Count < wanted && _stalePool.Count > 0)
        {
            var chunk = _stalePool.Take(_options.ClassifyBatchSize).ToList();
            _stalePool.RemoveRange(0, chunk.Count);
            foreach (var l in await ClassifyAsync(search, chunk, ct)) { if (seenDomains.Contains(l.Company.Domain!)) continue; batch.Leads.Add(l); batch.LocalAccepted++; batch.LocalStaleServed++; }
        }
        batch.Requests = (scope?.ResearchQueriesUsed ?? 0) - reqStart;
        batch.CacheHits = (scope?.ResearchCacheHits ?? 0) - hitStart;
        if (batch.Leads.Count == 0 && batch.Limitation is null && _plan.All(p => p.Done)) batch.Limitation = "queries_exhausted";
        return batch;
    }

    private static string PlanKey(SearchRecord s) => "plan:" + s.Id.ToString("N");

    private async Task<List<PlannedQuery>> LoadOrBuildPlanAsync(SearchRecord search, WebSearchContext? context, CancellationToken ct)
    {
        try
        {
            var saved = await _store.GetAsync(PlanKey(search), ct);
            if (saved is not null && JsonSerializer.Deserialize<List<PlannedQuery>>(saved) is { Count: > 0 } plan) return plan;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Plan checkpoint read failed"); }

        var icp = new StringBuilder(SearchFeedbackSignals.OriginalProfile(search.ProfileDescription));
        if (search.Criteria is not null)
        {
            if (!string.IsNullOrWhiteSpace(search.Criteria.Industry)) icp.Append(" Industry: ").Append(search.Criteria.Industry).Append('.');
            if (!string.IsNullOrWhiteSpace(search.Criteria.Location)) icp.Append(" Location: ").Append(search.Criteria.Location).Append('.');
            if (!string.IsNullOrWhiteSpace(search.Criteria.Tags)) icp.Append(" Tags: ").Append(search.Criteria.Tags).Append('.');
        }
        var system = "You plan web searches for B2B prospecting. Given an ideal customer profile (ICP), write Google queries whose results are the OWN WEBSITES of individual organizations that match the ICP, "
            + "not articles, rankings, directories, job boards, marketplaces or investors. The pattern that returned the most distinct real organizations per request (measured: 5-8 per request versus 1-2 for free-text queries) is: "
            + "\"about us\" \"<specific sub-type of organization>\" \"<one need or technology phrase the organization would write about itself>\" \"our team\" (each part in double quotes). "
            + "Use a DIFFERENT specific sub-type in every query (for healthcare: community health center, behavioral health practice, dental group, urgent care, home health agency, physical therapy, imaging center, pediatric practice, senior living...; "
            + "for software buyers: logistics operator, regional bank, property manager, manufacturer...). Cover the ICP's sub-types broadly instead of repeating one. LOCATION: if the profile names a country, region or city, EVERY query must include it in double quotes and be written in the language companies there use on their own sites; only when it names none, add a US state or city to at most a quarter of the queries. "
            + "First decide which side the ICP describes. If it describes companies that SELL something (vendors, agencies, studios), use their own service wording as the sub-type. If it describes BUYERS or companies with a need, "
            + "do NOT query the vendors that serve them: query the buyers' own about pages. Never use the words best, top, list, ranking, directory or 'companies in'. Reply JSON: {\"queries\":[\"...\"]} ordered from most to least "
            + "likely to return distinct matching organizations.";
        // Measured: one about-us query plus its follow-up pages yields ~5 companies, so the plan must be wide enough for the plan's depth (a 13-query plan ended at 73 of 100).
        var depthTarget = DiscoveryBillingScope.Current?.MaxCompanies ?? 0;
        var planned = Math.Clamp(Math.Max(_options.PlannedQueries, (int)Math.Ceiling(depthTarget / 5.0) + 2), 1, 60);
        var user = $"Profile:\n{icp}\n\nWrite {planned} queries.";
        var queries = new List<string>();
        using (var doc = await _model.CompleteAsync("ai_queries", system, user, 1500, ct))
            if (doc is not null && doc.RootElement.TryGetProperty("queries", out var arr) && arr.ValueKind == JsonValueKind.Array)
                foreach (var e in arr.EnumerateArray())
                    if (e.ValueKind == JsonValueKind.String && e.GetString() is { Length: >= 8 } q) queries.Add(q.Trim());
        var plan2 = queries.Distinct(StringComparer.OrdinalIgnoreCase).Take(planned).Select(q => new PlannedQuery { Q = q }).ToList();
        if (plan2.Count == 0)
            plan2 = WebSearchQueryBuilder.BuildQueries(search, 6).Select(q => new PlannedQuery { Q = q }).ToList();
        _plan = plan2;
        await SavePlanAsync(search, ct);
        return plan2;
    }

    private async Task SavePlanAsync(SearchRecord search, CancellationToken ct)
    {
        try { await _store.PutAsync(PlanKey(search), "plan", search.OrgId, JsonSerializer.Serialize(_plan), TimeSpan.FromDays(3), ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Plan checkpoint write failed"); }
    }

    private async Task<List<GroundedLead>> ClassifyAsync(SearchRecord search, List<Candidate> chunk, CancellationToken ct)
    {
        var icp = SearchFeedbackSignals.OriginalProfile(search.ProfileDescription);
        var system = "You classify REAL web search results for B2B prospecting. Use ONLY the title, snippet and domain given; never add facts that are not there. "
            + "For each result decide if it is the own website of ONE operating company (not an article, ranking, directory, review site, third-party job board, marketplace, forum, "
            + "government/education page, PDF, or a page about many companies). A careers/jobs page hosted on a company's own domain counts as that company's website. If yes give: name (as the site names itself), industry, location only if stated, "
            + "fit 0..1 against the profile, buySignal only if the snippet shows one (hiring, funding, expansion...), summary one short sentence. "
            + "If size or stage is not stated, do not penalize it (use 0.4-0.6 when the type matches). Fit must respect WHICH SIDE the profile describes: if the profile describes buyers/companies with a need and this company is a vendor that sells that service, "
            + "or the reverse, fit is 0.1 or lower. A company that fits the profile only loosely gets 0.3-0.5; a clear match 0.7+. "
            + "If the profile names a country, region or city, a company gets fit 0.1 or lower unless the title, snippet, domain (for example its country suffix) or address shows it is based or has an office there. "
            + "Reply JSON: {\"results\":[{\"i\":0,\"company\":true,\"name\":\"\",\"industry\":null,\"location\":null,\"fit\":0.0,\"buySignal\":null,\"summary\":\"\"}]} "
            + "with one item per input index.";
        var sb = new StringBuilder("Profile: " + icp + "\n\nResults:\n");
        for (var i = 0; i < chunk.Count; i++)
            sb.Append(i).Append(" | ").Append(chunk[i].Domain).Append(" | ").Append(Cut(chunk[i].Title, 120)).Append(" | ").AppendLine(Cut(chunk[i].Snippet, 260));
        var list = new List<GroundedLead>();
        using var doc = await _model.CompleteAsync("ai_classify", system, sb.ToString(), 6000, ct);
        if (doc is null || !doc.RootElement.TryGetProperty("results", out var arr) || arr.ValueKind != JsonValueKind.Array) return list;
        foreach (var e in arr.EnumerateArray())
        {
            if (!e.TryGetProperty("i", out var iEl) || iEl.ValueKind != JsonValueKind.Number) continue;
            var i = iEl.GetInt32();
            if (i < 0 || i >= chunk.Count) continue;
            if (!(e.TryGetProperty("company", out var c) && c.ValueKind == JsonValueKind.True)) continue;
            var name = Str(e, "name");
            if (string.IsNullOrWhiteSpace(name)) continue;
            var fit = e.TryGetProperty("fit", out var f) && f.ValueKind == JsonValueKind.Number ? Math.Clamp(f.GetDouble(), 0, 1) : 0.5;
            var cand = chunk[i];
            list.Add(new GroundedLead(new AiCompanyData
            {
                Name = name!.Trim(), Domain = cand.Domain, Website = $"https://{cand.Domain}/", Industry = Str(e, "industry"), Location = Str(e, "location"),
                Description = Str(e, "summary"),
            }, fit, Str(e, "buySignal"), Str(e, "summary"), cand.Url, cand.Query, cand.Local, cand.Stale));
            if (!cand.Local && _intel is { Enabled: true })
            {
                // Public facts only (no Fit Score, ICP or search): the identity and description of the company as its search result states them, plus a dated signal when the result shows one.
                try { await _intel.RecordCompanyAsync(search.OrgId, cand.Domain, name!, Str(e, "industry"), Str(e, "location"), Str(e, "summary"), IntelSources.SearchResult, cand.Url, Str(e, "buySignal"), ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Intelligence write-back failed for {Domain}", cand.Domain); }
            }
        }
        return list;
    }

    /// <summary>Directories, rankings and encyclopedias are never the answer: they are excluded in the query itself, which costs nothing extra.</summary>
    /// <summary>Google rarely returns exactly 10 organic results (8-9 is a normal full page); measured pages 2-3 of such queries still gave 4-6 new companies per request.</summary>
    private int FullPageThreshold => Math.Max(5, _options.ResultsPerQuery - 3);

    internal static string WithExclusions(string query) =>
        // Quoted "about us" queries already return organization pages (measured), and extra exclusions only narrow them: leave them untouched.
        query.Contains(" -best", StringComparison.OrdinalIgnoreCase) || query.Contains('"') ? query : query.Trim() + " -best -top -list -ranking -clutch -wikipedia -reddit";

    private static readonly string[] JobBoardSuffixes =
    [
        "myworkdayjobs.com", "greenhouse.io", "lever.co", "ashbyhq.com", "smartrecruiters.com", "icims.com", "workable.com", "jobvite.com", "bamboohr.com",
        "indeed.com", "glassdoor.com", "ziprecruiter.com", "wellfound.com", "builtin.com", "dice.com", "monster.com", "reddit.com", "quora.com", "medium.com",
        "wikipedia.org", "youtube.com", "github.com", "scribd.com", "studocu.com", "wordpress.com", "blogspot.com",
    ];

    private static readonly string[] CareerPrefixes = ["careers.", "career.", "jobs.", "mycareer.", "apply.", "recruiting.", "talent."];

    /// <summary>The company's own site: career/job sub-hosts collapse to the main domain and job boards/forums/blogs are not companies.</summary>
    internal static string? CompanyHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return null;
        host = host.Trim().ToLowerInvariant();
        if (JobBoardSuffixes.Any(x => host == x || host.EndsWith("." + x, StringComparison.Ordinal))) return null;
        foreach (var prefix in CareerPrefixes)
            if (host.StartsWith(prefix, StringComparison.Ordinal)) { host = host[prefix.Length..]; break; }
        if (host.StartsWith("www.", StringComparison.Ordinal)) host = host[4..];
        return host.Contains('.') ? host : null;
    }

    private static string Cut(string s, int n) => s.Length <= n ? s : s[..n];
    private static string? Str(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString() : null;
}
