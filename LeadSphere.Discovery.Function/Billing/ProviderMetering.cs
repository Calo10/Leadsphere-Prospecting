using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nexa.Billing.Client;

namespace LeadSphere.Discovery.Function.Billing;

/// <summary>
/// Meters paid external data providers (SerpApi, Google CSE) against the organization's internal provider budget in Nexa
/// (<c>data_providers.budget.monthly</c>, never shown to customers). Independent from AI tokens and from the customer's search units:
/// a retry never consumes another search, but every billed provider call is recorded so the real cost stays visible.
/// <list type="bullet">
/// <item>Disabled: the provider is called; nothing is recorded.</item>
/// <item>ObserveOnly: the provider is called; billed calls are recorded after the fact (never refused).</item>
/// <item>Enforced: one unit is reserved BEFORE the call (missing pricing or exhausted budget → no call), then confirmed with what the
/// provider billed (successful search = 1, failed / errored = 0). A confirmation that cannot reach Nexa is saved in
/// <c>ls_billing_usage</c> (kind <c>provider</c>) and retried by the Leadsphere-Api reconciler.</item>
/// </list>
/// The organization comes from the trusted <see cref="DiscoveryBillingScope"/> (discovery job or signal evaluation).
/// </summary>
public interface IProviderMeter
{
    /// <summary>
    /// Runs <paramref name="call"/> under metering. Returns <c>null</c> when the call was refused (no provider call happened).
    /// The call reports whether the provider billed it.
    /// </summary>
    Task<(T Result, bool Billed)?> InvokeAsync<T>(string provider, string operation, Func<CancellationToken, Task<(T Result, bool Billed)>> call, CancellationToken ct);
}

public sealed class ProviderMeter : IProviderMeter
{
    public const string BudgetFeature = "data_providers.budget.monthly";

    private readonly IBillingExtrasClient _billing;
    private readonly IBillingClient? _counts;
    private readonly IAiMeterStore _store;
    private readonly IOptionsMonitor<DiscoveryBillingOptions> _mode;
    private readonly ILogger<ProviderMeter> _logger;

    public ProviderMeter(IBillingExtrasClient billing, IAiMeterStore store, IOptionsMonitor<DiscoveryBillingOptions> mode, ILogger<ProviderMeter> logger, IBillingClient? counts = null)
    {
        _counts = counts;
        _billing = billing;
        _store = store;
        _mode = mode;
        _logger = logger;
    }

    /// <summary>Metered resource "Web Research Queries": one unit per BILLABLE SerpAPI request (cache hits never reach the meter).</summary>
    public const string WebQueriesFeature = "research.web.queries.monthly";

    public async Task<(T Result, bool Billed)?> InvokeAsync<T>(string provider, string operation, Func<CancellationToken, Task<(T Result, bool Billed)>> call,
        CancellationToken ct)
    {
        var scope = DiscoveryBillingScope.Current;
        var qMode = _counts is null || scope is null || !string.Equals(provider, "serpapi", StringComparison.OrdinalIgnoreCase)
            ? BillingEnforcementMode.Disabled : _mode.CurrentValue.ModeFor(WebQueriesFeature);
        if (qMode == BillingEnforcementMode.Disabled) return await InvokeCostAsync(provider, operation, call, ct);

        var ctx = new BillingCallContext(scope!.OrgId, "leadsphere", $"webq-{scope.JobId:N}");
        var key = $"ls:rq:{scope.JobId:N}:{Guid.NewGuid():N}";
        if (qMode == BillingEnforcementMode.ObserveOnly)
        {
            var observed = await InvokeCostAsync(provider, operation, call, ct);
            if (observed is { Billed: true })
            {
                try { await _counts!.RecordUsageAsync(ctx, WebQueriesFeature, 1, $"{scope.Origin}:{scope.JobId:N}", null, key, CancellationToken.None); }
                catch (Exception ex) when (ex is BillingServiceException or HttpRequestException or TaskCanceledException)
                { _logger.LogWarning(ex, "ObserveOnly web research usage for org {OrgId} could not be recorded", scope.OrgId); }
            }
            return observed;
        }

        // Enforced: the unit is reserved BEFORE the paid request; a refusal means no provider call and a partial result for the customer.
        if (scope.Denied is not null) return null;
        ReservationResult reservation;
        try { reservation = await _counts!.ReserveAsync(ctx, WebQueriesFeature, 1, 900, key, ct); }
        catch (BillingServiceException ex)
        {
            _logger.LogWarning(ex, "Web research reservation failed for org {OrgId}; provider not called", scope.OrgId);
            scope.Denied = Denial(BillingErrorCodes.ServiceUnavailable, "Billing is temporarily unavailable.", ex.ErrorCode, ctx);
            return null;
        }
        if (!reservation.Success || reservation.Reservation is null)
        {
            scope.Denied = Denial(BillingErrorCodes.UsageLimitExceeded, "The monthly web research allowance of the current plan is exhausted.", reservation.Reason, ctx);
            return null;
        }
        (T Result, bool Billed)? outcome = null;
        try { outcome = await InvokeCostAsync(provider, operation, call, ct); }
        finally
        {
            try
            {
                if (outcome is { Billed: true }) await _counts!.CommitAsync(ctx, reservation.Reservation.Id, 1, CancellationToken.None);
                else await _counts!.ReleaseAsync(ctx, reservation.Reservation.Id, CancellationToken.None);
            }
            catch (Exception ex) when (ex is BillingServiceException or HttpRequestException or TaskCanceledException)
            { _logger.LogWarning(ex, "Web research settlement for org {OrgId} deferred (reservation expires and is released by Nexa)", scope.OrgId); }
        }
        return outcome;
    }

    private async Task<(T Result, bool Billed)?> InvokeCostAsync<T>(string provider, string operation, Func<CancellationToken, Task<(T Result, bool Billed)>> call,
        CancellationToken ct)
    {
        var mode = _mode.CurrentValue.ModeFor(BudgetFeature);
        if (mode == BillingEnforcementMode.Disabled) return await call(ct);

        var scope = DiscoveryBillingScope.Current;
        if (scope is null)
        {
            if (mode == BillingEnforcementMode.Enforced)
            {
                _logger.LogError("Provider call {Provider}/{Operation} outside a trusted billing scope refused (Enforced)", provider, operation);
                return null;
            }
            _logger.LogWarning("ObserveOnly: provider call {Provider}/{Operation} has no billing scope; not attributed", provider, operation);
            return await call(ct);
        }

        var ctx = new BillingCallContext(scope.OrgId, "leadsphere", $"prov-{scope.JobId:N}");
        if (mode == BillingEnforcementMode.ObserveOnly)
        {
            var observed = await call(ct);
            if (observed.Billed)
            {
                try
                {
                    await _billing.RecordProviderUsageAsync(ctx, provider, operation, 1, $"{scope.Origin}:{scope.JobId:N}", $"ls:prov:{Guid.NewGuid():N}", CancellationToken.None);
                }
                catch (Exception ex) when (ex is BillingServiceException or HttpRequestException or TaskCanceledException)
                {
                    _logger.LogWarning(ex, "ObserveOnly provider usage for org {OrgId} could not be recorded", scope.OrgId);
                }
            }
            return observed;
        }

        if (scope.Denied is not null) return null;
        ProviderReserveResult reserved;
        try
        {
            reserved = await _billing.ReserveProviderAsync(ctx, provider, operation, 1, $"{scope.Origin}:{scope.JobId:N}", $"ls:prov:{Guid.NewGuid():N}", ct);
        }
        catch (BillingServiceException ex)
        {
            // Fail closed: no reservation, no paid call.
            _logger.LogWarning(ex, "Provider reservation failed for org {OrgId}; {Provider} not called", scope.OrgId, provider);
            scope.Denied = Denial(BillingErrorCodes.ServiceUnavailable, "Billing is temporarily unavailable.", ex.ErrorCode, ctx);
            return null;
        }
        if (!reserved.Success)
        {
            var code = reserved.Reason == "provider_pricing_missing" ? BillingErrorCodes.FeatureUnavailable : BillingErrorCodes.UsageLimitExceeded;
            _logger.LogWarning("Provider call {Provider}/{Operation} refused for org {OrgId}: {Reason}", provider, operation, scope.OrgId, reserved.Reason);
            scope.Denied = Denial(code, code == BillingErrorCodes.FeatureUnavailable
                ? "This data source is not available."
                : "The monthly data capacity of the current plan is exhausted.", reserved.Reason, ctx);
            return null;
        }

        var reservationId = reserved.Reservation!.ReservationId;
        (T Result, bool Billed) outcome;
        try
        {
            outcome = await call(ct);
        }
        catch
        {
            // SerpApi / CSE bill successful searches only: an exception means nothing was billed.
            await SettleAsync(ctx, scope, reservationId, provider, operation, 0);
            throw;
        }
        await SettleAsync(ctx, scope, reservationId, provider, operation, outcome.Billed ? 1 : 0);
        return outcome;
    }

    private async Task SettleAsync(BillingCallContext ctx, DiscoveryBillingScope scope, Guid reservationId, string provider, string operation, long units)
    {
        try
        {
            await _billing.ConfirmProviderAsync(ctx, reservationId, units, CancellationToken.None);
        }
        catch (Exception ex) when (ex is BillingServiceException or HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Provider confirmation for org {OrgId} deferred to the reconciler", scope.OrgId);
            try
            {
                await _store.CreateAsync(new AiMeterRecord
                {
                    Id = Guid.NewGuid(), OrgId = scope.OrgId, Kind = "provider", FeatureKey = BudgetFeature, OperationKey = $"{scope.Origin}:{scope.JobId:N}",
                    Operation = operation, Mode = "Enforced", Status = "pending_confirmation", ReservationId = reservationId, Quantity = units,
                    Provider = provider, Model = operation, Deployment = provider, CorrelationId = ctx.CorrelationId,
                }, CancellationToken.None);
            }
            catch (Exception storeEx)
            {
                _logger.LogError(storeEx, "Provider usage of org {OrgId} (reservation {ReservationId}, {Units} units) could not be persisted", scope.OrgId, reservationId, units);
            }
        }
    }

    private static BillingDenial Denial(string code, string message, string? reason, BillingCallContext ctx) =>
        new(code, message, "leadsphere", BudgetFeature, null, null, 1, null, BillingErrorCodes.IsUpgradeEligible(code), ctx.CorrelationId, reason);
}
