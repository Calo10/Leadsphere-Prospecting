using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nexa.Billing.Client;

namespace LeadSphere.Discovery.Function.Billing;

/// <summary>
/// Signal-monitoring frequency (Phase 6.2): the minimum number of days between two paid evaluations of the same monitor, from the Nexa
/// entitlement <c>signals.interval_days.min</c> (Starter / Professional / Business / trial = 7 = weekly; Enterprise configurable, e.g. 1).
/// Applies to EVERY evaluation path (timer, queue, manual renewal), so nothing can trigger provider calls more often than the plan allows.
/// <list type="bullet">
/// <item>Disabled: no interval (legacy cadence: <c>SignalEvaluation:StaleAfterHours</c>).</item>
/// <item>ObserveOnly: the interval is logged, never applied.</item>
/// <item>Enforced: the entitlement value; missing, invalid or Nexa unavailable → weekly (fail safe, never more often).</item>
/// </list>
/// </summary>
public interface IMonitoringPolicy
{
    /// <summary>Minimum time between paid evaluations of a monitor of this organization, or <c>null</c> when not restricted.</summary>
    Task<TimeSpan?> MinIntervalAsync(Guid orgId, CancellationToken ct);
}

public sealed class MonitoringPolicy : IMonitoringPolicy
{
    public const string Feature = "signals.interval_days.min";
    public static readonly TimeSpan Weekly = TimeSpan.FromDays(7);

    private readonly IBillingClient _billing;
    private readonly IOptionsMonitor<DiscoveryBillingOptions> _mode;
    private readonly ILogger<MonitoringPolicy> _logger;
    private readonly Dictionary<Guid, TimeSpan?> _cache = new();

    public MonitoringPolicy(IBillingClient billing, IOptionsMonitor<DiscoveryBillingOptions> mode, ILogger<MonitoringPolicy> logger)
    {
        _billing = billing;
        _mode = mode;
        _logger = logger;
    }

    public async Task<TimeSpan?> MinIntervalAsync(Guid orgId, CancellationToken ct)
    {
        var mode = _mode.CurrentValue.ModeFor(Feature);
        if (mode == BillingEnforcementMode.Disabled) return null;
        if (_cache.TryGetValue(orgId, out var cached)) return cached; // one lookup per organization per evaluation run (scoped service)

        TimeSpan? interval;
        try
        {
            var snapshot = await _billing.GetEntitlementsAsync(new BillingCallContext(orgId, "leadsphere", $"signals-{orgId:N}"), fresh: false, ct);
            interval = Resolve(snapshot.Get(Feature));
        }
        catch (BillingServiceException ex)
        {
            _logger.LogWarning(ex, "Monitoring frequency of org {OrgId} unavailable; weekly applied", orgId);
            interval = Weekly;
        }

        if (mode == BillingEnforcementMode.ObserveOnly)
        {
            _logger.LogInformation("ObserveOnly: monitoring interval for org {OrgId} would be {Interval}", orgId, interval?.ToString() ?? "unrestricted");
            interval = null;
        }
        _cache[orgId] = interval;
        return interval;
    }

    /// <summary>Entitlement → interval. Unlimited = unrestricted (Enterprise only by explicit configuration); missing / ≤ 0 → weekly.</summary>
    public static TimeSpan? Resolve(FeatureEntitlement? value)
    {
        if (value is null) return Weekly;
        if (value.Unlimited) return null;
        var days = value.Limit ?? 0m;
        return days <= 0 ? Weekly : TimeSpan.FromDays((double)days);
    }

    /// <summary>
    /// True when a paid evaluation may run now. The first evaluation (baseline) always may. A tolerance of 12 h absorbs the twice-daily
    /// timer so a weekly monitor runs once per 7-day window (at most 5 times in a 31-day month), never twice in one window.
    /// </summary>
    public static bool IsDue(DateTimeOffset? lastEvaluation, TimeSpan? interval, DateTimeOffset now)
    {
        if (interval is null || lastEvaluation is null) return true;
        var tolerance = TimeSpan.FromHours(Math.Min(12, interval.Value.TotalHours / 2));
        return now - lastEvaluation.Value >= interval.Value - tolerance;
    }
}
