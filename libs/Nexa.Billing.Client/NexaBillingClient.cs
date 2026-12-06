using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Nexa.Billing.Client;

/// <summary>HTTP implementation of <see cref="IBillingClient"/>. Register as a typed HttpClient (see <see cref="BillingClientServiceCollectionExtensions"/>).</summary>
public sealed class NexaBillingClient : IBillingClient, IBillingExtrasClient
{
    public const string ServiceKeyHeader = "X-Nexa-Service-Key";
    public const string CorrelationHeader = "X-Correlation-Id";
    public const string IdempotencyHeader = "Idempotency-Key";

    private readonly HttpClient _http;
    private readonly IOptionsMonitor<BillingClientOptions> _options;
    private readonly ILogger<NexaBillingClient> _logger;
    private readonly TimeProvider _clock;
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = (d, ct) => Task.Delay(d, ct);

    public NexaBillingClient(HttpClient http, IOptionsMonitor<BillingClientOptions> options, ILogger<NexaBillingClient> logger, TimeProvider? clock = null)
    {
        _http = http;
        _options = options;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    private static string Base(BillingCallContext ctx) =>
        $"v1/internal/billing/orgs/{ctx.OrganizationId:D}/products/{Uri.EscapeDataString(ctx.Product)}";

    private static string Key(string featureKey)
    {
        if (string.IsNullOrWhiteSpace(featureKey) || featureKey.Length > 150) throw new ArgumentException("Invalid feature key.");
        return Uri.EscapeDataString(featureKey.Trim());
    }

    public async Task<EntitlementsSnapshot> GetEntitlementsAsync(BillingCallContext ctx, bool fresh, CancellationToken ct = default)
    {
        using var doc = await SendJsonAsync(ctx, "entitlements", HttpMethod.Get, $"{Base(ctx)}/entitlements{(fresh ? "?fresh=true" : "")}", null, null, retriable: true, ct);
        return BillingJson.ParseEntitlements(doc!.RootElement, _clock.GetUtcNow());
    }

    public async Task<EntitlementDecision> CheckAsync(BillingCallContext ctx, string featureKey, long requested, long? current, CancellationToken ct = default)
    {
        if (requested < 0) throw new ArgumentOutOfRangeException(nameof(requested));
        var url = $"{Base(ctx)}/entitlements/{Key(featureKey)}/check?quantity={requested}" + (current is { } c ? $"&current={Math.Max(0, c)}" : "");
        using var doc = await SendJsonAsync(ctx, "check", HttpMethod.Get, url, null, null, retriable: true, ct);
        return doc!.RootElement.Deserialize<EntitlementDecision>(BillingJson.Options) ?? throw new BillingServiceException("Empty check response.");
    }

    public async Task ReportCapacityAsync(BillingCallContext ctx, string featureKey, long quantity, string source, CancellationToken ct = default)
    {
        // PUT of an absolute snapshot: safe to retry.
        using var _ = await SendJsonAsync(ctx, "capacity_report", HttpMethod.Put, $"{Base(ctx)}/capacity/{Key(featureKey)}",
            new { quantity = Math.Max(0, quantity), reportedAt = _clock.GetUtcNow(), source }, null, retriable: true, ct);
    }

    public async Task<ReservationResult> ReserveAsync(BillingCallContext ctx, string featureKey, long quantity, int? ttlSeconds, string idempotencyKey, CancellationToken ct = default)
    {
        RequireIdempotencyKey(idempotencyKey);
        try
        {
            // Keyed: Nexa replays the same reservation for the same key, so retrying cannot double-reserve.
            using var doc = await SendJsonAsync(ctx, "reserve", HttpMethod.Post, $"{Base(ctx)}/usage/reservations",
                new { featureKey, quantity, ttlSeconds }, idempotencyKey, retriable: true, ct);
            var root = doc!.RootElement;
            var reservation = root.GetProperty("reservation").Deserialize<UsageReservation>(BillingJson.Options);
            var replayed = root.TryGetProperty("replayed", out var r) && r.ValueKind == JsonValueKind.True;
            return new ReservationResult(true, reservation, null, replayed);
        }
        catch (BillingServiceException ex) when (ex.StatusCode == 402)
        {
            BillingTelemetry.ReservationFailure(ctx.Product, featureKey);
            return new ReservationResult(false, null, ex.ErrorCode ?? "limit_exceeded", false);
        }
    }

    public async Task CommitAsync(BillingCallContext ctx, Guid reservationId, long actualQuantity, CancellationToken ct = default)
    {
        // Not keyed by Nexa-Api: never retried automatically. An unconfirmed reservation expires (TTL) and is reconciled on the Nexa side.
        using var _ = await SendJsonAsync(ctx, "commit", HttpMethod.Post, $"{Base(ctx)}/usage/reservations/{reservationId:D}/commit",
            new { actualQuantity }, null, retriable: false, ct);
    }

    public async Task ReleaseAsync(BillingCallContext ctx, Guid reservationId, CancellationToken ct = default)
    {
        using var _ = await SendJsonAsync(ctx, "release", HttpMethod.Post, $"{Base(ctx)}/usage/reservations/{reservationId:D}/release",
            new { }, null, retriable: false, ct);
    }

    public async Task RecordUsageAsync(BillingCallContext ctx, string featureKey, long quantity, string source, DateTimeOffset? occurredAt, string idempotencyKey, CancellationToken ct = default)
    {
        RequireIdempotencyKey(idempotencyKey);
        using var _ = await SendJsonAsync(ctx, "usage_event", HttpMethod.Post, $"{Base(ctx)}/usage/events",
            new { featureKey, quantity, source, occurredAt }, idempotencyKey, retriable: true, ct);
    }

    public async Task<AiReservationResult> ReserveAiAsync(BillingCallContext ctx, AiReserveRequest request, string idempotencyKey, CancellationToken ct = default)
    {
        RequireIdempotencyKey(idempotencyKey);
        try
        {
            // Keyed: a retry with the same key replays the same reservation.
            using var doc = await SendJsonAsync(ctx, "ai_reserve", HttpMethod.Post, $"{Base(ctx)}/ai/reserve", request, idempotencyKey, retriable: true, ct);
            var body = doc!.RootElement.Deserialize<AiReserveResponse>(BillingJson.Options)!;
            return new AiReservationResult(true, body.Reservation, null, body.Replayed, body.BillableTokens, body.EstimatedCost);
        }
        catch (BillingServiceException ex) when (ex.StatusCode is 402 or 422 || (ex.StatusCode == 403 && ex.ErrorCode == ReservationReasons.FeatureNotIncluded))
        {
            BillingTelemetry.ReservationFailure(ctx.Product, "ai.tokens.monthly");
            return new AiReservationResult(false, null, ex.ErrorCode ?? ReservationReasons.LimitExceeded, false, 0, 0m);
        }
    }

    public async Task<AiUsageRecorded> RecordAiUsageAsync(BillingCallContext ctx, AiUsageReport usage, string idempotencyKey, CancellationToken ct = default)
    {
        RequireIdempotencyKey(idempotencyKey);
        if (usage.InputTokens < 0 || usage.OutputTokens < 0 || usage.CachedInputTokens < 0 || usage.CachedInputTokens > usage.InputTokens)
            throw new ArgumentException("Token counts must be non-negative and cached input tokens cannot exceed input tokens.");
        // Keyed by Nexa-Api (ai_usage_events.idempotency_key and the reservation commit are both replay-safe): safe to retry.
        using var doc = await SendJsonAsync(ctx, "ai_usage", HttpMethod.Post, $"{Base(ctx)}/ai/usage", usage, idempotencyKey, retriable: true, ct);
        var body = doc!.RootElement.Deserialize<AiUsageResponse>(BillingJson.Options)!;
        return new AiUsageRecorded(body.EventId, body.BillableTokens, body.EstimatedCost);
    }

    public async Task<CreditBalance> GetCreditsAsync(BillingCallContext ctx, CancellationToken ct = default)
    {
        using var doc = await SendJsonAsync(ctx, "credits", HttpMethod.Get, $"{Base(ctx)}/credits", null, null, retriable: true, ct);
        return doc!.RootElement.Deserialize<CreditBalance>(BillingJson.Options)!;
    }

    // ------------------------------------------------------------------ 1.2: providers, trials, typed credits
    public async Task<ProviderReserveResult> ReserveProviderAsync(BillingCallContext ctx, string provider, string operation, long units, string? executionId,
        string idempotencyKey, CancellationToken ct = default)
    {
        RequireIdempotencyKey(idempotencyKey);
        try
        {
            using var doc = await SendJsonAsync(ctx, "provider_reserve", HttpMethod.Post, $"{Base(ctx)}/providers/reserve",
                new NexaBillingClientExtras.ProviderReserveBody(provider, operation, units, executionId, null), idempotencyKey, retriable: true, ct);
            return new ProviderReserveResult(true, doc!.RootElement.Deserialize<ProviderReservation>(BillingJson.Options), null);
        }
        catch (BillingServiceException ex) when (ex.StatusCode is 402 or 403)
        {
            BillingTelemetry.ReservationFailure(ctx.Product, "data_providers.budget.monthly");
            return new ProviderReserveResult(false, null, ex.ErrorCode ?? "provider_budget_exceeded");
        }
    }

    public async Task<ProviderSettlement> ConfirmProviderAsync(BillingCallContext ctx, Guid reservationId, long units, CancellationToken ct = default)
    {
        using var doc = await SendJsonAsync(ctx, "provider_confirm", HttpMethod.Post, $"{Base(ctx)}/providers/reservations/{reservationId}/confirm",
            new { units }, null, retriable: true, ct);
        return doc!.RootElement.Deserialize<ProviderSettlement>(BillingJson.Options)!;
    }

    public async Task<ProviderSettlement> ReleaseProviderAsync(BillingCallContext ctx, Guid reservationId, CancellationToken ct = default)
    {
        using var doc = await SendJsonAsync(ctx, "provider_release", HttpMethod.Post, $"{Base(ctx)}/providers/reservations/{reservationId}/release",
            new { }, null, retriable: true, ct);
        return doc!.RootElement.Deserialize<ProviderSettlement>(BillingJson.Options)!;
    }

    public async Task<ProviderSettlement> RecordProviderUsageAsync(BillingCallContext ctx, string provider, string operation, long units, string? executionId,
        string idempotencyKey, CancellationToken ct = default)
    {
        RequireIdempotencyKey(idempotencyKey);
        using var doc = await SendJsonAsync(ctx, "provider_usage", HttpMethod.Post, $"{Base(ctx)}/providers/usage",
            new NexaBillingClientExtras.ProviderRecordBody(provider, operation, units, executionId), idempotencyKey, retriable: true, ct);
        return doc!.RootElement.Deserialize<ProviderSettlement>(BillingJson.Options)!;
    }

    public async Task<TrialState> GetTrialAsync(BillingCallContext ctx, CancellationToken ct = default)
    {
        using var doc = await SendJsonAsync(ctx, "trial_get", HttpMethod.Get, $"{Base(ctx)}/trial", null, null, retriable: true, ct);
        return doc!.RootElement.Deserialize<TrialState>(BillingJson.Options)!;
    }

    public async Task<TrialStartResponse> StartTrialAsync(BillingCallContext ctx, Guid userId, CancellationToken ct = default)
    {
        // Idempotent server side (one trial per organization): safe to retry.
        using var doc = await SendJsonAsync(ctx, "trial_start", HttpMethod.Post, $"{Base(ctx)}/trial", new { userId }, null, retriable: true, ct);
        return doc!.RootElement.Deserialize<TrialStartResponse>(BillingJson.Options)!;
    }

    public async Task<CreditBalance> GetCreditsAsync(BillingCallContext ctx, string creditType, CancellationToken ct = default)
    {
        using var doc = await SendJsonAsync(ctx, "credits", HttpMethod.Get, $"{Base(ctx)}/credits?type={Uri.EscapeDataString(creditType)}", null, null, retriable: true, ct);
        return doc!.RootElement.Deserialize<CreditBalance>(BillingJson.Options)!;
    }

    public async Task<JsonElement> GetPublicCatalogAsync(string product, CancellationToken ct = default)
    {
        var ctx = new BillingCallContext(Guid.Empty, product, Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N"));
        using var doc = await SendJsonAsync(ctx, "catalog", HttpMethod.Get, $"v1/billing/products/{Uri.EscapeDataString(product)}", null, null, retriable: true, ct);
        return doc!.RootElement.Clone();
    }

    private static void RequireIdempotencyKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 200)
            throw new ArgumentException("A stable idempotency key (1-200 chars) is required for this billing mutation.");
    }

    private async Task<JsonDocument?> SendJsonAsync(BillingCallContext ctx, string operation, HttpMethod method, string url, object? body,
        string? idempotencyKey, bool retriable, CancellationToken ct)
    {
        var options = _options.CurrentValue;
        if (!options.IsConfigured) throw new BillingServiceException("Nexa Billing client is not configured.", errorCode: "not_configured");

        var attempts = retriable ? 1 + Math.Clamp(options.MaxRetries, 0, 5) : 1;
        using var activity = BillingTelemetry.Source.StartActivity($"billing.{operation}", ActivityKind.Client);
        activity?.SetTag("nexa.product", ctx.Product);
        activity?.SetTag("nexa.correlation_id", ctx.CorrelationId);

        for (var attempt = 1; ; attempt++)
        {
            var sw = Stopwatch.StartNew();
            using var request = new HttpRequestMessage(method, url);
            request.Headers.TryAddWithoutValidation(ServiceKeyHeader, options.ServiceKey);
            request.Headers.TryAddWithoutValidation(CorrelationHeader, ctx.CorrelationId);
            if (idempotencyKey is not null) request.Headers.TryAddWithoutValidation(IdempotencyHeader, idempotencyKey);
            if (body is not null) request.Content = JsonContent.Create(body, options: BillingJson.Options);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.TimeoutSeconds, 1, 60)));
            BillingServiceException failure;
            try
            {
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token);
                if (response.IsSuccessStatusCode)
                {
                    BillingTelemetry.Call(ctx.Product, operation, sw.Elapsed.TotalMilliseconds, "ok");
                    if (response.StatusCode == HttpStatusCode.NoContent) return null;
                    var stream = await response.Content.ReadAsStreamAsync(ct);
                    return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                }
                failure = await ToFailureAsync(response, ct);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                failure = new BillingServiceException("Nexa Billing did not answer in time.", errorCode: "timeout");
            }
            catch (HttpRequestException ex)
            {
                failure = new BillingServiceException("Nexa Billing is unreachable.", errorCode: "unreachable", inner: ex);
            }

            BillingTelemetry.Call(ctx.Product, operation, sw.Elapsed.TotalMilliseconds, failure.StatusCode?.ToString() ?? failure.ErrorCode ?? "error");
            if (attempt >= attempts || !failure.IsTransient || failure.StatusCode == 402)
            {
                BillingTelemetry.Failure(ctx.Product, operation, failure.StatusCode?.ToString() ?? failure.ErrorCode ?? "error");
                // Never log the service key, request bodies or response bodies (they may contain customer data).
                _logger.LogWarning("Nexa Billing {Operation} failed for product {Product}: {Status} {Code} (correlation {CorrelationId})",
                    operation, ctx.Product, failure.StatusCode, failure.ErrorCode, ctx.CorrelationId);
                throw failure;
            }
            BillingTelemetry.Retry(ctx.Product, operation);
            var delay = TimeSpan.FromMilliseconds(150 * Math.Pow(2, attempt - 1) + Random.Shared.Next(0, 100));
            await Delay(delay, ct);
        }
    }

    private static async Task<BillingServiceException> ToFailureAsync(HttpResponseMessage response, CancellationToken ct)
    {
        string? code = null;
        string message = $"Nexa Billing returned {(int)response.StatusCode}.";
        try
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            if (!string.IsNullOrWhiteSpace(text))
            {
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
                {
                    if (err.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String) code = c.GetString();
                    if (err.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String) message = m.GetString() ?? message;
                }
            }
        }
        catch (JsonException) { /* non-JSON error body */ }
        return new BillingServiceException(message, (int)response.StatusCode, code);
    }
}
