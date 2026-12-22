namespace LeadSphere.Discovery.Function.Models;

public sealed class DiscoveryJobMessage
{
    public Guid JobId { get; set; }
    public Guid SearchId { get; set; }
    public Guid OrgId { get; set; }
    public bool IsPretest { get; set; }
    /// <summary>Service Bus delivery attempt (1 = first). Set by the trigger, never read from the payload.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int DeliveryCount { get; set; } = 1;
}
