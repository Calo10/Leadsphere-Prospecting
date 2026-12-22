using LeadSphere.Discovery.Function.Research;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LeadSphere.Discovery.Function.Intelligence;

public sealed record RetentionReport(bool Ran, PurgeResult Purged, int CacheExpired, int DeletionsProcessed, int DeletionsFailed, int CacheInvalidated);

public interface IIntelRetention
{
    /// <summary>Queues a deletion (idempotent by request id). Nothing is removed until the retention job (or <see cref="RunAsync"/>) processes it.</summary>
    Task<Guid> RequestDeletionAsync(IntelDeletionRequest request, CancellationToken ct);
    Task<RetentionReport> RunAsync(CancellationToken ct);
}

/// <summary>
/// Scheduled cleanup of the intelligence layer. It only ever deletes intelligence and research-cache rows. Customer-owned CRM tables
/// (ls_companies, ls_contacts, ls_leads, lists, notes, campaigns) are never referenced here.
/// </summary>
public sealed class IntelRetentionService : IIntelRetention
{
    private readonly IIntelStore _store;
    private readonly IResearchStore _cache;
    private readonly IntelOptions _o;
    private readonly ILogger<IntelRetentionService> _logger;
    private readonly Func<DateTimeOffset> _now;

    public IntelRetentionService(IIntelStore store, IResearchStore cache, IOptions<IntelOptions> options, ILogger<IntelRetentionService> logger, Func<DateTimeOffset>? clock = null)
    { _store = store; _cache = cache; _o = options.Value; _logger = logger; _now = clock ?? (() => DateTimeOffset.UtcNow); }

    public async Task<Guid> RequestDeletionAsync(IntelDeletionRequest r, CancellationToken ct)
    {
        if (r.Kind == "organization" && r.OrgId is null) throw new ArgumentException("An organization deletion needs an organization.");
        if (r.Kind is "company" or "contact" && string.IsNullOrWhiteSpace(r.Domain)) throw new ArgumentException("A company or contact deletion needs a domain.");
        if (r.Kind == "contact" && string.IsNullOrWhiteSpace(r.ContactName)) throw new ArgumentException("A contact deletion needs the contact's name.");
        r.Domain = r.Domain is null ? null : IntelNormalizer.Domain(r.Domain);
        r.Status = "pending";
        await _store.EnqueueDeletionAsync(r, ct);
        await _store.WriteAuditAsync(new IntelAudit { At = _now(), Action = "deletion_requested", RequestId = r.Id, OrgId = r.OrgId, Kind = r.Kind, Domain = r.Domain,
            ContactHash = r.Kind == "contact" ? IntelNormalizer.ContactHash(r.ContactName) : null, Details = r.Reason }, ct);
        return r.Id;
    }

    public async Task<RetentionReport> RunAsync(CancellationToken ct)
    {
        if (!_o.RetentionEnabled) return new RetentionReport(false, new PurgeResult(0, 0, 0), 0, 0, 0, 0);
        var now = _now();
        var purged = await _store.PurgeAsync(now, _o.RetentionBySource(), _o.AuditRetentionDays, _o.PurgeBatchSize, ct);
        var cacheExpired = await _cache.PurgeExpiredAsync(now, ct);

        int done = 0, failed = 0, invalidated = 0;
        foreach (var r in await _store.ClaimDeletionsAsync(Math.Max(1, _o.DeletionBatchSize), now, ct))
        {
            try
            {
                var cache = r.Kind switch
                {
                    "organization" => await _cache.InvalidateOrgAsync(r.OrgId!.Value, ct),
                    "company" => await _cache.InvalidateContainingAsync(r.OrgId, IntelNormalizer.Domain(r.Domain), ct),
                    "contact" => await _cache.InvalidateContainingAsync(r.OrgId, r.ContactName!, ct),
                    _ => 0,
                };
                await _store.ApplyDeletionAsync(r, cache, now, ct);
                invalidated += cache; done++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                _logger.LogError(ex, "Intelligence deletion request {RequestId} failed; it will be retried", r.Id); // stays 'processing' and is re-claimed after the lease
            }
        }

        if (purged.Total + cacheExpired > 0)
            await _store.WriteAuditAsync(new IntelAudit { At = now, Action = "retention", Companies = purged.Companies, Contacts = purged.Contacts, Signals = purged.Signals, CacheRows = cacheExpired,
                Details = $"audit_rows={purged.Audit}" }, ct);
        _logger.LogInformation("Intelligence retention: removed {Companies} companies, {Contacts} contacts, {Signals} signals, {Cache} cache rows; deletions done={Done} failed={Failed}",
            purged.Companies, purged.Contacts, purged.Signals, cacheExpired, done, failed);
        return new RetentionReport(true, purged, cacheExpired, done, failed, invalidated);
    }
}
