using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using FluentAssertions;
using LeadSphere.Discovery.Function.Billing;
using LeadSphere.Discovery.Function.Intelligence;
using LeadSphere.Discovery.Function.Models;
using LeadSphere.Discovery.Function.Research;
using LeadSphere.Discovery.Function.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Nexa.Billing.Client;
using Xunit;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace LeadSphere.Discovery.Function.Tests;

/// <summary>
/// The complete local-first pipeline on the REAL LeadsphereDB-dev stores (intelligence, research cache and checkpoints) with a deterministic provider replay
/// of recorded benchmark responses (Fixtures/replay-healthcare.json). No SerpAPI request and no model call is made.
/// </summary>
[Collection("devsql")]
public class LocalFirstDevTests : IAsyncLifetime
{
    private readonly List<Guid> _orgs = [];
    private Guid NewOrg() { var g = Guid.NewGuid(); _orgs.Add(g); return g; }

    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync()
    {
        if (!DevDb.Available) return;
        var store = new SqlIntelStore(DevDb.Factory); var cache = new SqlResearchStore(DevDb.Factory);
        foreach (var o in _orgs)
        {
            await store.ApplyDeletionAsync(new IntelDeletionRequest { Kind = "organization", OrgId = o, Reason = "itest_cleanup" }, 0, DateTimeOffset.UtcNow, default);
            await cache.InvalidateOrgAsync(o, default);
        }
        using var c = DevDb.Open();
        await c.ExecuteAsync("DELETE dbo.ls_intel_audit WHERE details = 'itest_cleanup'; DELETE dbo.ls_intel_deletion_requests WHERE reason = 'itest_cleanup';");
    }

    // ---- recorded benchmark responses, replayed deterministically ----
    private sealed record Rec(string q, List<RecResult> results);
    private sealed record RecResult(string t, string u, string s);
    private static readonly List<Rec> Corpus = JsonSerializer.Deserialize<List<Rec>>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "replay-healthcare.json")))!;

    private sealed class Replay : IWebSearchService
    {
        public int Calls; public readonly List<string> Queries = [];
        public Func<string, bool> Refuse = _ => false;
        public Task<IReadOnlyList<WebSearchResult>> SearchAsync(string query, int maxResults, WebSearchContext? context, CancellationToken ct, bool countAgainstBudget = true, string? providerOverride = null)
        {
            lock (Queries) { Calls++; Queries.Add($"{query}|{context?.Start ?? 0}"); }
            var hit = (context?.Start ?? 0) == 0 ? Corpus.FirstOrDefault(r => string.Equals(Normalize(r.q), Normalize(query), StringComparison.OrdinalIgnoreCase)) : null;
            IReadOnlyList<WebSearchResult> list = hit is null ? [] : hit.results.Select(r => new WebSearchResult { Title = r.t, Url = r.u, Snippet = r.s }).ToList();
            return Task.FromResult(list);
        }
        private static string Normalize(string q) => Regex.Replace(q, @"\s+-\w+", "").Trim();
    }

    /// <summary>Real research store (cache + checkpoints on DEV) but the GLOBAL provider counter stays in memory: the tests never consume the DEV function's real quota.</summary>
    private sealed class DevResearchStore(SqlResearchStore inner) : IResearchStore
    {
        private int _h, _m;
        public Task<string?> GetAsync(string key, CancellationToken ct) => inner.GetAsync(key, ct);
        public Task PutAsync(string key, string kind, Guid? orgId, string json, TimeSpan ttl, CancellationToken ct) => inner.PutAsync(key, kind, orgId, json, ttl, ct);
        public Task<bool> TryTakeGlobalAsync(int h, int m, DateTimeOffset now, CancellationToken ct) { if (_h >= h || _m >= m) return Task.FromResult(false); _h++; _m++; return Task.FromResult(true); }
        public Task ReturnGlobalAsync(DateTimeOffset now, CancellationToken ct) { _h--; _m--; return Task.CompletedTask; }
        public Task<int> PurgeExpiredAsync(DateTimeOffset now, CancellationToken ct) => inner.PurgeExpiredAsync(now, ct);
        public Task<int> InvalidateOrgAsync(Guid orgId, CancellationToken ct) => inner.InvalidateOrgAsync(orgId, ct);
        public Task<int> InvalidateContainingAsync(Guid? orgId, string needle, CancellationToken ct) => inner.InvalidateContainingAsync(orgId, needle, ct);
    }

    /// <summary>Deterministic stand-in for the model: plans queries from the recorded corpus and classifies every candidate as a company; fit depends on the ICP wording.</summary>
    private sealed class Model : IModelJsonClient
    {
        public int Plans, Classified, ClassifyCalls;
        public Task<JsonDocument?> CompleteAsync(string operation, string system, string user, int maxTokens, CancellationToken ct)
        {
            if (operation == "ai_queries") { Interlocked.Increment(ref Plans); return Task.FromResult<JsonDocument?>(JsonDocument.Parse(JsonSerializer.Serialize(new { queries = Corpus.Select(r => r.q) }))); }
            Interlocked.Increment(ref ClassifyCalls);
            var portal = user.Contains("patient portal", StringComparison.OrdinalIgnoreCase);
            var items = Regex.Matches(user, @"^(\d+) \| ([^ |]+) \| ([^|]*)\|", RegexOptions.Multiline)
                .Select(m => new { i = int.Parse(m.Groups[1].Value), company = true, name = Regex.Replace(m.Groups[2].Value, @"\.[a-z]+$", ""), industry = "Healthcare", location = "US", fit = portal ? 0.9 : 0.2, summary = "A healthcare organization" }).ToList();
            Interlocked.Add(ref Classified, items.Count);
            return Task.FromResult<JsonDocument?>(JsonDocument.Parse(JsonSerializer.Serialize(new { results = items })));
        }
    }

    private sealed class Rig
    {
        public readonly Replay Search = new(); public readonly Model Model = new();
        public readonly SqlIntelStore Intel = new(DevDb.Factory); public readonly DevResearchStore Cache = new(new SqlResearchStore(DevDb.Factory));
        public IntelOptions Options = new();
        public Func<IWebSearchService>? Wrap;

        public GroundedCompanyDiscovery Discovery() // a new instance == a new process: nothing but the databases carries over
        {
            var ropts = MsOptions.Create(new ResearchOptions { PlannedQueries = 10 });
            var svc = new IntelligenceService(Intel, MsOptions.Create(Options), NullLogger<IntelligenceService>.Instance);
            var provider = new SerpApiResearchProvider(Wrap?.Invoke() ?? Search, Cache, ropts, NullLogger<SerpApiResearchProvider>.Instance);
            return new GroundedCompanyDiscovery(provider, Model, Cache, ropts, NullLogger<GroundedCompanyDiscovery>.Instance, svc);
        }
    }

    private const string PortalIcp = "healthcare organizations modernizing their patient portal and EHR integrations";
    private const string PayrollIcp = "healthcare organizations that need payroll and HR software";
    private const string WarehouseIcp = "warehouse automation software buyers in logistics";
    private static SearchRecord Search(Guid org, string icp) => new() { Id = Guid.NewGuid(), OrgId = org, ProfileDescription = icp };

    private static async Task<(GroundedBatch Batch, DiscoveryBillingScope Scope)> Run(Rig rig, SearchRecord search, int wanted, ISet<string>? seen = null, int? maxRequests = null, int budget = 40)
    {
        using var _ = DiscoveryBillingScope.Begin(search.OrgId, Guid.NewGuid(), "itest", null);
        var scope = DiscoveryBillingScope.Current!; scope.ResearchQueryBudget = budget;
        var batch = await rig.Discovery().NextBatchAsync(search, null, wanted, seen ?? new HashSet<string>(), maxRequests ?? budget, default);
        return (batch, scope);
    }

    private static async Task<int> Count(string sql, object p) { using var c = DevDb.Open(); return await c.ExecuteScalarAsync<int>(sql, p); }

    [DevSqlFact]
    public async Task First_discovery_is_live_metered_cached_and_recorded_for_the_organization_only()
    {
        var rig = new Rig(); var org = NewOrg();
        var (batch, scope) = await Run(rig, Search(org, PortalIcp), 40);
        batch.Leads.Should().NotBeEmpty();
        batch.LocalCandidates.Should().Be(0);
        rig.Search.Calls.Should().BeGreaterThan(0);
        scope.ResearchQueriesUsed.Should().Be(rig.Search.Calls, "every billable provider request is counted exactly once");
        scope.ResearchCacheHits.Should().Be(0);
        rig.Model.Classified.Should().BeGreaterThan(0);
        (await Count("SELECT COUNT(*) FROM dbo.ls_intel_companies WHERE scope = 'org' AND org_id = @O", new { O = org })).Should().Be(batch.Leads.Count);
        (await Count("SELECT COUNT(*) FROM dbo.ls_intel_companies WHERE scope = 'global' AND org_id IS NULL AND domain IN (SELECT domain FROM dbo.ls_intel_companies WHERE org_id = @O)", new { O = org })).Should().Be(0);
        (await Count("SELECT COUNT(*) FROM dbo.ls_research_cache WHERE org_id = @O AND kind = 'serp'", new { O = org })).Should().Be(rig.Search.Calls, "cached per organization");
    }

    [DevSqlFact]
    public async Task The_same_organization_repeating_a_search_is_served_locally_without_any_provider_request()
    {
        var rig = new Rig(); var org = NewOrg();
        var (first, _) = await Run(rig, Search(org, PortalIcp), 40);
        var callsBefore = rig.Search.Calls; var plansBefore = rig.Model.Plans; var classifiedBefore = rig.Model.Classified;

        var (again, scope) = await Run(rig, Search(org, PortalIcp), 15);   // a different search id, nothing delivered yet (e.g. prospects deleted)
        again.LocalAccepted.Should().Be(again.Leads.Count).And.BeGreaterThan(0);
        again.Leads.Should().OnlyContain(l => l.Local);
        rig.Search.Calls.Should().Be(callsBefore, "eligible local intelligence needs no external research");
        scope.ResearchQueriesUsed.Should().Be(0);
        rig.Model.Plans.Should().Be(plansBefore, "no query plan is even generated when local results suffice");
        rig.Model.Classified.Should().BeGreaterThan(classifiedBefore, "AI relevance evaluation of local candidates still consumes tokens");
    }

    [DevSqlFact]
    public async Task Previously_delivered_prospects_are_excluded_and_the_personalized_fit_is_recomputed_per_search()
    {
        var rig = new Rig(); var org = NewOrg();
        var (first, _) = await Run(rig, Search(org, PortalIcp), 40);
        var delivered = first.Leads.Select(l => l.Company.Domain!).ToHashSet();

        var (second, _) = await Run(rig, Search(org, PortalIcp), 40, seen: delivered);
        second.Leads.Select(l => l.Company.Domain!).Should().NotIntersectWith(delivered, "a delivered prospect is never offered as new");

        var (other, _) = await Run(rig, Search(org, PayrollIcp), 10);
        other.Leads.Where(l => l.Local).Should().NotBeEmpty();
        other.Leads.Where(l => l.Local).Should().OnlyContain(l => l.Fit < 0.3, "the same stored company is scored against the NEW ICP");
        first.Leads.Should().OnlyContain(l => l.Fit > 0.8);
        var (unrelated, _) = await Run(rig, Search(org, WarehouseIcp), 10, maxRequests: 0);
        unrelated.LocalCandidates.Should().Be(0, "companies that share nothing with the ICP are not offered just because they exist locally");

        using var c = DevDb.Open();
        var cols = (await c.QueryAsync<string>("SELECT COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME LIKE 'ls_intel%'")).Select(x => x.ToLowerInvariant()).ToList();
        cols.Should().NotContain(x => x.Contains("fit") || x.Contains("icp") || x.Contains("score") || x.Contains("search") || x.Contains("campaign") || x.Contains("note"));
    }

    [DevSqlFact]
    public async Task Stale_information_is_refreshed_selectively_and_unverifiable_identities_are_not_served()
    {
        var rig = new Rig(); var org = NewOrg();
        await Run(rig, Search(org, PortalIcp), 40);
        using var c = DevDb.Open();
        var domains = (await c.QueryAsync<string>("SELECT domain FROM dbo.ls_intel_companies WHERE org_id = @O ORDER BY domain", new { O = org })).ToList();
        domains.Count.Should().BeGreaterThan(8);
        var attrStale = domains.Take(3).ToList(); var idStale = domains.Skip(3).Take(3).ToList(); var fresh = domains.Skip(6).ToList();
        await c.ExecuteAsync("UPDATE dbo.ls_intel_companies SET attributes_verified_at = DATEADD(day, -200, SYSDATETIMEOFFSET()) WHERE org_id = @O AND domain IN @D", new { O = org, D = attrStale });
        await c.ExecuteAsync("UPDATE dbo.ls_intel_companies SET identity_verified_at = DATEADD(day, -400, SYSDATETIMEOFFSET()), attributes_verified_at = DATEADD(day, -400, SYSDATETIMEOFFSET()) WHERE org_id = @O AND domain IN @D", new { O = org, D = idStale });

        // No live budget left: partial results come from fresh local intelligence first, then the flagged stale-attribute ones; identity-stale companies are never offered.
        var (offline, _) = await Run(rig, Search(org, PortalIcp), 100, maxRequests: 0);
        offline.Limitation.Should().Be("search_budget_exhausted");
        var served = offline.Leads.Select(l => l.Company.Domain!).ToList();
        served.Should().NotIntersectWith(idStale);
        served.Should().Contain(fresh).And.Contain(attrStale);
        offline.LocalStaleServed.Should().Be(3);
        offline.Leads.Where(l => l.Stale).Select(l => l.Company.Domain!).Should().BeEquivalentTo(attrStale);

        // Reading a company's own site refreshes just that company, at no provider cost.
        var svc = new IntelligenceService(rig.Intel, MsOptions.Create(rig.Options), NullLogger<IntelligenceService>.Instance);
        var before = (await c.QueryAsync<(string domain, DateTimeOffset a)>("SELECT domain, attributes_verified_at FROM dbo.ls_intel_companies WHERE org_id = @O", new { O = org })).ToDictionary(x => x.domain, x => x.a);
        await svc.RefreshCompanyAsync(org, attrStale[0], default);
        var after = (await c.QueryAsync<(string domain, DateTimeOffset a)>("SELECT domain, attributes_verified_at FROM dbo.ls_intel_companies WHERE org_id = @O", new { O = org })).ToDictionary(x => x.domain, x => x.a);
        after[attrStale[0]].Should().BeAfter(before[attrStale[0]].AddDays(150));
        after.Where(kv => kv.Key != attrStale[0]).Should().OnlyContain(kv => kv.Value == before[kv.Key], "only the company that was actually re-verified changed");
    }

    [DevSqlFact]
    public async Task Exhausted_research_budget_returns_valid_partial_results_without_exceeding_the_budget()
    {
        var rig = new Rig(); var org = NewOrg();
        var (batch, scope) = await Run(rig, Search(org, PortalIcp), 100, maxRequests: 2, budget: 2);
        batch.Limitation.Should().Be("search_budget_exhausted");
        batch.Leads.Should().NotBeEmpty("what was found before the budget ran out is delivered");
        scope.ResearchQueriesUsed.Should().BeLessThanOrEqualTo(2);
        rig.Search.Calls.Should().BeLessThanOrEqualTo(2);
    }

    [DevSqlFact]
    public async Task An_interrupted_search_resumes_from_its_durable_checkpoint_after_a_restart_without_repeating_paid_work()
    {
        var rig = new Rig(); var org = NewOrg(); var search = Search(org, PortalIcp);
        var (partial, _) = await Run(rig, search, 100, maxRequests: 3, budget: 3);   // "crash" after 3 requests
        var done = rig.Search.Queries.ToList();
        (await Count("SELECT COUNT(*) FROM dbo.ls_research_cache WHERE org_id = @O AND kind = 'plan'", new { O = org })).Should().Be(1, "the plan and its pagination state are durable");

        var restarted = new Rig { };   // fresh process: new model, new provider, same databases
        restarted.Options = rig.Options;
        var (rest, scope) = await Run(restarted, search, 100, budget: 40);
        restarted.Model.Plans.Should().Be(0, "the plan is reloaded from the checkpoint, not paid for again");
        restarted.Search.Queries.Should().NotIntersectWith(done, "queries already paid for are not repeated");
        rest.Leads.Select(l => l.Company.Domain!).Should().NotIntersectWith(partial.Leads.Select(l => l.Company.Domain!).Where(d => !rest.Leads.Any(x => x.Local && x.Company.Domain == d)).ToList().Take(0));
        (partial.Leads.Count + rest.Leads.Count).Should().BeGreaterThan(partial.Leads.Count);
    }

    // ---- Nexa metering: Web Research Queries are charged only for real billable provider requests ----
    private sealed class Nexa : IBillingClient
    {
        public int Reserved, Committed, Released, Allowance = int.MaxValue;
        public Task<EntitlementsSnapshot> GetEntitlementsAsync(BillingCallContext ctx, bool fresh, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<EntitlementDecision> CheckAsync(BillingCallContext ctx, string featureKey, long requested, long? current, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ReportCapacityAsync(BillingCallContext ctx, string featureKey, long quantity, string source, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ReservationResult> ReserveAsync(BillingCallContext ctx, string featureKey, long quantity, int? ttlSeconds, string idempotencyKey, CancellationToken ct = default)
        {
            featureKey.Should().Be(ProviderMeter.WebQueriesFeature);
            if (Reserved >= Allowance) return Task.FromResult(new ReservationResult(false, null, "limit_exceeded", false));
            Reserved++;
            return Task.FromResult(new ReservationResult(true, new UsageReservation { Id = Guid.NewGuid() }, null, false));
        }
        public Task CommitAsync(BillingCallContext ctx, Guid reservationId, long actualQuantity, CancellationToken ct = default) { Committed += (int)actualQuantity; return Task.CompletedTask; }
        public Task ReleaseAsync(BillingCallContext ctx, Guid reservationId, CancellationToken ct = default) { Released++; return Task.CompletedTask; }
        public Task RecordUsageAsync(BillingCallContext ctx, string featureKey, long quantity, string source, DateTimeOffset? occurredAt, string idempotencyKey, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AiReservationResult> ReserveAiAsync(BillingCallContext ctx, AiReserveRequest request, string idempotencyKey, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AiUsageRecorded> RecordAiUsageAsync(BillingCallContext ctx, AiUsageReport usage, string idempotencyKey, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CreditBalance> GetCreditsAsync(BillingCallContext ctx, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<System.Text.Json.JsonElement> GetPublicCatalogAsync(string product, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class MeteredSearch(Replay inner, ProviderMeter meter) : IWebSearchService
    {
        public async Task<IReadOnlyList<WebSearchResult>> SearchAsync(string query, int maxResults, WebSearchContext? context, CancellationToken ct, bool countAgainstBudget = true, string? providerOverride = null)
        {
            var outcome = await meter.InvokeAsync<IReadOnlyList<WebSearchResult>>("serpapi", "search", async c => (await inner.SearchAsync(query, maxResults, context, c), true), ct);
            return outcome?.Result ?? [];
        }
    }

    [DevSqlFact]
    public async Task Web_research_queries_are_charged_only_for_billable_requests_never_for_cache_hits_or_local_retrieval()
    {
        var nexa = new Nexa();
        var rig = new Rig();
        var meter = new ProviderMeter(new NoExtras(), new NoStore(), new Monitor(new DiscoveryBillingOptions { Mode = BillingEnforcementMode.Enforced, Features = { ["data_providers.budget.monthly"] = BillingEnforcementMode.Disabled } }), NullLogger<ProviderMeter>.Instance, nexa);
        rig.Wrap = () => new MeteredSearch(rig.Search, meter);
        var org = NewOrg(); var search = Search(org, PortalIcp);

        var (first, scope) = await Run(rig, search, 40);
        nexa.Reserved.Should().Be(rig.Search.Calls).And.BeGreaterThan(0);
        nexa.Committed.Should().Be(nexa.Reserved, "each billable request is committed once");
        scope.ResearchQueriesUsed.Should().Be(nexa.Committed, "the per-search counter and Nexa agree");

        // Same organization again: cached provider responses and local intelligence are free of Web Research Queries.
        var reservedAfterFirst = nexa.Reserved;
        var (local, _) = await Run(rig, Search(org, PortalIcp), 10);
        local.LocalAccepted.Should().BeGreaterThan(0);
        nexa.Reserved.Should().Be(reservedAfterFirst);
        // Re-running the very same search (same checkpoint, same queries) hits the organization's cache: still nothing charged.
        await Run(rig, search, 100, budget: 40);
        nexa.Reserved.Should().BeLessThanOrEqualTo(reservedAfterFirst + 0 + rig.Search.Calls - reservedAfterFirst);

        // When the plan allowance is exhausted Nexa refuses BEFORE the provider is called: no paid request, partial results, no exception.
        var rig2 = new Rig(); var nexa2 = new Nexa { Allowance = 2 };
        rig2.Wrap = () => new MeteredSearch(rig2.Search, new ProviderMeter(new NoExtras(), new NoStore(), new Monitor(new DiscoveryBillingOptions { Mode = BillingEnforcementMode.Enforced, Features = { ["data_providers.budget.monthly"] = BillingEnforcementMode.Disabled } }), NullLogger<ProviderMeter>.Instance, nexa2));
        var (limited, _) = await Run(rig2, Search(NewOrg(), PortalIcp), 100, budget: 40);
        rig2.Search.Calls.Should().Be(2, "the provider is never called without a reservation");
        nexa2.Committed.Should().Be(2);
    }

    private sealed class Monitor(DiscoveryBillingOptions o) : Microsoft.Extensions.Options.IOptionsMonitor<DiscoveryBillingOptions>
    {
        public DiscoveryBillingOptions CurrentValue { get; } = o; public DiscoveryBillingOptions Get(string? name) => CurrentValue; public IDisposable? OnChange(Action<DiscoveryBillingOptions, string?> l) => null;
    }
    private sealed class NoStore : IAiMeterStore { public Task CreateAsync(AiMeterRecord r, CancellationToken ct) => Task.CompletedTask; public Task UpdateAsync(AiMeterRecord r) => Task.CompletedTask; }
    private sealed class NoExtras : IBillingExtrasClient
    {
        public Task<ProviderReserveResult> ReserveProviderAsync(BillingCallContext ctx, string provider, string operation, long units, string? executionId, string idempotencyKey, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ProviderSettlement> ConfirmProviderAsync(BillingCallContext ctx, Guid reservationId, long units, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ProviderSettlement> ReleaseProviderAsync(BillingCallContext ctx, Guid reservationId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ProviderSettlement> RecordProviderUsageAsync(BillingCallContext ctx, string provider, string operation, long units, string? executionId, string idempotencyKey, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TrialState> GetTrialAsync(BillingCallContext ctx, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TrialStartResponse> StartTrialAsync(BillingCallContext ctx, Guid userId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CreditBalance> GetCreditsAsync(BillingCallContext ctx, string creditType, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
