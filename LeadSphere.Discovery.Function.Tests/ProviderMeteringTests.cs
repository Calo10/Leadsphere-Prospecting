using System.Text.Json;
using FluentAssertions;
using LeadSphere.Discovery.Function.Billing;
using LeadSphere.Discovery.Function.Models;
using LeadSphere.Discovery.Function.Options;
using LeadSphere.Discovery.Function.Repositories;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nexa.Billing.Client;
using Xunit;

namespace LeadSphere.Discovery.Function.Tests;

/// <summary>Phase 6.1: external provider metering, search depth, prospect capacity and reasoning-effort configuration.</summary>
public class ProviderMeteringTests
{
    private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue { get; } = value;
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class Store : IAiMeterStore
    {
        public List<AiMeterRecord> Records { get; } = new();
        public Task CreateAsync(AiMeterRecord r, CancellationToken ct) { Records.Add(r); return Task.CompletedTask; }
        public Task UpdateAsync(AiMeterRecord r) => Task.CompletedTask;
    }

    private sealed class Extras : IBillingExtrasClient
    {
        public string? RefuseWith { get; set; }
        public bool ConfirmOutage { get; set; }
        public int Reserves, Records;
        public List<long> Confirmed { get; } = new();

        public Task<ProviderReserveResult> ReserveProviderAsync(BillingCallContext ctx, string provider, string operation, long units, string? executionId,
            string idempotencyKey, CancellationToken ct = default)
        {
            Reserves++;
            return Task.FromResult(RefuseWith is null
                ? new ProviderReserveResult(true, new ProviderReservation(Guid.NewGuid(), provider, operation, "search", units, 0.015m, 0.015m, false), null)
                : new ProviderReserveResult(false, null, RefuseWith));
        }

        public Task<ProviderSettlement> ConfirmProviderAsync(BillingCallContext ctx, Guid reservationId, long units, CancellationToken ct = default)
        {
            if (ConfirmOutage) throw new BillingServiceException("down", 503);
            Confirmed.Add(units);
            return Task.FromResult(new ProviderSettlement(reservationId, units == 0 ? "released" : "confirmed", units, units * 0.015m, 0, false));
        }

        public Task<ProviderSettlement> ReleaseProviderAsync(BillingCallContext ctx, Guid reservationId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<ProviderSettlement> RecordProviderUsageAsync(BillingCallContext ctx, string provider, string operation, long units, string? executionId,
            string idempotencyKey, CancellationToken ct = default)
        {
            Records++;
            return Task.FromResult(new ProviderSettlement(Guid.NewGuid(), "recorded", units, 0.015m, 0, false));
        }

        public Task<TrialState> GetTrialAsync(BillingCallContext ctx, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TrialStartResponse> StartTrialAsync(BillingCallContext ctx, Guid userId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CreditBalance> GetCreditsAsync(BillingCallContext ctx, string creditType, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private static (ProviderMeter Meter, Extras Nexa, Store Store) Build(BillingEnforcementMode mode)
    {
        var nexa = new Extras();
        var store = new Store();
        return (new ProviderMeter(nexa, store, new Monitor<DiscoveryBillingOptions>(new() { Mode = mode }), NullLogger<ProviderMeter>.Instance), nexa, store);
    }

    private static Func<CancellationToken, Task<(string Result, bool Billed)>> Call(Action onCall, bool billed = true) =>
        _ => { onCall(); return Task.FromResult(("ok", billed)); };

    [Fact]
    public async Task Disabled_calls_the_provider_without_billing()
    {
        var (meter, nexa, _) = Build(BillingEnforcementMode.Disabled);
        var calls = 0;
        (await meter.InvokeAsync("serpapi", "google_search", Call(() => calls++), CancellationToken.None)).Should().NotBeNull();
        calls.Should().Be(1);
        (nexa.Reserves + nexa.Records).Should().Be(0);
    }

    [Fact]
    public async Task ObserveOnly_records_billed_calls_and_never_refuses()
    {
        var (meter, nexa, _) = Build(BillingEnforcementMode.ObserveOnly);
        nexa.RefuseWith = "provider_budget_exceeded";
        using var _ = DiscoveryBillingScope.Begin(Guid.NewGuid(), Guid.NewGuid(), "run", null);
        var calls = 0;
        (await meter.InvokeAsync("serpapi", "google_search", Call(() => calls++), CancellationToken.None)).Should().NotBeNull();
        (await meter.InvokeAsync("serpapi", "google_search", Call(() => calls++, billed: false), CancellationToken.None)).Should().NotBeNull();
        calls.Should().Be(2);
        nexa.Records.Should().Be(1, "only billed searches are recorded");
        nexa.Reserves.Should().Be(0);
    }

    [Theory]
    [InlineData("provider_pricing_missing", BillingErrorCodes.FeatureUnavailable)]
    [InlineData("provider_budget_exceeded", BillingErrorCodes.UsageLimitExceeded)]
    public async Task Enforced_refusal_never_calls_the_provider(string reason, string code)
    {
        var (meter, nexa, _) = Build(BillingEnforcementMode.Enforced);
        nexa.RefuseWith = reason;
        using var _ = DiscoveryBillingScope.Begin(Guid.NewGuid(), Guid.NewGuid(), "run", null);
        var calls = 0;
        (await meter.InvokeAsync("bing", "web_search", Call(() => calls++), CancellationToken.None)).Should().BeNull();
        calls.Should().Be(0);
        DiscoveryBillingScope.Current!.Denied!.Code.Should().Be(code);
        // Later calls of the same job fail fast without asking Nexa again.
        (await meter.InvokeAsync("bing", "web_search", Call(() => calls++), CancellationToken.None)).Should().BeNull();
        nexa.Reserves.Should().Be(1);
    }

    [Fact]
    public async Task Enforced_without_a_trusted_scope_is_refused()
    {
        var (meter, _, _) = Build(BillingEnforcementMode.Enforced);
        var calls = 0;
        (await meter.InvokeAsync("serpapi", "google_search", Call(() => calls++), CancellationToken.None)).Should().BeNull();
        calls.Should().Be(0);
    }

    [Fact]
    public async Task Enforced_confirms_what_the_provider_billed()
    {
        var (meter, nexa, _) = Build(BillingEnforcementMode.Enforced);
        using var _ = DiscoveryBillingScope.Begin(Guid.NewGuid(), Guid.NewGuid(), "run", null);
        await meter.InvokeAsync("serpapi", "google_search", Call(() => { }), CancellationToken.None);
        await meter.InvokeAsync("serpapi", "google_search", Call(() => { }, billed: false), CancellationToken.None);
        var failing = () => meter.InvokeAsync<string>("serpapi", "google_search", _ => throw new HttpRequestException("timeout"), CancellationToken.None);
        await failing.Should().ThrowAsync<HttpRequestException>();
        nexa.Confirmed.Should().Equal(1, 0, 0);
    }

    [Fact]
    public async Task Confirmation_outage_is_persisted_for_the_reconciler()
    {
        var (meter, nexa, store) = Build(BillingEnforcementMode.Enforced);
        nexa.ConfirmOutage = true;
        using var _ = DiscoveryBillingScope.Begin(Guid.NewGuid(), Guid.NewGuid(), "signal", null);
        await meter.InvokeAsync("serpapi", "google_search", Call(() => { }), CancellationToken.None);
        store.Records.Should().ContainSingle(r => r.Kind == "provider" && r.Status == "pending_confirmation" && r.Quantity == 1 && r.ReservationId != null);
    }

    [Fact]
    public void Remaining_depth_combines_plan_depth_technical_cap_and_prior_deliveries()
    {
        using var _ = DiscoveryBillingScope.Begin(Guid.NewGuid(), Guid.NewGuid(), "run", null);
        var scope = DiscoveryBillingScope.Current!;
        scope.RemainingDepth(500).Should().Be(500, "no commercial limit outside Enforced");
        scope.MaxCompanies = 100;
        scope.AnalyzedCompanies = 70; // e.g. analyzed before a Service Bus redelivery
        scope.RemainingDepth(500).Should().Be(30);
        scope.RemainingDepth(20).Should().Be(0);
        scope.AnalyzedCompanies = 100;
        scope.DepthReached.Should().BeTrue();
    }

    [Theory]
    [InlineData("low", "low")]
    [InlineData("MINIMAL", "minimal")]
    [InlineData("turbo", null)]
    [InlineData("", null)]
    public void Reasoning_effort_is_configurable_per_operation_and_validated(string configured, string? expected)
    {
        var o = new OpenAiOptions();
        o.ReasoningEffort["ai_research"] = configured;
        o.ReasoningEffortFor("ai_research").Should().Be(expected);
        o.ReasoningEffortFor("extract").Should().BeNull("unset operations keep the deployment default");
        o.ReasoningEffort["*"] = "medium";
        o.ReasoningEffortFor("extract").Should().Be("medium");
    }

    // ---------------------------------------------------------------- limits
    private sealed class Entitlements(EntitlementsSnapshot snapshot) : IBillingClient
    {
        public Task<EntitlementsSnapshot> GetEntitlementsAsync(BillingCallContext ctx, bool fresh, CancellationToken ct = default) => Task.FromResult(snapshot);
        public Task<EntitlementDecision> CheckAsync(BillingCallContext ctx, string featureKey, long requested, long? current, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ReportCapacityAsync(BillingCallContext ctx, string featureKey, long quantity, string source, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ReservationResult> ReserveAsync(BillingCallContext ctx, string featureKey, long quantity, int? ttlSeconds, string idempotencyKey, CancellationToken ct = default) => throw new NotSupportedException();
        public Task CommitAsync(BillingCallContext ctx, Guid reservationId, long actualQuantity, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ReleaseAsync(BillingCallContext ctx, Guid reservationId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RecordUsageAsync(BillingCallContext ctx, string featureKey, long quantity, string source, DateTimeOffset? occurredAt, string idempotencyKey, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AiReservationResult> ReserveAiAsync(BillingCallContext ctx, AiReserveRequest request, string idempotencyKey, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AiUsageRecorded> RecordAiUsageAsync(BillingCallContext ctx, AiUsageReport usage, string idempotencyKey, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CreditBalance> GetCreditsAsync(BillingCallContext ctx, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<JsonElement> GetPublicCatalogAsync(string product, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class Companies(long stored) : ICompanyRepository
    {
        public Task<bool> ExistsByDomainAsync(Guid orgId, string domain, CancellationToken cancellationToken) => Task.FromResult(false);
        public Task<Guid> InsertAsync(Guid orgId, Guid searchId, AiCompanyData company, AiExtractionResult extraction, CompanyEnrichmentData enrichment,
            CancellationToken cancellationToken) => Task.FromResult(Guid.NewGuid());
        public Task<long> CountAsync(Guid orgId, CancellationToken cancellationToken) => Task.FromResult(stored);
    }

    private static EntitlementsSnapshot Snapshot(decimal? depth, decimal? prospects) => new()
    {
        Features = new Dictionary<string, FeatureEntitlement>(StringComparer.OrdinalIgnoreCase)
        {
            ["search.companies.max"] = new() { Key = "search.companies.max", Type = FeatureTypes.Capacity, Enabled = depth is not null, Limit = depth },
            ["prospects.stored.max"] = new() { Key = "prospects.stored.max", Type = FeatureTypes.Capacity, Enabled = true, Limit = prospects },
        },
    };

    private static async Task<(BillingDenial? Denial, DiscoveryBillingScope Scope)> Apply(BillingEnforcementMode mode, decimal? depth, decimal? prospects, long stored)
    {
        var limits = new DiscoveryLimits(new Entitlements(Snapshot(depth, prospects)), new Companies(stored),
            new Monitor<DiscoveryBillingOptions>(new() { Mode = mode }), NullLogger<DiscoveryLimits>.Instance);
        using var _ = DiscoveryBillingScope.Begin(Guid.NewGuid(), Guid.NewGuid(), "run", null);
        var scope = DiscoveryBillingScope.Current!;
        return (await limits.ApplyAsync(Guid.NewGuid(), CancellationToken.None), scope);
    }

    [Fact]
    public async Task Enforced_applies_the_plan_depth_and_capacity()
    {
        var (denial, scope) = await Apply(BillingEnforcementMode.Enforced, 150, 2500, 10);
        denial.Should().BeNull();
        scope.MaxCompanies.Should().Be(150);
        scope.ProspectLimit.Should().Be(2500);
    }

    [Fact]
    public async Task Enforced_refuses_before_any_paid_work_when_capacity_is_full()
    {
        var (denial, _) = await Apply(BillingEnforcementMode.Enforced, 100, 250, 250);
        denial!.Code.Should().Be(BillingErrorCodes.CapacityExceeded);
    }

    [Fact]
    public async Task Enforced_missing_depth_is_never_unlimited()
    {
        var (denial, _) = await Apply(BillingEnforcementMode.Enforced, null, 250, 0);
        denial!.Code.Should().Be(BillingErrorCodes.FeatureNotIncluded);
    }

    [Fact]
    public async Task ObserveOnly_never_applies_limits()
    {
        var (denial, scope) = await Apply(BillingEnforcementMode.ObserveOnly, 100, 250, 250);
        denial.Should().BeNull();
        scope.MaxCompanies.Should().BeNull();
        scope.ProspectLimit.Should().BeNull();
    }
}
