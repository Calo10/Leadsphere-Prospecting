using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nexa.Billing.Client;

/// <summary>Reservation of an external data provider call (internal cost; never shown to customers).</summary>
public sealed record ProviderReservation(Guid ReservationId, string Provider, string Operation, string Unit, long Units, decimal UnitCost, decimal Cost, bool Replayed);

public sealed record ProviderReserveResult(bool Success, ProviderReservation? Reservation, string? Reason);

public sealed record ProviderSettlement(Guid Id, string Status, long Units, decimal Cost, decimal CostOverBudget, bool Replayed);

public sealed record TrialInfo(Guid Id, string ProductKey, string PlanKey, string Status, DateTimeOffset StartedAt, DateTimeOffset EndsAt, DateTimeOffset? EndedAt);

public sealed record TrialState(bool Available, int? DurationDays, TrialInfo? Trial);

public sealed record TrialStartResponse(bool Started, TrialInfo Trial);

/// <summary>Credit types understood by Nexa Billing.</summary>
public static class CreditTypes
{
    public const string AiTokens = "ai_tokens";
    public const string MarketSearches = "market_searches";
    public const string OutboundEmails = "outbound_emails";
}

/// <summary>
/// Client 1.2 additions (separate interface so existing <see cref="IBillingClient"/> implementations keep compiling):
/// external provider metering, product trials and typed credit balances.
/// </summary>
public interface IBillingExtrasClient
{
    /// <summary>Reserves the internal provider budget for <paramref name="units"/> provider units BEFORE calling the provider.</summary>
    Task<ProviderReserveResult> ReserveProviderAsync(BillingCallContext ctx, string provider, string operation, long units, string? executionId,
        string idempotencyKey, CancellationToken ct = default);

    /// <summary>Confirms with the units the provider actually billed (0 = released). Idempotent.</summary>
    Task<ProviderSettlement> ConfirmProviderAsync(BillingCallContext ctx, Guid reservationId, long units, CancellationToken ct = default);

    Task<ProviderSettlement> ReleaseProviderAsync(BillingCallContext ctx, Guid reservationId, CancellationToken ct = default);

    /// <summary>Records provider usage that already happened without a reservation (ObserveOnly, an extra retry). Never refused.</summary>
    Task<ProviderSettlement> RecordProviderUsageAsync(BillingCallContext ctx, string provider, string operation, long units, string? executionId,
        string idempotencyKey, CancellationToken ct = default);

    Task<TrialState> GetTrialAsync(BillingCallContext ctx, CancellationToken ct = default);

    /// <summary>Starts the product trial (idempotent). Nexa verifies the user's e-mail and organization role.</summary>
    Task<TrialStartResponse> StartTrialAsync(BillingCallContext ctx, Guid userId, CancellationToken ct = default);

    Task<CreditBalance> GetCreditsAsync(BillingCallContext ctx, string creditType, CancellationToken ct = default);
}

public sealed partial class NexaBillingClientExtras
{
    internal sealed record ProviderReserveBody(string Provider, string Operation, long Units, string? ExecutionId, int? TtlSeconds);
    internal sealed record ProviderRecordBody(string Provider, string Operation, long Units, string? ExecutionId);
}
