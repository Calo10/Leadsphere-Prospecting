using System.Text.Json;
using Dapper;
using LeadSphere.Discovery.Function.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nexa.Billing.Client;

namespace LeadSphere.Discovery.Function.Billing;

public enum BillingEnforcementMode
{
    Disabled = 0,
    ObserveOnly = 1,
    Enforced = 2,
}

/// <summary>
/// Section "BillingEnforcement" (same keys as Leadsphere-Api; set both apps to the same mode). Default Disabled: no billing calls.
/// The mode comes from configuration only.
/// </summary>
public sealed class DiscoveryBillingOptions
{
    public const string SectionName = "BillingEnforcement";
    public BillingEnforcementMode Mode { get; set; } = BillingEnforcementMode.Disabled;
    /// <summary>Per-feature override (e.g. { "ai.tokens.monthly": "ObserveOnly" }).</summary>
    public Dictionary<string, BillingEnforcementMode> Features { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public BillingEnforcementMode ModeFor(string featureKey) =>
        Mode == BillingEnforcementMode.Disabled ? BillingEnforcementMode.Disabled : Features.TryGetValue(featureKey, out var m) ? m : Mode;
}

/// <summary>Section "BillingMetering": provider id and deployment → model map used for Nexa pricing (no prices here).</summary>
public sealed class DiscoveryMeteringOptions
{
    public const string SectionName = "BillingMetering";
    public string AiProvider { get; set; } = "azure-openai";
    /// <summary>Verified 2026-12-05: nexa-open-ai/leadsphere-discovery = gpt-5-mini (2025-08-07, GlobalStandard).</summary>
    public Dictionary<string, string> Deployments { get; set; } = new(StringComparer.OrdinalIgnoreCase) { ["leadsphere-discovery"] = "gpt-5-mini" };
    public int AiReservationTtlSeconds { get; set; } = 900;
    public double CharsPerTokenEstimate { get; set; } = 3.0;
}

/// <summary>
/// Trusted billing context of the discovery job being processed (organization from the job record, never from the message payload alone).
/// Flows with the async call chain so the provider gateways need no extra parameters.
/// </summary>
public sealed class DiscoveryBillingScope
{
    private static readonly AsyncLocal<DiscoveryBillingScope?> Ambient = new();
    public static DiscoveryBillingScope? Current => Ambient.Value;

    public Guid OrgId { get; }
    public Guid JobId { get; }
    public string Origin { get; }
    public string? AgentId { get; }
    /// <summary>Set after the first refusal: later calls of the same job fail immediately, without asking Nexa again.</summary>
    public BillingDenial? Denied { get; set; }

    /// <summary>Enforced search depth (companies analyzed by the whole logical search); null = no commercial limit.</summary>
    public int? MaxCompanies { get; set; }

    /// <summary>Companies already analyzed by this logical search (durable across redeliveries: loaded from the job row).</summary>
    public int AnalyzedCompanies { get; set; }

    /// <summary>Enforced stored-prospect capacity (checked atomically on every insert); null = no commercial limit.</summary>
    public long? ProspectLimit { get; set; }

    /// <summary>Extra web-search calls granted to this job on top of the technical per-search budget (candidate pages needed for the depth).</summary>
    public int ExtraWebSearchCalls { get; set; }

    // ── Research budget of this search (billable provider requests). Cache hits are free and never counted. ──
    private int _researchUsed;
    private int _researchGiven;
    private int _researchCacheHits;
    /// <summary>Max billable provider requests for this search; null = technical default only.</summary>
    public int? ResearchQueryBudget { get; set; }
    public int ResearchQueriesUsed => Volatile.Read(ref _researchUsed);
    /// <summary>Local intelligence served without provider requests: candidates read and companies the relevance evaluation accepted.</summary>
    public int LocalCandidates { get; set; }
    public int LocalAccepted { get; set; }
    public int ResearchCacheHits => Volatile.Read(ref _researchCacheHits);
    public bool ResearchBudgetExhausted { get; private set; }
    public int ResearchQueriesRemaining => ResearchQueryBudget is { } b ? Math.Max(0, b - ResearchQueriesUsed) : int.MaxValue;
    public void NoteResearchCacheHit() => Interlocked.Increment(ref _researchCacheHits);

    /// <summary>Takes one request of the search budget (atomic: concurrent stages cannot overshoot).</summary>
    public bool TryTakeResearchQuery()
    {
        var used = Interlocked.Increment(ref _researchUsed);
        if (ResearchQueryBudget is { } b && used > b)
        {
            Interlocked.Decrement(ref _researchUsed);
            ResearchBudgetExhausted = true;
            return false;
        }
        return true;
    }

    public void GiveBackResearchQuery() => Interlocked.Decrement(ref _researchUsed);

    /// <summary>True once an insert was refused because the stored-prospect capacity is full (reported as a billing restriction).</summary>
    public bool CapacityReached { get; private set; }

    public void MarkCapacityReached() => CapacityReached = true;

    /// <summary>True once the commercial search depth has been fully used.</summary>
    public bool DepthReached => MaxCompanies is { } max && AnalyzedCompanies >= max;

    /// <summary>Remaining depth for this job, combining the commercial limit with the technical maximum of the pipeline.</summary>
    public int RemainingDepth(int technicalMax) =>
        Math.Max(0, (MaxCompanies is { } max ? Math.Min(max, technicalMax) : technicalMax) - AnalyzedCompanies);

    private DiscoveryBillingScope(Guid orgId, Guid jobId, string origin, string? agentId)
    {
        OrgId = orgId;
        JobId = jobId;
        Origin = origin;
        AgentId = agentId;
    }

    public static IDisposable Begin(Guid orgId, Guid jobId, string origin, string? agentId)
    {
        var previous = Ambient.Value;
        Ambient.Value = new DiscoveryBillingScope(orgId, jobId, origin, agentId);
        return new Restore(previous);
    }

    private sealed class Restore(DiscoveryBillingScope? previous) : IDisposable
    {
        public void Dispose() => Ambient.Value = previous;
    }
}

/// <summary>Provider-reported usage. Input includes cached tokens; output includes reasoning tokens.</summary>
public sealed record ProviderUsage(long InputTokens, long OutputTokens, long CachedInputTokens, long? ReasoningTokens)
{
    /// <summary>Parses the OpenAI/Azure chat completions <c>usage</c> object; null when absent.</summary>
    public static ProviderUsage? Parse(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("usage", out var u) || u.ValueKind != JsonValueKind.Object) return null;
            static long N(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;
            long? reasoning = u.TryGetProperty("completion_tokens_details", out var cd) && cd.ValueKind == JsonValueKind.Object
                && cd.TryGetProperty("reasoning_tokens", out var rt) && rt.ValueKind == JsonValueKind.Number ? rt.GetInt64() : null;
            var cached = u.TryGetProperty("prompt_tokens_details", out var pd) && pd.ValueKind == JsonValueKind.Object ? N(pd, "cached_tokens") : 0;
            var input = N(u, "prompt_tokens");
            return new ProviderUsage(input, N(u, "completion_tokens"), Math.Min(cached, input), reasoning);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>Durable record in the shared LeadSphere table dbo.ls_billing_usage (created by Leadsphere-Api, whose reconciler retries it).</summary>
public sealed class AiMeterRecord
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public string Product { get; set; } = "leadsphere";
    public string Kind { get; set; } = "ai";
    public string FeatureKey { get; set; } = "ai.tokens.monthly";
    public string OperationKey { get; set; } = "";
    public string Operation { get; set; } = "";
    public string? AgentId { get; set; }
    public string Mode { get; set; } = "";
    public string Status { get; set; } = "";
    public Guid? ReservationId { get; set; }
    public long Quantity { get; set; }
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
    public string Deployment { get; set; } = "";
    public long EstimatedInputTokens { get; set; }
    public long EstimatedOutputTokens { get; set; }
    public long? InputTokens { get; set; }
    public long? OutputTokens { get; set; }
    public long? CachedInputTokens { get; set; }
    public long? ReasoningTokens { get; set; }
    public long? BillableTokens { get; set; }
    public decimal? EstimatedCost { get; set; }
    public string? ExternalId { get; set; }
    public string? CorrelationId { get; set; }
    public string? LastError { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public interface IAiMeterStore
{
    Task CreateAsync(AiMeterRecord r, CancellationToken ct);
    Task UpdateAsync(AiMeterRecord r);
}

public sealed class SqlAiMeterStore : IAiMeterStore
{
    private readonly ISqlConnectionFactory _db;
    public SqlAiMeterStore(ISqlConnectionFactory db) => _db = db;

    public async Task CreateAsync(AiMeterRecord r, CancellationToken ct)
    {
        r.CreatedAt = DateTimeOffset.UtcNow;
        await using var c = _db.CreateConnection();
        await c.ExecuteAsync(new CommandDefinition(@"
INSERT INTO dbo.ls_billing_usage (id, org_id, product, kind, feature_key, operation_key, operation, agent_id, mode, status, reservation_id, quantity,
    provider, model, deployment, estimated_input_tokens, estimated_output_tokens, external_id, correlation_id, attempts, created_at, updated_at)
VALUES (@Id, @OrgId, @Product, @Kind, @FeatureKey, @OperationKey, @Operation, @AgentId, @Mode, @Status, @ReservationId, @Quantity,
    @Provider, @Model, @Deployment, @EstimatedInputTokens, @EstimatedOutputTokens, @ExternalId, @CorrelationId, 0, @CreatedAt, @CreatedAt);", r, cancellationToken: ct));
    }

    public async Task UpdateAsync(AiMeterRecord r)
    {
        if (r.LastError is { Length: > 1000 }) r.LastError = r.LastError[..1000];
        await using var c = _db.CreateConnection();
        await c.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.ls_billing_usage SET status = @Status, reservation_id = @ReservationId, quantity = @Quantity, input_tokens = @InputTokens,
    output_tokens = @OutputTokens, cached_input_tokens = @CachedInputTokens, reasoning_tokens = @ReasoningTokens, billable_tokens = @BillableTokens,
    estimated_cost = @EstimatedCost, last_error = @LastError, attempts = @Attempts, next_attempt_at = @NextAttemptAt, updated_at = SYSDATETIMEOFFSET()
WHERE id = @Id;", r));
    }
}

/// <summary>
/// The only way discovery calls the model. Per provider invocation: reserve the upper bound in Nexa (shared org token pool, purchased credits,
/// internal cost budget; missing model pricing refuses the call) → call with the same output cap → record the provider-reported usage
/// (keyed: replay-safe). A failed confirmation stays pending_confirmation and is retried by the Leadsphere-Api reconciler (same table).
/// Disabled: pass-through. ObserveOnly: recorded locally only. A refusal throws <see cref="BillingDeniedException"/> and ends the job.
/// </summary>
public interface IDiscoveryAiMeter
{
    Task<(int Status, string Body)> InvokeAsync(string operation, string deployment, string systemPrompt, string userPrompt, int maxOutputTokens,
        Func<CancellationToken, Task<(int Status, string Body)>> send, CancellationToken ct);
}

public sealed class DiscoveryAiMeter : IDiscoveryAiMeter
{
    public const string AiTokens = "ai.tokens.monthly";
    private readonly IAiMeterStore _store;
    private readonly IBillingClient _billing;
    private readonly IOptionsMonitor<DiscoveryBillingOptions> _mode;
    private readonly IOptionsMonitor<DiscoveryMeteringOptions> _options;
    private readonly ILogger<DiscoveryAiMeter> _logger;

    public DiscoveryAiMeter(IAiMeterStore store, IBillingClient billing, IOptionsMonitor<DiscoveryBillingOptions> mode,
        IOptionsMonitor<DiscoveryMeteringOptions> options, ILogger<DiscoveryAiMeter> logger)
    {
        _store = store;
        _billing = billing;
        _mode = mode;
        _options = options;
        _logger = logger;
    }

    public async Task<(int Status, string Body)> InvokeAsync(string operation, string deployment, string systemPrompt, string userPrompt, int maxOutputTokens,
        Func<CancellationToken, Task<(int Status, string Body)>> send, CancellationToken ct)
    {
        var mode = _mode.CurrentValue.ModeFor(AiTokens);
        if (mode == BillingEnforcementMode.Disabled) return await send(ct);

        var scope = DiscoveryBillingScope.Current;
        if (scope is null || scope.OrgId == Guid.Empty)
        {
            if (mode == BillingEnforcementMode.Enforced)
                throw new InvalidOperationException("AI metering requires the trusted organization of the discovery job.");
            _logger.LogWarning("AI call {Operation} outside a discovery job scope was not metered (ObserveOnly).", operation);
            return await send(ct);
        }
        if (scope.Denied is { } denied && mode == BillingEnforcementMode.Enforced) throw new BillingDeniedException(denied);

        var opts = _options.CurrentValue;
        var model = opts.Deployments.TryGetValue(deployment, out var m) && !string.IsNullOrWhiteSpace(m) ? m : deployment;
        var ratio = opts.CharsPerTokenEstimate <= 0 ? 3.0 : opts.CharsPerTokenEstimate;
        var record = new AiMeterRecord
        {
            Id = Guid.NewGuid(), OrgId = scope.OrgId, Operation = $"leadsphere.discovery.{operation}", AgentId = scope.AgentId, Mode = mode.ToString(),
            Status = mode == BillingEnforcementMode.Enforced ? "reserving" : "invoking", Provider = opts.AiProvider, Model = model, Deployment = deployment,
            EstimatedInputTokens = Math.Max(1, (long)Math.Ceiling((systemPrompt.Length + userPrompt.Length) / ratio) + 32),
            EstimatedOutputTokens = Math.Max(1, maxOutputTokens), ExternalId = scope.JobId.ToString(), CorrelationId = $"discovery-job:{scope.JobId:N}",
        };
        // Each provider invocation is its own unit (a redelivered job really calls the model again).
        record.OperationKey = $"ai:{record.Id:N}";
        var call = new BillingCallContext(scope.OrgId, "leadsphere", record.CorrelationId);
        await _store.CreateAsync(record, ct);

        if (mode == BillingEnforcementMode.Enforced) await ReserveAsync(record, call, scope, ct);

        (int Status, string Body) response;
        try
        {
            response = await send(ct);
        }
        catch (Exception ex)
        {
            // Transport failure / timeout after sending: usage unknown — never estimated; kept for operators, reservation returned.
            record.LastError = $"uncertain:{ex.GetType().Name}";
            await ReleaseAsync(record, call);
            record.Status = "unresolved";
            await _store.UpdateAsync(record);
            throw;
        }

        var usage = ProviderUsage.Parse(response.Body);
        if (usage is null)
        {
            record.LastError = response.Status >= 400 ? $"provider_error:{response.Status}" : "provider_usage_missing";
            await ReleaseAsync(record, call);
            record.Status = response.Status >= 400 ? "released" : "unresolved";
            await _store.UpdateAsync(record);
            return response;
        }

        record.InputTokens = usage.InputTokens;
        record.OutputTokens = usage.OutputTokens;
        record.CachedInputTokens = usage.CachedInputTokens;
        record.ReasoningTokens = usage.ReasoningTokens; // informational: already inside OutputTokens
        if (mode != BillingEnforcementMode.Enforced)
        {
            record.Status = "observed";
            await _store.UpdateAsync(record);
            return response;
        }
        await ConfirmAsync(record, call);
        return response;
    }

    private async Task ReserveAsync(AiMeterRecord record, BillingCallContext call, DiscoveryBillingScope scope, CancellationToken ct)
    {
        string? reason;
        try
        {
            var result = await _billing.ReserveAiAsync(call, new AiReserveRequest(record.Provider, record.Model, record.Deployment,
                record.EstimatedInputTokens, record.EstimatedOutputTokens, record.Operation, record.AgentId, _options.CurrentValue.AiReservationTtlSeconds),
                $"ls:{record.Id:N}:reserve", ct);
            if (result.Success)
            {
                record.Status = "reserved";
                record.ReservationId = result.Reservation?.Id;
                await _store.UpdateAsync(record);
                return;
            }
            reason = result.Reason;
        }
        catch (BillingServiceException ex)
        {
            reason = ex.StatusCode == 403 ? ex.ErrorCode ?? "no_access" : null;
            if (reason is null)
            {
                record.Status = "blocked";
                record.LastError = $"billing_unavailable:{ex.StatusCode}:{ex.ErrorCode}";
                await _store.UpdateAsync(record);
                // Fail closed: no paid call without a reservation.
                throw new BillingDeniedException(Denial(call, BillingErrorCodes.ServiceUnavailable, ex.ErrorCode));
            }
        }

        record.Status = "blocked";
        record.LastError = reason;
        await _store.UpdateAsync(record);
        var code = reason switch
        {
            ReservationReasons.ModelPricingMissing => BillingErrorCodes.FeatureUnavailable,
            ReservationReasons.LimitExceeded or ReservationReasons.InsufficientBalance or ReservationReasons.AiBudgetExceeded => BillingErrorCodes.AiTokensExhausted,
            _ => BillingErrorCodes.FromDecision(reason ?? "no_access", FeatureTypes.Consumption, AiTokens),
        };
        var denial = Denial(call, code, reason);
        scope.Denied = denial;
        _logger.LogInformation("Discovery AI call refused by billing for org {OrgId}, job {JobId}: {Reason}", scope.OrgId, scope.JobId, reason);
        throw new BillingDeniedException(denial);
    }

    private async Task ConfirmAsync(AiMeterRecord r, BillingCallContext call)
    {
        var report = new AiUsageReport(r.ReservationId, r.Provider, r.Model, r.Deployment, r.InputTokens ?? 0, r.OutputTokens ?? 0,
            r.CachedInputTokens ?? 0, r.ReasoningTokens, r.Operation, r.AgentId, r.CreatedAt);
        try
        {
            AiUsageRecorded recorded;
            try
            {
                recorded = await _billing.RecordAiUsageAsync(call, report, $"ls:{r.Id:N}:usage", CancellationToken.None);
            }
            catch (BillingServiceException ex) when (ex.StatusCode == 409 && r.ReservationId is not null)
            {
                recorded = await _billing.RecordAiUsageAsync(call, report with { ReservationId = null }, $"ls:{r.Id:N}:usage-direct", CancellationToken.None);
            }
            r.BillableTokens = recorded.BillableTokens;
            r.EstimatedCost = recorded.EstimatedCost;
            r.Quantity = recorded.BillableTokens;
            r.Status = "confirmed";
            r.LastError = null;
        }
        catch (BillingServiceException ex)
        {
            // Same keys as Leadsphere-Api's AiSettlement: its reconciler confirms it later without double counting.
            r.Status = "pending_confirmation";
            r.Attempts++;
            r.LastError = $"confirm_failed:{ex.StatusCode}:{ex.ErrorCode}";
            r.NextAttemptAt = DateTimeOffset.UtcNow.AddSeconds(30);
            _logger.LogWarning("Discovery AI usage {RecordId} confirmation failed ({Status}); left for the reconciler.", r.Id, ex.StatusCode);
        }
        await _store.UpdateAsync(r);
    }

    private async Task ReleaseAsync(AiMeterRecord r, BillingCallContext call)
    {
        if (r.ReservationId is not { } id) return;
        try
        {
            await _billing.ReleaseAsync(call, id, CancellationToken.None);
        }
        catch (BillingServiceException ex) when (ex.StatusCode is not (404 or 409))
        {
            _logger.LogWarning("Release of reservation {ReservationId} failed ({Status}); Nexa expires it by TTL.", id, ex.StatusCode);
        }
    }

    private static BillingDenial Denial(BillingCallContext call, string code, string? reason) =>
        new(code, code == BillingErrorCodes.AiTokensExhausted
                ? "The organization's AI allowance for this period has been used."
                : "AI research is not available for this organization right now.",
            call.Product, AiTokens, null, null, null, null, BillingErrorCodes.IsUpgradeEligible(code), call.CorrelationId, reason);
}
