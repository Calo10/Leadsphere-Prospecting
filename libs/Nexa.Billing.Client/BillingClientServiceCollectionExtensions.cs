using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Nexa.Billing.Client;

public static class BillingClientServiceCollectionExtensions
{
    /// <summary>Registers the Nexa Billing client from the "NexaBilling" section. The product supplies <see cref="ICorrelationIdAccessor"/> (optional).</summary>
    public static IServiceCollection AddNexaBillingClient(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<BillingClientOptions>(configuration.GetSection(BillingClientOptions.SectionName));
        services.AddMemoryCache();
        services.TryAddSingleton(TimeProvider.System);
        services.AddHttpClient<IBillingClient, NexaBillingClient>((sp, http) =>
        {
            var o = sp.GetRequiredService<IOptionsMonitor<BillingClientOptions>>().CurrentValue;
            if (Uri.TryCreate(o.BaseUrl.TrimEnd('/') + "/", UriKind.Absolute, out var uri)) http.BaseAddress = uri;
            // Per-attempt timeouts are applied by the client; this is only the outer safety net.
            http.Timeout = TimeSpan.FromSeconds(Math.Clamp(o.TimeoutSeconds, 1, 60) * (Math.Clamp(o.MaxRetries, 0, 5) + 2));
        });
        // 1.2: the same typed client also serves provider metering, trials and typed credits.
        services.TryAddTransient<IBillingExtrasClient>(sp => (IBillingExtrasClient)sp.GetRequiredService<IBillingClient>());
        services.TryAddSingleton<IBillingCache, MemoryBillingCache>();
        services.TryAddSingleton<IBillingContext>(sp => new BillingContextFactory(
            sp.GetRequiredService<IOptionsMonitor<BillingClientOptions>>(), sp.GetService<ICorrelationIdAccessor>()));
        services.TryAddScoped<EntitlementService>();
        services.TryAddScoped<IEntitlementService>(sp => sp.GetRequiredService<EntitlementService>());
        services.TryAddScoped<ISubscriptionAccessService>(sp => sp.GetRequiredService<EntitlementService>());
        services.TryAddScoped<ICapacityService, CapacityService>();
        services.TryAddScoped<IUsageReservationService, UsageReservationService>();
        return services;
    }
}
