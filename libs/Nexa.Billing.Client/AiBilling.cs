using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nexa.Billing.Client;

/// <summary>AI call about to be made. Estimated tokens are an upper bound used only to reserve allowance and budget.</summary>
public sealed record AiReserveRequest(
    string Provider,
    string Model,
    string? Deployment,
    long EstimatedInputTokens,
    long EstimatedOutputTokens,
    string Operation,
    string? AgentId = null,
    int? TtlSeconds = null);

public sealed record AiReservationResult(
    bool Success,
    UsageReservation? Reservation,
    string? Reason,
    bool Replayed,
    long BillableTokens,
    decimal EstimatedCost);

/// <summary>
/// Provider-reported usage of one model invocation. <see cref="InputTokens"/> is the provider's prompt token count (it already includes
/// <see cref="CachedInputTokens"/>; Nexa never counts cached tokens twice). <see cref="ReasoningTokens"/> is informational: providers report it
/// as part of <see cref="OutputTokens"/>, and Nexa does not add it again.
/// </summary>
public sealed record AiUsageReport(
    Guid? ReservationId,
    string Provider,
    string Model,
    string? Deployment,
    long InputTokens,
    long OutputTokens,
    long CachedInputTokens,
    long? ReasoningTokens,
    string Operation,
    string? AgentId = null,
    DateTimeOffset? OccurredAt = null,
    JsonElement? RawUsage = null);

public sealed record AiUsageRecorded(Guid? EventId, long BillableTokens, decimal EstimatedCost);

public sealed class CreditBalance
{
    public string CreditType { get; init; } = "";
    public decimal Remaining { get; init; }
    public decimal Reserved { get; init; }
    public decimal Available { get; init; }
    public DateTimeOffset? NextExpiry { get; init; }
    /// <summary>1.2: purchased grants (own organization only), consumed earliest expiry first.</summary>
    public IReadOnlyList<CreditGrantInfo> Grants { get; init; } = Array.Empty<CreditGrantInfo>();
}

public sealed class CreditGrantInfo
{
    public Guid Id { get; init; }
    public string CreditType { get; init; } = "";
    public string? Source { get; init; }
    public decimal OriginalAmount { get; init; }
    public decimal RemainingAmount { get; init; }
    public decimal ReservedAmount { get; init; }
    public string Status { get; init; } = "";
    public DateTimeOffset GrantedAt { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
}

internal sealed class AiReserveResponse
{
    public UsageReservation? Reservation { get; init; }
    public bool Replayed { get; init; }
    public long BillableTokens { get; init; }
    public decimal EstimatedCost { get; init; }
}

internal sealed class AiUsageResponse
{
    public Guid? EventId { get; init; }
    public long BillableTokens { get; init; }
    public decimal EstimatedCost { get; init; }
}

/// <summary>Reasons Nexa returns when an AI or consumption reservation is refused.</summary>
public static class ReservationReasons
{
    public const string LimitExceeded = "limit_exceeded";
    public const string InsufficientBalance = "insufficient_balance";
    public const string AiBudgetExceeded = "ai_budget_exceeded";
    public const string ModelPricingMissing = "model_pricing_missing";
    public const string FeatureNotIncluded = "feature_not_included";
}
