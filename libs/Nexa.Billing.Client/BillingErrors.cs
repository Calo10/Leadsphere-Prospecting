namespace Nexa.Billing.Client;

/// <summary>Standard billing error codes shared by every Nexa product (customer-facing contract).</summary>
public static class BillingErrorCodes
{
    public const string SubscriptionRequired = "BILLING_SUBSCRIPTION_REQUIRED";
    public const string SubscriptionInactive = "BILLING_SUBSCRIPTION_INACTIVE";
    public const string SubscriptionSuspended = "BILLING_SUBSCRIPTION_SUSPENDED";
    public const string FeatureNotIncluded = "BILLING_FEATURE_NOT_INCLUDED";
    public const string FeatureUnavailable = "BILLING_FEATURE_UNAVAILABLE";
    public const string CapacityExceeded = "BILLING_CAPACITY_EXCEEDED";
    public const string UsageLimitExceeded = "BILLING_USAGE_LIMIT_EXCEEDED";
    public const string AiTokensExhausted = "BILLING_AI_TOKENS_EXHAUSTED";
    public const string ServiceUnavailable = "BILLING_SERVICE_UNAVAILABLE";

    /// <summary>
    /// Maps a Nexa Billing decision reason (+ the access reason for "no_access") to the standard code.
    /// Unknown reasons map to <see cref="FeatureUnavailable"/> (fail closed, never "allowed").
    /// </summary>
    public static string FromDecision(string reason, string featureType, string featureKey, string? accessReason = null) => reason switch
    {
        "no_access" => accessReason is null or "no_subscription" ? SubscriptionRequired : SubscriptionInactive,
        "access_suspended" => SubscriptionSuspended,
        "access_restricted" => SubscriptionInactive,
        "feature_not_included" => FeatureNotIncluded,
        "feature_disabled" or "unknown_feature" => FeatureUnavailable,
        "limit_exceeded" when featureType == FeatureTypes.Capacity => CapacityExceeded,
        "limit_exceeded" or "insufficient_balance" or "ai_budget_exceeded" when featureKey.StartsWith("ai.tokens", StringComparison.OrdinalIgnoreCase) => AiTokensExhausted,
        "limit_exceeded" or "insufficient_balance" or "ai_budget_exceeded" or "provider_budget_exceeded" => UsageLimitExceeded,
        "provider_pricing_missing" => FeatureUnavailable,
        _ => FeatureUnavailable,
    };

    /// <summary>True when buying a higher plan or add-on could lift the denial (not for suspensions or outages).</summary>
    public static bool IsUpgradeEligible(string code) =>
        code is SubscriptionRequired or FeatureNotIncluded or CapacityExceeded or UsageLimitExceeded or AiTokensExhausted;
}

/// <summary>Customer-safe details of a billing denial. Contains no provider costs, internal budgets, credentials or other organizations' data.</summary>
public sealed record BillingDenial(
    string Code,
    string Message,
    string Product,
    string? FeatureKey,
    long? Usage,
    decimal? Limit,
    long? Requested,
    decimal? Remaining,
    bool UpgradeEligible,
    string? CorrelationId,
    string? NexaReason);

/// <summary>A paid operation was denied by billing (or billing could not be reached and the policy fails closed).</summary>
public sealed class BillingDeniedException : Exception
{
    public BillingDenial Denial { get; }

    public BillingDeniedException(BillingDenial denial, Exception? inner = null) : base(denial.Message, inner) => Denial = denial;

    public string Code => Denial.Code;
}

/// <summary>Transport-level failure talking to Nexa Billing (timeout, 5xx, network, bad configuration).</summary>
public sealed class BillingServiceException : Exception
{
    public int? StatusCode { get; }
    public string? ErrorCode { get; }

    public BillingServiceException(string message, int? statusCode = null, string? errorCode = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
    }

    /// <summary>4xx other than 402/408/429 are caller errors (bad key, unknown feature type...), not outages.</summary>
    public bool IsTransient => StatusCode is null or >= 500 or 408 or 429;
}
