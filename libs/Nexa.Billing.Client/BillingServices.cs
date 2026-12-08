using Microsoft.Extensions.Logging;

namespace Nexa.Billing.Client;

/// <summary>Effective entitlements (cached snapshot, or fresh on demand).</summary>
public interface IEntitlementService
{
    Task<EntitlementsSnapshot> GetAsync(Guid organizationId, bool fresh = false, CancellationToken ct = default);
    void Invalidate(Guid organizationId);
}

/// <summary>Subscription access state (full / restricted / none) as decided by Nexa Billing.</summary>
public interface ISubscriptionAccessService
{
    Task<AccessInfo> GetAccessAsync(Guid organizationId, CancellationToken ct = default);
}

/// <summary>Capacity features: the product owns the count; Nexa Billing owns the limit and the decision.</summary>
public interface ICapacityService
{
    /// <summary>Fresh, authoritative decision. Never served from cache.</summary>
    Task<EntitlementDecision> CheckAsync(Guid organizationId, string featureKey, long currentQuantity, long requested, CancellationToken ct = default);

    /// <summary>Best-effort snapshot of the current quantity (used for dashboards and reconciliation). Never throws.</summary>
    Task<bool> TryReportAsync(Guid organizationId, string featureKey, long quantity, string source, CancellationToken ct = default);
}

/// <summary>Consumption features: reserve → do the work → commit (actual quantity) or release.</summary>
public interface IUsageReservationService
{
    Task<ReservationResult> ReserveAsync(Guid organizationId, string featureKey, long quantity, string idempotencyKey, int? ttlSeconds = null, CancellationToken ct = default);
    Task CommitAsync(Guid organizationId, string featureKey, Guid reservationId, long actualQuantity, CancellationToken ct = default);
    Task ReleaseAsync(Guid organizationId, string featureKey, Guid reservationId, CancellationToken ct = default);
    Task RecordAsync(Guid organizationId, string featureKey, long quantity, string source, string idempotencyKey, DateTimeOffset? occurredAt = null, CancellationToken ct = default);
}

public sealed class EntitlementService : IEntitlementService, ISubscriptionAccessService
{
    private readonly IBillingClient _client;
    private readonly IBillingCache _cache;
    private readonly IBillingContext _context;

    public EntitlementService(IBillingClient client, IBillingCache cache, IBillingContext context)
    {
        _client = client;
        _cache = cache;
        _context = context;
    }

    public async Task<EntitlementsSnapshot> GetAsync(Guid organizationId, bool fresh = false, CancellationToken ct = default)
    {
        var ctx = _context.For(organizationId);
        if (fresh)
        {
            _cache.Invalidate(organizationId, ctx.Product);
            return await _cache.GetOrLoadAsync(organizationId, ctx.Product, c => _client.GetEntitlementsAsync(ctx, fresh: true, c), ct);
        }
        return await _cache.GetOrLoadAsync(organizationId, ctx.Product, c => _client.GetEntitlementsAsync(ctx, fresh: false, c), ct);
    }

    public void Invalidate(Guid organizationId) => _cache.Invalidate(organizationId, _context.Product);

    public async Task<AccessInfo> GetAccessAsync(Guid organizationId, CancellationToken ct = default) => (await GetAsync(organizationId, false, ct)).Access;
}

public sealed class CapacityService : ICapacityService
{
    private readonly IBillingClient _client;
    private readonly IBillingContext _context;
    private readonly IBillingCache _cache;
    private readonly ILogger<CapacityService> _logger;

    public CapacityService(IBillingClient client, IBillingContext context, IBillingCache cache, ILogger<CapacityService> logger)
    {
        _client = client;
        _context = context;
        _cache = cache;
        _logger = logger;
    }

    public Task<EntitlementDecision> CheckAsync(Guid organizationId, string featureKey, long currentQuantity, long requested, CancellationToken ct = default) =>
        _client.CheckAsync(_context.For(organizationId), featureKey, requested, Math.Max(0, currentQuantity), ct);

    public async Task<bool> TryReportAsync(Guid organizationId, string featureKey, long quantity, string source, CancellationToken ct = default)
    {
        var ctx = _context.For(organizationId);
        try
        {
            await _client.ReportCapacityAsync(ctx, featureKey, quantity, source, ct);
            _cache.Invalidate(organizationId, ctx.Product);
            BillingTelemetry.CapacityReport(ctx.Product, featureKey, "ok");
            return true;
        }
        catch (Exception ex) when (ex is BillingServiceException or ArgumentException)
        {
            BillingTelemetry.CapacityReport(ctx.Product, featureKey, "failed");
            _logger.LogWarning("Capacity snapshot for {Feature} not reported (correlation {CorrelationId}); reconciliation will repair it.", featureKey, ctx.CorrelationId);
            return false;
        }
    }
}

public sealed class UsageReservationService : IUsageReservationService
{
    private readonly IBillingClient _client;
    private readonly IBillingContext _context;
    private readonly IBillingCache _cache;
    private readonly ILogger<UsageReservationService> _logger;

    public UsageReservationService(IBillingClient client, IBillingContext context, IBillingCache cache, ILogger<UsageReservationService> logger)
    {
        _client = client;
        _context = context;
        _cache = cache;
        _logger = logger;
    }

    public async Task<ReservationResult> ReserveAsync(Guid organizationId, string featureKey, long quantity, string idempotencyKey, int? ttlSeconds = null, CancellationToken ct = default)
    {
        var ctx = _context.For(organizationId);
        var result = await _client.ReserveAsync(ctx, featureKey, quantity, ttlSeconds, idempotencyKey, ct);
        _cache.Invalidate(organizationId, ctx.Product);
        return result;
    }

    public async Task CommitAsync(Guid organizationId, string featureKey, Guid reservationId, long actualQuantity, CancellationToken ct = default)
    {
        var ctx = _context.For(organizationId);
        try
        {
            await _client.CommitAsync(ctx, reservationId, actualQuantity, ct);
        }
        catch (BillingServiceException)
        {
            BillingTelemetry.ConfirmationFailure(ctx.Product, featureKey, "commit");
            _logger.LogError("Commit of reservation {ReservationId} ({Feature}) failed (correlation {CorrelationId}); it will expire and be reconciled.",
                reservationId, featureKey, ctx.CorrelationId);
            throw;
        }
        finally
        {
            _cache.Invalidate(organizationId, ctx.Product);
        }
    }

    public async Task ReleaseAsync(Guid organizationId, string featureKey, Guid reservationId, CancellationToken ct = default)
    {
        var ctx = _context.For(organizationId);
        try
        {
            await _client.ReleaseAsync(ctx, reservationId, ct);
        }
        catch (BillingServiceException)
        {
            BillingTelemetry.ConfirmationFailure(ctx.Product, featureKey, "release");
            _logger.LogWarning("Release of reservation {ReservationId} ({Feature}) failed (correlation {CorrelationId}); it will expire.", reservationId, featureKey, ctx.CorrelationId);
        }
        finally
        {
            _cache.Invalidate(organizationId, ctx.Product);
        }
    }

    public async Task RecordAsync(Guid organizationId, string featureKey, long quantity, string source, string idempotencyKey, DateTimeOffset? occurredAt = null, CancellationToken ct = default)
    {
        var ctx = _context.For(organizationId);
        await _client.RecordUsageAsync(ctx, featureKey, quantity, source, occurredAt, idempotencyKey, ct);
        _cache.Invalidate(organizationId, ctx.Product);
    }
}
