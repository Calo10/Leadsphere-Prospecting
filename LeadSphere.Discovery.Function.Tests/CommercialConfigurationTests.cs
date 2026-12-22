using System.Text.Json;
using FluentAssertions;
using LeadSphere.Discovery.Function.Billing;
using LeadSphere.Discovery.Function.Models;
using LeadSphere.Discovery.Function.Repositories;
using LeadSphere.Discovery.Function.Research;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nexa.Billing.Client;
using Xunit;

namespace LeadSphere.Discovery.Function.Tests;

/// <summary>
/// The commercial resources are configured in Nexa Billing, never in the Function: each one is a separate feature with its own value, resolved at run time.
/// The preliminary targets (Starter 100/10/250, Professional 200/30/750, Business 300/75/2000) are used only as test inputs.
/// </summary>
public class CommercialConfigurationTests
{
    private sealed class Monitor<T>(T value) : IOptionsMonitor<T> { public T CurrentValue { get; } = value; public T Get(string? name) => CurrentValue; public IDisposable? OnChange(Action<T, string?> l) => null; }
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

    private sealed class Nexa(EntitlementsSnapshot? snapshot = null, long allowance = long.MaxValue) : IBillingClient
    {
        public readonly List<string> ReservedFeatures = [];
        public Task<EntitlementsSnapshot> GetEntitlementsAsync(BillingCallContext ctx, bool fresh, CancellationToken ct = default) => Task.FromResult(snapshot!);
        public Task<EntitlementDecision> CheckAsync(BillingCallContext ctx, string featureKey, long requested, long? current, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ReportCapacityAsync(BillingCallContext ctx, string featureKey, long quantity, string source, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ReservationResult> ReserveAsync(BillingCallContext ctx, string featureKey, long quantity, int? ttlSeconds, string idempotencyKey, CancellationToken ct = default)
        {
            lock (ReservedFeatures) { if (ReservedFeatures.Count >= allowance) return Task.FromResult(new ReservationResult(false, null, "limit_exceeded", false)); ReservedFeatures.Add(featureKey); }
            return Task.FromResult(new ReservationResult(true, new UsageReservation { Id = Guid.NewGuid() }, null, false));
        }
        public Task CommitAsync(BillingCallContext ctx, Guid reservationId, long actualQuantity, CancellationToken ct = default) => Task.CompletedTask;
        public Task ReleaseAsync(BillingCallContext ctx, Guid reservationId, CancellationToken ct = default) => Task.CompletedTask;
        public Task RecordUsageAsync(BillingCallContext ctx, string featureKey, long quantity, string source, DateTimeOffset? occurredAt, string idempotencyKey, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AiReservationResult> ReserveAiAsync(BillingCallContext ctx, AiReserveRequest request, string idempotencyKey, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AiUsageRecorded> RecordAiUsageAsync(BillingCallContext ctx, AiUsageReport usage, string idempotencyKey, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CreditBalance> GetCreditsAsync(BillingCallContext ctx, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<JsonElement> GetPublicCatalogAsync(string product, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class Companies : ICompanyRepository
    {
        public Task<bool> ExistsByDomainAsync(Guid orgId, string domain, CancellationToken ct) => Task.FromResult(false);
        public Task<Guid> InsertAsync(Guid orgId, Guid searchId, AiCompanyData company, AiExtractionResult extraction, CompanyEnrichmentData enrichment, CancellationToken ct) => Task.FromResult(Guid.NewGuid());
        public Task<long> CountAsync(Guid orgId, CancellationToken ct) => Task.FromResult(0L);
    }

    private static EntitlementsSnapshot Snapshot(decimal depth) => new()
    {
        Features = new Dictionary<string, FeatureEntitlement>(StringComparer.OrdinalIgnoreCase)
        {
            [DiscoveryLimits.SearchDepth] = new() { Key = DiscoveryLimits.SearchDepth, Type = FeatureTypes.Capacity, Enabled = true, Limit = depth },
            [DiscoveryLimits.Prospects] = new() { Key = DiscoveryLimits.Prospects, Type = FeatureTypes.Capacity, Enabled = true, Limit = 5000 },
        },
    };

    [Theory]
    [InlineData(100)]
    [InlineData(200)]
    [InlineData(300)]
    public async Task Maximum_search_depth_is_whatever_the_plan_entitlement_says(int depth)
    {
        var limits = new DiscoveryLimits(new Nexa(Snapshot(depth)), new Companies(), new Monitor<DiscoveryBillingOptions>(new() { Mode = BillingEnforcementMode.Enforced }), NullLogger<DiscoveryLimits>.Instance);
        using var _ = DiscoveryBillingScope.Begin(Guid.NewGuid(), Guid.NewGuid(), "run", null);
        (await limits.ApplyAsync(Guid.NewGuid(), default)).Should().BeNull();
        DiscoveryBillingScope.Current!.MaxCompanies.Should().Be(depth);
    }

    [Fact]
    public void The_per_search_research_guard_never_cuts_a_plans_depth_short()
    {
        // Guard = min(MaxQueriesPerSearch, depth x QueriesPerDepthCompany); the measured cost is 0.43-0.72 requests per company (hard ICPs ~1.86 are bounded by the monthly allowance instead).
        var o = new ResearchOptions();
        foreach (var depth in new[] { 100, 200, 300 })
            Math.Min(o.MaxQueriesPerSearch, (int)Math.Ceiling(depth * o.QueriesPerDepthCompany)).Should().BeGreaterThanOrEqualTo((int)Math.Ceiling(depth * 0.72), $"depth {depth}");
    }

    [Theory]
    [InlineData(250)]
    [InlineData(750)]
    [InlineData(2000)]
    public async Task Web_research_queries_stop_exactly_at_the_plan_allowance_and_the_provider_is_never_called_beyond_it(int allowance)
    {
        var nexa = new Nexa(allowance: allowance);
        var meter = new ProviderMeter(new NoExtras(), new NoStore(), new Monitor<DiscoveryBillingOptions>(new() { Mode = BillingEnforcementMode.Enforced, Features = { [ProviderMeter.BudgetFeature] = BillingEnforcementMode.Disabled } }), NullLogger<ProviderMeter>.Instance, nexa);
        var providerCalls = 0;
        for (var i = 0; i < allowance + 25; i++)
        {
            using var _ = DiscoveryBillingScope.Begin(Guid.NewGuid(), Guid.NewGuid(), "run", null);   // a fresh job each time: the allowance is per organization, not per job
            await meter.InvokeAsync<int>("serpapi", "search", ct => { providerCalls++; return Task.FromResult((1, true)); }, default);
        }
        providerCalls.Should().Be(allowance);
        nexa.ReservedFeatures.Should().OnlyContain(f => f == "research.web.queries.monthly");
    }

    [Fact]
    public void Every_commercial_resource_has_its_own_independent_feature_key_resolved_from_nexa()
    {
        var keys = new Dictionary<string, string>
        {
            ["Maximum company search depth"] = DiscoveryLimits.SearchDepth,                   // search.companies.max
            ["Prospect capacity"] = DiscoveryLimits.Prospects,                                // prospects.stored.max
            ["Web Research Queries"] = ProviderMeter.WebQueriesFeature,                       // research.web.queries.monthly
            ["Internal external-research budget"] = ProviderMeter.BudgetFeature,              // data_providers.budget.monthly
            ["AI Tokens"] = DiscoveryAiMeter.AiTokens,                                              // ai.tokens.monthly
        };
        keys.Values.Should().OnlyHaveUniqueItems();
        keys.Values.Should().BeEquivalentTo(["search.companies.max", "prospects.stored.max", "research.web.queries.monthly", "data_providers.budget.monthly", "ai.tokens.monthly"]);
    }
}
