using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using LeadSphere.Discovery.Function.Billing;
using LeadSphere.Discovery.Function.Infrastructure;
using LeadSphere.Discovery.Function.Models;
using LeadSphere.Discovery.Function.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LeadSphere.Discovery.Function.Research;

/// <summary>One answer of a research provider. <see cref="Billable"/> is true only when a paid provider request really happened.</summary>
public sealed record ResearchResultSet(IReadOnlyList<WebSearchResult> Results, bool FromCache, bool Billable, string? Limitation = null)
{
    public static ResearchResultSet Empty(string limitation) => new([], false, false, limitation);
}

/// <summary>Research provider abstraction: SerpAPI today; any other web research provider can implement it later.</summary>
public interface IResearchProvider
{
    string Name { get; }
    Task<ResearchResultSet> SearchAsync(string query, WebSearchContext? context, CancellationToken ct);
}

/// <summary>Durable store of public provider results. Rows never carry tenant data; "plan" rows (org-scoped) hold research checkpoints.</summary>
public interface IResearchStore
{
    Task<string?> GetAsync(string key, CancellationToken ct);
    Task PutAsync(string key, string kind, Guid? orgId, string json, TimeSpan ttl, CancellationToken ct);
    /// <summary>Atomically takes one unit of the global provider capacity (hour and month buckets); false when either is exhausted.</summary>
    Task<bool> TryTakeGlobalAsync(int hourlyLimit, int monthlyLimit, DateTimeOffset now, CancellationToken ct);
    /// <summary>Gives a unit back (the provider call failed before being billed).</summary>
    Task ReturnGlobalAsync(DateTimeOffset now, CancellationToken ct);
    /// <summary>Retention: removes expired entries (results and checkpoints). Returns the number removed.</summary>
    Task<int> PurgeExpiredAsync(DateTimeOffset now, CancellationToken ct) => Task.FromResult(0);
    /// <summary>Deletion: removes everything cached for one organization (its partition and its checkpoints).</summary>
    Task<int> InvalidateOrgAsync(Guid orgId, CancellationToken ct) => Task.FromResult(0);
    /// <summary>Deletion: removes cached entries that mention a domain or a person, within one organization or, with no organization, everywhere.</summary>
    Task<int> InvalidateContainingAsync(Guid? orgId, string needle, CancellationToken ct) => Task.FromResult(0);
}

public sealed class SqlResearchStore : IResearchStore
{
    private readonly ISqlConnectionFactory _factory;
    private static int _ensured;

    public SqlResearchStore(ISqlConnectionFactory factory) => _factory = factory;

    private async Task EnsureAsync(Microsoft.Data.SqlClient.SqlConnection c, CancellationToken ct)
    {
        if (Volatile.Read(ref _ensured) == 1) return;
        await c.ExecuteAsync(new CommandDefinition(@"
            IF OBJECT_ID('dbo.ls_research_cache') IS NULL
                CREATE TABLE dbo.ls_research_cache (
                    cache_key char(64) NOT NULL PRIMARY KEY,
                    kind nvarchar(20) NOT NULL,
                    org_id uniqueidentifier NULL,
                    payload nvarchar(max) NOT NULL,
                    created_at datetimeoffset NOT NULL DEFAULT SYSUTCDATETIME(),
                    expires_at datetimeoffset NOT NULL);
            IF OBJECT_ID('dbo.ls_research_global_usage') IS NULL
                CREATE TABLE dbo.ls_research_global_usage (
                    bucket varchar(20) NOT NULL PRIMARY KEY,
                    used int NOT NULL DEFAULT 0,
                    updated_at datetimeoffset NOT NULL DEFAULT SYSUTCDATETIME());", cancellationToken: ct));
        Volatile.Write(ref _ensured, 1);
    }

    public async Task<string?> GetAsync(string key, CancellationToken ct)
    {
        await using var c = _factory.CreateConnection();
        await c.OpenAsync(ct);
        await EnsureAsync(c, ct);
        return await c.QueryFirstOrDefaultAsync<string>(new CommandDefinition(
            "SELECT payload FROM dbo.ls_research_cache WHERE cache_key = @K AND expires_at > SYSUTCDATETIME()", new { K = key }, cancellationToken: ct));
    }

    public async Task PutAsync(string key, string kind, Guid? orgId, string json, TimeSpan ttl, CancellationToken ct)
    {
        await using var c = _factory.CreateConnection();
        await c.OpenAsync(ct);
        await EnsureAsync(c, ct);
        await c.ExecuteAsync(new CommandDefinition(@"
            MERGE dbo.ls_research_cache WITH (UPDLOCK, HOLDLOCK) AS t USING (SELECT @K AS k) s ON t.cache_key = s.k
            WHEN MATCHED THEN UPDATE SET payload = @P, kind = @Kind, org_id = @Org, created_at = SYSUTCDATETIME(), expires_at = @Exp
            WHEN NOT MATCHED THEN INSERT (cache_key, kind, org_id, payload, expires_at) VALUES (@K, @Kind, @Org, @P, @Exp);",
            new { K = key, Kind = kind, Org = orgId, P = json, Exp = DateTimeOffset.UtcNow.Add(ttl) }, cancellationToken: ct));
    }

    public async Task<int> PurgeExpiredAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var c = _factory.CreateConnection(); await c.OpenAsync(ct); await EnsureAsync(c, ct);
        int total = 0, n;
        do { n = await c.ExecuteAsync(new CommandDefinition("DELETE TOP (2000) FROM dbo.ls_research_cache WHERE expires_at <= @Now", new { Now = now }, cancellationToken: ct)); total += n; } while (n >= 2000);
        return total;
    }

    public async Task<int> InvalidateOrgAsync(Guid orgId, CancellationToken ct)
    {
        await using var c = _factory.CreateConnection(); await c.OpenAsync(ct); await EnsureAsync(c, ct);
        return await c.ExecuteAsync(new CommandDefinition("DELETE dbo.ls_research_cache WHERE org_id = @Org", new { Org = orgId }, cancellationToken: ct));
    }

    public async Task<int> InvalidateContainingAsync(Guid? orgId, string needle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(needle)) return 0;
        await using var c = _factory.CreateConnection(); await c.OpenAsync(ct); await EnsureAsync(c, ct);
        var like = "%" + needle.Trim().Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]") + "%";
        // A shared (org_id NULL) entry is removed by any request that mentions it; an organization request also covers its own partition.
        return await c.ExecuteAsync(new CommandDefinition("DELETE dbo.ls_research_cache WHERE payload LIKE @Like AND (@Org IS NULL OR org_id = @Org OR org_id IS NULL)", new { Like = like, Org = orgId }, commandTimeout: 120, cancellationToken: ct));
    }

    public async Task<bool> TryTakeGlobalAsync(int hourlyLimit, int monthlyLimit, DateTimeOffset now, CancellationToken ct)
    {
        var hour = now.UtcDateTime.ToString("yyyyMMddHH");
        var month = now.UtcDateTime.ToString("yyyyMM");
        await using var c = _factory.CreateConnection();
        await c.OpenAsync(ct);
        await EnsureAsync(c, ct);
        // One serializable transaction: both buckets are checked and incremented together, so concurrent jobs cannot overshoot.
        await using var tx = await c.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var rows = (await c.QueryAsync<(string Bucket, int Used)>(new CommandDefinition(
            "SELECT bucket, used FROM dbo.ls_research_global_usage WITH (UPDLOCK, HOLDLOCK) WHERE bucket IN (@H, @M)", new { H = "h" + hour, M = "m" + month }, tx, cancellationToken: ct))).ToDictionary(r => r.Bucket, r => r.Used);
        if (rows.GetValueOrDefault("h" + hour) >= hourlyLimit || rows.GetValueOrDefault("m" + month) >= monthlyLimit)
        {
            await tx.RollbackAsync(ct);
            return false;
        }
        foreach (var b in new[] { "h" + hour, "m" + month })
            await c.ExecuteAsync(new CommandDefinition(@"
                MERGE dbo.ls_research_global_usage AS t USING (SELECT @B AS b) s ON t.bucket = s.b
                WHEN MATCHED THEN UPDATE SET used = used + 1, updated_at = SYSUTCDATETIME()
                WHEN NOT MATCHED THEN INSERT (bucket, used) VALUES (@B, 1);", new { B = b }, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task ReturnGlobalAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var c = _factory.CreateConnection();
        await c.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition(
            "UPDATE dbo.ls_research_global_usage SET used = CASE WHEN used > 0 THEN used - 1 ELSE 0 END WHERE bucket IN (@H, @M)",
            new { H = "h" + now.UtcDateTime.ToString("yyyyMMddHH"), M = "m" + now.UtcDateTime.ToString("yyyyMM") }, cancellationToken: ct));
    }
}

/// <summary>
/// SerpAPI behind <see cref="IResearchProvider"/>. Order of every request: cache (free, never billed) → per-search budget → global provider
/// capacity → metered provider call (Nexa reservation/confirmation lives in <see cref="IWebSearchService"/>). A cached or refused request is
/// never counted as a provider request.
/// </summary>
public sealed class SerpApiResearchProvider : IResearchProvider
{
    private readonly IWebSearchService _search;
    private readonly IResearchStore _store;
    private readonly ResearchOptions _options;
    private readonly ILogger<SerpApiResearchProvider> _logger;

    public SerpApiResearchProvider(IWebSearchService search, IResearchStore store, IOptions<ResearchOptions> options, ILogger<SerpApiResearchProvider> logger)
    {
        _search = search;
        _store = store;
        _options = options.Value;
        _logger = logger;
    }

    public string Name => "serpapi";

    internal static string CacheKey(string query, WebSearchContext? c, Guid? tenant = null)
    {
        var raw = string.Join('|', "serpapi", "google", query.Trim().ToLowerInvariant(), c?.CountryCode?.ToLowerInvariant(), c?.Language?.ToLowerInvariant(),
            c?.Location?.Trim().ToLowerInvariant(), c?.Start ?? 0);
        if (tenant is { } t && t != Guid.Empty) raw += "|org:" + t.ToString("N");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
    }

    public async Task<ResearchResultSet> SearchAsync(string query, WebSearchContext? context, CancellationToken ct)
    {
        var scope = DiscoveryBillingScope.Current;
        var key = CacheKey(query, context, _options.CrossTenantCache ? null : scope?.OrgId);
        try
        {
            var cached = await _store.GetAsync(key, ct);
            if (cached is not null)
            {
                scope?.NoteResearchCacheHit();
                return new ResearchResultSet(JsonSerializer.Deserialize<List<WebSearchResult>>(cached) ?? [], true, false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Research cache read failed"); }

        if (scope is not null && !scope.TryTakeResearchQuery())
            return ResearchResultSet.Empty("search_budget_exhausted");

        var now = DateTimeOffset.UtcNow;
        bool took;
        try { took = await _store.TryTakeGlobalAsync(_options.GlobalHourlyLimit, _options.GlobalMonthlyLimit, now, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Fail closed: without the shared counter we cannot guarantee the provider plan is respected.
            _logger.LogWarning(ex, "Global research limiter unavailable; provider call refused");
            scope?.GiveBackResearchQuery();
            return ResearchResultSet.Empty("global_limiter_unavailable");
        }
        if (!took)
        {
            scope?.GiveBackResearchQuery();
            return ResearchResultSet.Empty("global_capacity_exhausted");
        }

        IReadOnlyList<WebSearchResult> results;
        try
        {
            results = await _search.SearchAsync(query, _options.ResultsPerQuery, context, ct, countAgainstBudget: false, providerOverride: "serpapi");
        }
        catch (Exception ex) when (ex is not Nexa.Billing.Client.BillingDeniedException)
        {
            // Billing refusals propagate (partial results are reported by the caller). Anything else (timeout, 5xx, network) is a provider
            // failure: the unit goes back, the job keeps its partial results, and the next delivery retries the same query.
            await _store.ReturnGlobalAsync(now, CancellationToken.None);
            scope?.GiveBackResearchQuery();
            if (ex is OperationCanceledException && ct.IsCancellationRequested) throw;
            _logger.LogWarning(ex, "Research provider request failed; returning a provider_unavailable limitation");
            return ResearchResultSet.Empty("provider_unavailable");
        }

        try { await _store.PutAsync(key, "serp", _options.CrossTenantCache ? null : scope?.OrgId, JsonSerializer.Serialize(results), TimeSpan.FromDays(Math.Max(1, _options.CacheDays)), ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Research cache write failed"); }
        return new ResearchResultSet(results, false, true);
    }
}
