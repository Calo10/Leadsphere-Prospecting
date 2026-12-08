namespace Nexa.Billing.Client;

/// <summary>
/// Connection settings for the Nexa Billing internal API. Section "NexaBilling".
/// <see cref="ServiceKey"/> is a secret: user-secrets, environment variables or Key Vault only, never source control.
/// The key's product scope is enforced by Nexa-Api (ServiceAuth:Clients[].Products), not by this client.
/// </summary>
public sealed class BillingClientOptions
{
    public const string SectionName = "NexaBilling";

    /// <summary>Nexa-Api base URL, e.g. https://api.nexa.example/ (internal route prefix is added by the client).</summary>
    public string BaseUrl { get; set; } = "";

    /// <summary>Service key sent as X-Nexa-Service-Key. Secret.</summary>
    public string ServiceKey { get; set; } = "";

    /// <summary>Product code this service acts for (e.g. "nexthire"). Every call is scoped to it.</summary>
    public string Product { get; set; } = "";

    /// <summary>Per-attempt timeout.</summary>
    public int TimeoutSeconds { get; set; } = 5;

    /// <summary>Retries for idempotent calls only (GET, PUT snapshots, keyed POSTs). Non-idempotent calls are never retried.</summary>
    public int MaxRetries { get; set; } = 2;

    /// <summary>Entitlement snapshot cache TTL. Cached snapshots never authorize capacity: capacity checks are always fresh.</summary>
    public int CacheSeconds { get; set; } = 60;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(BaseUrl) && !string.IsNullOrWhiteSpace(ServiceKey) && !string.IsNullOrWhiteSpace(Product);
}
