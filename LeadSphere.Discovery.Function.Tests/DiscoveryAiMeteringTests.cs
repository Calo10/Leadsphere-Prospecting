using System.Text.Json;
using FluentAssertions;
using LeadSphere.Discovery.Function.Billing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nexa.Billing.Client;
using Xunit;

namespace LeadSphere.Discovery.Function.Tests;

public class DiscoveryAiMeteringTests
{
    private const string Body = """{"choices":[{"message":{"content":"{}"}}],"usage":{"prompt_tokens":1200,"completion_tokens":900,"total_tokens":2100,"prompt_tokens_details":{"cached_tokens":200},"completion_tokens_details":{"reasoning_tokens":640}}}""";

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

    private sealed class Nexa : IBillingClient
    {
        public string? RefuseWith { get; set; }
        public Exception? UsageOutage { get; set; }
        public int Reserves, Releases;
        public List<AiUsageReport> Reports { get; } = new();
        public List<AiReserveRequest> ReserveRequests { get; } = new();

        public Task<AiReservationResult> ReserveAiAsync(BillingCallContext ctx, AiReserveRequest request, string idempotencyKey, CancellationToken ct = default)
        {
            Reserves++;
            ReserveRequests.Add(request);
            return Task.FromResult(RefuseWith is null
                ? new AiReservationResult(true, new UsageReservation { Id = Guid.NewGuid(), Status = "active" }, null, false, 1, 0)
                : new AiReservationResult(false, null, RefuseWith, false, 1, 0));
        }

        public Task<AiUsageRecorded> RecordAiUsageAsync(BillingCallContext ctx, AiUsageReport usage, string idempotencyKey, CancellationToken ct = default)
        {
            if (UsageOutage is not null) throw UsageOutage;
            Reports.Add(usage);
            return Task.FromResult(new AiUsageRecorded(Guid.NewGuid(), usage.InputTokens + usage.OutputTokens, 0.00185m));
        }

        public Task ReleaseAsync(BillingCallContext ctx, Guid reservationId, CancellationToken ct = default) { Releases++; return Task.CompletedTask; }
        public Task<EntitlementsSnapshot> GetEntitlementsAsync(BillingCallContext ctx, bool fresh, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<EntitlementDecision> CheckAsync(BillingCallContext ctx, string featureKey, long requested, long? current, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ReportCapacityAsync(BillingCallContext ctx, string featureKey, long quantity, string source, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ReservationResult> ReserveAsync(BillingCallContext ctx, string featureKey, long quantity, int? ttlSeconds, string idempotencyKey, CancellationToken ct = default) => throw new NotSupportedException();
        public Task CommitAsync(BillingCallContext ctx, Guid reservationId, long actualQuantity, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RecordUsageAsync(BillingCallContext ctx, string featureKey, long quantity, string source, DateTimeOffset? occurredAt, string idempotencyKey, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CreditBalance> GetCreditsAsync(BillingCallContext ctx, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<JsonElement> GetPublicCatalogAsync(string product, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private static (DiscoveryAiMeter Meter, Store Store, Nexa Nexa) Build(BillingEnforcementMode mode)
    {
        var store = new Store();
        var nexa = new Nexa();
        return (new DiscoveryAiMeter(store, nexa, new Monitor<DiscoveryBillingOptions>(new() { Mode = mode }),
            new Monitor<DiscoveryMeteringOptions>(new()), NullLogger<DiscoveryAiMeter>.Instance), store, nexa);
    }

    private static Task<(int, string)> Provider(int status = 200, string body = Body) => Task.FromResult((status, body));

    [Fact]
    public void Usage_is_parsed_with_cached_inside_input_and_reasoning_inside_output()
    {
        var u = ProviderUsage.Parse(Body)!;
        (u.InputTokens, u.OutputTokens, u.CachedInputTokens, u.ReasoningTokens).Should().Be((1200L, 900L, 200L, 640L));
        ProviderUsage.Parse("""{"error":{"code":"429"}}""").Should().BeNull();
    }

    [Fact]
    public async Task Disabled_is_a_pass_through()
    {
        var (meter, store, nexa) = Build(BillingEnforcementMode.Disabled);
        var r = await meter.InvokeAsync("extract", "leadsphere-discovery", "s", "u", 4000, _ => Provider(), default);
        r.Item1.Should().Be(200);
        store.Records.Should().BeEmpty();
        nexa.Reserves.Should().Be(0);
    }

    [Fact]
    public async Task Enforced_reserves_the_output_cap_and_confirms_provider_usage_for_gpt_5_mini()
    {
        var (meter, store, nexa) = Build(BillingEnforcementMode.Enforced);
        var org = Guid.NewGuid();
        var job = Guid.NewGuid();
        using (DiscoveryBillingScope.Begin(org, job, "run", null))
            await meter.InvokeAsync("ai_research", "leadsphere-discovery", "system", "user", 8000, _ => Provider(), default);

        var req = nexa.ReserveRequests.Single();
        (req.Model, req.Deployment, req.EstimatedOutputTokens).Should().Be(("gpt-5-mini", "leadsphere-discovery", 8000L));
        var report = nexa.Reports.Single();
        (report.InputTokens, report.OutputTokens, report.CachedInputTokens, report.ReasoningTokens).Should().Be((1200L, 900L, 200L, 640L));
        var rec = store.Records.Single();
        (rec.Status, rec.OrgId, rec.ExternalId, rec.Operation).Should().Be(("confirmed", org, job.ToString(), "leadsphere.discovery.ai_research"));
    }

    [Fact]
    public async Task Refusal_ends_the_job_and_later_calls_fail_without_asking_nexa_again()
    {
        var (meter, store, nexa) = Build(BillingEnforcementMode.Enforced);
        nexa.RefuseWith = ReservationReasons.LimitExceeded;
        var calls = 0;
        using (DiscoveryBillingScope.Begin(Guid.NewGuid(), Guid.NewGuid(), "run", null))
        {
            var first = () => meter.InvokeAsync("extract", "leadsphere-discovery", "s", "u", 4000, _ => { calls++; return Provider(); }, default);
            (await first.Should().ThrowAsync<BillingDeniedException>()).Which.Denial.Code.Should().Be(BillingErrorCodes.AiTokensExhausted);
            await first.Should().ThrowAsync<BillingDeniedException>();
        }
        calls.Should().Be(0);
        nexa.Reserves.Should().Be(1);
    }

    [Fact]
    public async Task Missing_pricing_refuses_the_call()
    {
        var (meter, _, nexa) = Build(BillingEnforcementMode.Enforced);
        nexa.RefuseWith = ReservationReasons.ModelPricingMissing;
        using var _ = DiscoveryBillingScope.Begin(Guid.NewGuid(), Guid.NewGuid(), "run", null);
        var act = () => meter.InvokeAsync("extract", "other-deployment", "s", "u", 10, _ => Provider(), default);
        (await act.Should().ThrowAsync<BillingDeniedException>()).Which.Denial.Code.Should().Be(BillingErrorCodes.FeatureUnavailable);
    }

    [Fact]
    public async Task Enforced_without_a_trusted_job_scope_fails_closed()
    {
        var (meter, _, _) = Build(BillingEnforcementMode.Enforced);
        var act = () => meter.InvokeAsync("extract", "leadsphere-discovery", "s", "u", 10, _ => Provider(), default);
        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task Provider_error_releases_and_confirmation_outage_is_left_for_the_reconciler()
    {
        var (meter, store, nexa) = Build(BillingEnforcementMode.Enforced);
        using var _ = DiscoveryBillingScope.Begin(Guid.NewGuid(), Guid.NewGuid(), "run", null);
        await meter.InvokeAsync("extract", "leadsphere-discovery", "s", "u", 10, _ => Provider(429, """{"error":{}}"""), default);
        store.Records.Last().Status.Should().Be("released");
        nexa.Releases.Should().Be(1);

        nexa.UsageOutage = new BillingServiceException("down", 503, "unavailable");
        await meter.InvokeAsync("extract", "leadsphere-discovery", "s", "u", 10, _ => Provider(), default);
        store.Records.Last().Status.Should().Be("pending_confirmation");
    }

    [Fact]
    public async Task Observe_only_records_locally_and_never_reserves()
    {
        var (meter, store, nexa) = Build(BillingEnforcementMode.ObserveOnly);
        using var _ = DiscoveryBillingScope.Begin(Guid.NewGuid(), Guid.NewGuid(), "run", null);
        await meter.InvokeAsync("extract", "leadsphere-discovery", "s", "u", 10, _ => Provider(), default);
        store.Records.Single().Status.Should().Be("observed");
        nexa.Reserves.Should().Be(0);
    }
}
