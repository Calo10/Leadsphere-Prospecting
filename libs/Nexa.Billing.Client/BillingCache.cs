using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Nexa.Billing.Client;

/// <summary>
/// Cache of entitlement snapshots, isolated per organization AND product (a key never mixes tenants or products).
/// Used only for display and boolean gates; capacity and consumption decisions always go to Nexa Billing.
/// </summary>
public interface IBillingCache
{
    Task<EntitlementsSnapshot> GetOrLoadAsync(Guid organizationId, string product, Func<CancellationToken, Task<EntitlementsSnapshot>> load, CancellationToken ct);
    void Invalidate(Guid organizationId, string product);
}

public sealed class MemoryBillingCache : IBillingCache
{
    private readonly IMemoryCache _cache;
    private readonly IOptionsMonitor<BillingClientOptions> _options;
    private readonly TimeProvider _clock;
    // One gate per key: concurrent misses for the same org/product wait for a single load (stampede protection).
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new();

    public MemoryBillingCache(IMemoryCache cache, IOptionsMonitor<BillingClientOptions> options, TimeProvider? clock = null)
    {
        _cache = cache;
        _options = options;
        _clock = clock ?? TimeProvider.System;
    }

    internal static string KeyOf(Guid organizationId, string product) => $"nexa-billing:ent:{product.Trim().ToLowerInvariant()}:{organizationId:N}";

    public async Task<EntitlementsSnapshot> GetOrLoadAsync(Guid organizationId, string product, Func<CancellationToken, Task<EntitlementsSnapshot>> load, CancellationToken ct)
    {
        var key = KeyOf(organizationId, product);
        if (_cache.TryGetValue(key, out EntitlementsSnapshot? hit) && hit is not null)
        {
            BillingTelemetry.Cache(product, true, _clock.GetUtcNow() - hit.FetchedAt);
            return hit;
        }

        var gate = _gates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (_cache.TryGetValue(key, out hit) && hit is not null)
            {
                BillingTelemetry.Cache(product, true, _clock.GetUtcNow() - hit.FetchedAt);
                return hit;
            }
            BillingTelemetry.Cache(product, false);
            var loaded = await load(ct);
            if (loaded.OrganizationId != Guid.Empty && loaded.OrganizationId != organizationId)
                throw new BillingServiceException("Nexa Billing returned entitlements for a different organization.", errorCode: "tenant_mismatch");
            var ttl = TimeSpan.FromSeconds(Math.Clamp(_options.CurrentValue.CacheSeconds, 0, 3600));
            if (ttl > TimeSpan.Zero) _cache.Set(key, loaded, ttl);
            return loaded;
        }
        finally
        {
            gate.Release();
        }
    }

    public void Invalidate(Guid organizationId, string product) => _cache.Remove(KeyOf(organizationId, product));
}
