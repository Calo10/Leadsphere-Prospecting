using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nexa.Billing.Client;

public static class FeatureTypes
{
    public const string Boolean = "boolean";
    public const string Capacity = "capacity";
    public const string Consumption = "consumption";
}

public static class AccessLevels
{
    public const string None = "none";
    public const string Restricted = "restricted";
    public const string Full = "full";
}

/// <summary>Effective entitlements of one organization for one product, as resolved by Nexa Billing (plan, add-ons, overrides, negotiated terms).</summary>
public sealed class EntitlementsSnapshot
{
    public Guid OrganizationId { get; init; }
    public string Product { get; init; } = "";
    public string? SubscriptionStatus { get; init; }
    public PlanInfo? Plan { get; init; }
    public AccessInfo Access { get; init; } = new();
    public PeriodInfo? CurrentPeriod { get; init; }
    /// <summary>Keyed by short feature key (product prefix removed), case-insensitive.</summary>
    public IReadOnlyDictionary<string, FeatureEntitlement> Features { get; init; } = new Dictionary<string, FeatureEntitlement>(StringComparer.OrdinalIgnoreCase);
    public DateTimeOffset ResolvedAt { get; init; }
    /// <summary>When this client fetched it (for staleness metrics).</summary>
    public DateTimeOffset FetchedAt { get; init; }

    public FeatureEntitlement? Get(string featureKey) => Features.TryGetValue(featureKey, out var f) ? f : null;
}

public sealed class PlanInfo
{
    public string? Key { get; init; }
    public string? Name { get; init; }
    public string? Interval { get; init; }
}

public sealed class AccessInfo
{
    public string Level { get; init; } = AccessLevels.None;
    public string Reason { get; init; } = "unknown";
    public DateTimeOffset? GraceEndsAt { get; init; }
    public bool IsFull => Level == AccessLevels.Full;
    public bool IsRestricted => Level == AccessLevels.Restricted;
}

public sealed class PeriodInfo
{
    public DateTimeOffset Start { get; init; }
    public DateTimeOffset End { get; init; }
}

public sealed class FeatureEntitlement
{
    public string Key { get; init; } = "";
    public string Type { get; init; } = FeatureTypes.Boolean;
    public bool Enabled { get; init; }
    public decimal? Limit { get; init; }
    public bool Unlimited { get; init; }
    public decimal? Used { get; init; }
    public decimal? Reserved { get; init; }
    public decimal? Remaining { get; init; }
    public string? Unit { get; init; }
    public string? ResetPeriod { get; init; }
    public string? Rollout { get; init; }
    public string? Source { get; init; }
    /// <summary>False for internal features that must never be shown to customers. Missing (older Nexa-Api) = treated as not visible.</summary>
    public bool CustomerVisible { get; init; }
}

/// <summary>Authoritative decision of Nexa Billing for one request (always a fresh read on the Nexa side).</summary>
public sealed class EntitlementDecision
{
    public bool Allowed { get; init; }
    public string Reason { get; init; } = "";
    public string FeatureKey { get; init; } = "";
    public decimal? Limit { get; init; }
    public long Current { get; init; }
    public long Requested { get; init; }
    public decimal? Remaining { get; init; }
}

public sealed class UsageReservation
{
    public Guid Id { get; init; }
    [JsonPropertyName("feature")] public string FeatureKey { get; init; } = "";
    public decimal Quantity { get; init; }
    public string Status { get; init; } = "";
    public DateTimeOffset? ExpiresAt { get; init; }
}

internal static class BillingJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static EntitlementsSnapshot ParseEntitlements(JsonElement root, DateTimeOffset fetchedAt)
    {
        var features = new Dictionary<string, FeatureEntitlement>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("features", out var fs) && fs.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in fs.EnumerateObject())
            {
                var f = p.Value;
                features[p.Name] = new FeatureEntitlement
                {
                    Key = p.Name,
                    Type = Str(f, "type") ?? FeatureTypes.Boolean,
                    Enabled = Bool(f, "enabled"),
                    Limit = Dec(f, "limit"),
                    Unlimited = Bool(f, "unlimited"),
                    Used = Dec(f, "used"),
                    Reserved = Dec(f, "reserved"),
                    Remaining = Dec(f, "remaining"),
                    Unit = Str(f, "unit"),
                    ResetPeriod = Str(f, "resetPeriod"),
                    Rollout = Str(f, "rollout"),
                    Source = Str(f, "source"),
                    CustomerVisible = Bool(f, "customerVisible"),
                };
            }
        }
        PlanInfo? plan = root.TryGetProperty("plan", out var pl) && pl.ValueKind == JsonValueKind.Object
            ? new PlanInfo { Key = Str(pl, "key"), Name = Str(pl, "name"), Interval = Str(pl, "interval") }
            : null;
        var access = root.TryGetProperty("access", out var ac) && ac.ValueKind == JsonValueKind.Object
            ? new AccessInfo { Level = Str(ac, "level") ?? AccessLevels.None, Reason = Str(ac, "reason") ?? "unknown", GraceEndsAt = Date(ac, "graceEndsAt") }
            : new AccessInfo();
        PeriodInfo? period = root.TryGetProperty("currentPeriod", out var cp) && cp.ValueKind == JsonValueKind.Object
            ? new PeriodInfo { Start = Date(cp, "start") ?? default, End = Date(cp, "end") ?? default }
            : null;
        return new EntitlementsSnapshot
        {
            OrganizationId = root.TryGetProperty("organizationId", out var o) && o.TryGetGuid(out var g) ? g : Guid.Empty,
            Product = Str(root, "product") ?? "",
            SubscriptionStatus = Str(root, "subscriptionStatus"),
            Plan = plan,
            Access = access,
            CurrentPeriod = period,
            Features = features,
            ResolvedAt = Date(root, "resolvedAt") ?? fetchedAt,
            FetchedAt = fetchedAt,
        };
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool Bool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static decimal? Dec(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d) ? d : null;

    private static DateTimeOffset? Date(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.TryGetDateTimeOffset(out var d) ? d : null;
}
