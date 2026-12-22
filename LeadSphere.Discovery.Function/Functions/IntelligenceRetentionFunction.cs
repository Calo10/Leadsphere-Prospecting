using LeadSphere.Discovery.Function.Intelligence;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;

namespace LeadSphere.Discovery.Function.Functions;

/// <summary>Daily cleanup of the intelligence layer (expired intelligence and cache, source-specific retention, queued deletion requests). Same timer infrastructure as signal evaluation.</summary>
public sealed class IntelligenceRetentionFunction
{
    private readonly IIntelRetention _retention;
    private readonly ILogger<IntelligenceRetentionFunction> _logger;

    public IntelligenceRetentionFunction(IIntelRetention retention, ILogger<IntelligenceRetentionFunction> logger) { _retention = retention; _logger = logger; }

    // Hourly: deletion requests should not wait a day, and expiry cleanup is cheap and idempotent. Disable with Intelligence__RetentionEnabled=false.
    [Function(nameof(IntelligenceRetentionFunction))]
    public async Task Run([TimerTrigger("0 17 * * * *")] TimerInfo timer, CancellationToken ct)
    {
        var report = await _retention.RunAsync(ct);
        _logger.LogInformation("Intelligence retention timer: ran={Ran} deletions={Done}/{Failed}", report.Ran, report.DeletionsProcessed, report.DeletionsFailed);
    }
}
