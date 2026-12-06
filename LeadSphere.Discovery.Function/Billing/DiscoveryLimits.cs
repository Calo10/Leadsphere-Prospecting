using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nexa.Billing.Client;

namespace LeadSphere.Discovery.Function.Billing;

/// <summary>
/// Commercial limits of one logical search, resolved once per job from the organization's Nexa entitlements (never from the message):
/// <list type="bullet">
/// <item><c>search.companies.max</c>: companies ANALYZED by the whole logical search (all batches, retries and redeliveries together;
/// not a promise of qualified prospects).</item>
/// <item><c>prospects.stored.max</c>: the stored-prospect capacity, re-checked atomically on every insert.</item>
/// </list>
/// Disabled: configuration only. ObserveOnly: limits are logged as would-be restrictions, never applied. Enforced: applied before any
/// paid research; a missing value is never unlimited.
/// </summary>
public interface IDiscoveryLimits
{
    /// <summary>Resolves the limits into <see cref="DiscoveryBillingScope.Current"/>. Returns a denial (Enforced only) when the search cannot run.</summary>
    Task<BillingDenial?> ApplyAsync(Guid orgId, CancellationToken ct);
}

public sealed class DiscoveryLimits : IDiscoveryLimits
{
    public const string SearchDepth = "search.companies.max";
    public const string Prospects = "prospects.stored.max";

    private readonly IBillingClient _billing;
    private readonly LeadSphere.Discovery.Function.Repositories.ICompanyRepository _companies;
    private readonly IOptionsMonitor<DiscoveryBillingOptions> _mode;
    private readonly ILogger<DiscoveryLimits> _logger;

    public DiscoveryLimits(IBillingClient billing, LeadSphere.Discovery.Function.Repositories.ICompanyRepository companies,
        IOptionsMonitor<DiscoveryBillingOptions> mode, ILogger<DiscoveryLimits> logger)
    {
        _billing = billing;
        _companies = companies;
        _mode = mode;
        _logger = logger;
    }

    public async Task<BillingDenial?> ApplyAsync(Guid orgId, CancellationToken ct)
    {
        var scope = DiscoveryBillingScope.Current ?? throw new InvalidOperationException("Discovery limits need a billing scope.");
        var depthMode = _mode.CurrentValue.ModeFor(SearchDepth);
        var capacityMode = _mode.CurrentValue.ModeFor(Prospects);
        if (depthMode == BillingEnforcementMode.Disabled && capacityMode == BillingEnforcementMode.Disabled) return null;

        var call = new BillingCallContext(orgId, "leadsphere", $"discovery-{scope.JobId:N}");
        EntitlementsSnapshot snapshot;
        try
        {
            snapshot = await _billing.GetEntitlementsAsync(call, fresh: true, ct);
        }
        catch (BillingServiceException ex)
        {
            _logger.LogWarning(ex, "Nexa entitlements unavailable for discovery job {JobId}", scope.JobId);
            if (depthMode == BillingEnforcementMode.Enforced || capacityMode == BillingEnforcementMode.Enforced)
                return new BillingDenial(BillingErrorCodes.ServiceUnavailable, "Billing is temporarily unavailable; the search was not started.", "leadsphere",
                    SearchDepth, null, null, null, null, false, call.CorrelationId, ex.ErrorCode);
            return null;
        }

        var depth = snapshot.Get(SearchDepth);
        long? depthLimit = depth is null ? 0 : depth.Unlimited ? null : (long)Math.Floor(depth.Limit ?? 0m);
        var prospects = snapshot.Get(Prospects);
        long? prospectLimit = prospects is null ? 0 : prospects.Unlimited ? null : (long)Math.Floor(prospects.Limit ?? 0m);

        if (depthMode == BillingEnforcementMode.Enforced)
        {
            if (depthLimit is <= 0)
                return Denial(BillingErrorCodes.FeatureNotIncluded, "AI market searches are not included in the current plan.", SearchDepth, depthLimit);
            scope.MaxCompanies = depthLimit is null ? null : (int)Math.Min(int.MaxValue, depthLimit.Value);
        }
        else if (depthMode == BillingEnforcementMode.ObserveOnly)
            _logger.LogInformation("ObserveOnly: search depth for org {OrgId} would be {Depth}", orgId, depthLimit?.ToString() ?? "unlimited");

        if (capacityMode == BillingEnforcementMode.Enforced)
        {
            scope.ProspectLimit = prospectLimit;
            if (prospectLimit is { } limit)
            {
                // Authoritative count from the LeadSphere database (the Nexa capacity snapshot may lag).
                var used = await _companies.CountAsync(orgId, ct);
                // Nothing to store: refuse BEFORE any paid research (the search unit is released by the reconciler: no results).
                if (used >= limit)
                    return Denial(BillingErrorCodes.CapacityExceeded, "The stored-prospect capacity of the current plan is full.", Prospects, limit, used);
            }
        }
        else if (capacityMode == BillingEnforcementMode.ObserveOnly)
            _logger.LogInformation("ObserveOnly: prospect capacity for org {OrgId} would be {Limit}", orgId, prospectLimit?.ToString() ?? "unlimited");
        return null;
    }

    private static BillingDenial Denial(string code, string message, string feature, long? limit, long? used = null) =>
        new(code, message, "leadsphere", feature, used, limit, null, null, BillingErrorCodes.IsUpgradeEligible(code), null, null);
}
