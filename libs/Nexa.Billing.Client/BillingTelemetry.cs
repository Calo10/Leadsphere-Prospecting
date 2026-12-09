using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Nexa.Billing.Client;

/// <summary>
/// Metrics and traces of the billing client. Labels are low-cardinality only: product, operation, feature key, outcome/code.
/// Organization ids, user data and candidate data are never used as labels.
/// </summary>
public static class BillingTelemetry
{
    public const string Name = "Nexa.Billing.Client";
    public static readonly ActivitySource Source = new(Name);
    private static readonly Meter Meter = new(Name);

    private static readonly Histogram<double> CallDuration = Meter.CreateHistogram<double>("nexa.billing.client.duration", "ms", "Latency of calls to Nexa Billing");
    private static readonly Counter<long> CallFailures = Meter.CreateCounter<long>("nexa.billing.client.failures", description: "Failed calls to Nexa Billing (after retries)");
    private static readonly Counter<long> Retries = Meter.CreateCounter<long>("nexa.billing.client.retries");
    private static readonly Counter<long> CacheHits = Meter.CreateCounter<long>("nexa.billing.cache.hits");
    private static readonly Counter<long> CacheMisses = Meter.CreateCounter<long>("nexa.billing.cache.misses");
    private static readonly Histogram<double> CacheAge = Meter.CreateHistogram<double>("nexa.billing.cache.age", "s", "Age of the entitlement snapshot served from cache");
    private static readonly Counter<long> Decisions = Meter.CreateCounter<long>("nexa.billing.enforcement.decisions", description: "Enforcement decisions (allowed / denied / observed / unavailable)");
    private static readonly Counter<long> ReservationFailures = Meter.CreateCounter<long>("nexa.billing.reservation.failures");
    private static readonly Counter<long> ConfirmationFailures = Meter.CreateCounter<long>("nexa.billing.confirmation.failures");
    private static readonly Counter<long> CapacityReports = Meter.CreateCounter<long>("nexa.billing.capacity.reports");
    private static readonly Counter<long> ReconciliationDiffs = Meter.CreateCounter<long>("nexa.billing.reconciliation.diffs");

    public static void Call(string product, string operation, double ms, string outcome) =>
        CallDuration.Record(ms, new("product", product), new("operation", operation), new("outcome", outcome));

    public static void Failure(string product, string operation, string kind) =>
        CallFailures.Add(1, new("product", product), new("operation", operation), new("kind", kind));

    public static void Retry(string product, string operation) => Retries.Add(1, new("product", product), new("operation", operation));

    public static void Cache(string product, bool hit, TimeSpan? age = null)
    {
        if (hit)
        {
            CacheHits.Add(1, new KeyValuePair<string, object?>("product", product));
            if (age is { } a) CacheAge.Record(a.TotalSeconds, new KeyValuePair<string, object?>("product", product));
        }
        else CacheMisses.Add(1, new KeyValuePair<string, object?>("product", product));
    }

    public static void Decision(string product, string featureKey, string outcome, string? code = null) =>
        Decisions.Add(1, new("product", product), new("feature", featureKey), new("outcome", outcome), new("code", code ?? "none"));

    public static void ReservationFailure(string product, string featureKey) =>
        ReservationFailures.Add(1, new("product", product), new("feature", featureKey));

    public static void ConfirmationFailure(string product, string featureKey, string stage) =>
        ConfirmationFailures.Add(1, new("product", product), new("feature", featureKey), new("stage", stage));

    public static void CapacityReport(string product, string featureKey, string outcome) =>
        CapacityReports.Add(1, new("product", product), new("feature", featureKey), new("outcome", outcome));

    public static void ReconciliationDiff(string product, string featureKey) =>
        ReconciliationDiffs.Add(1, new("product", product), new("feature", featureKey));
}
