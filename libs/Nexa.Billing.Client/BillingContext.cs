using System.Diagnostics;
using Microsoft.Extensions.Options;

namespace Nexa.Billing.Client;

/// <summary>Identity of one billing call. The organization id must come from a server-side source (validated token), never from request input.</summary>
public sealed record BillingCallContext(Guid OrganizationId, string Product, string CorrelationId)
{
    public void Validate()
    {
        if (OrganizationId == Guid.Empty) throw new ArgumentException("Billing calls require an organization id.");
        if (string.IsNullOrWhiteSpace(Product)) throw new ArgumentException("Billing calls require a product code.");
    }
}

/// <summary>Supplies the correlation id of the current operation (HTTP request, background job). Implemented by the product.</summary>
public interface ICorrelationIdAccessor
{
    string? CorrelationId { get; }
}

/// <summary>Builds <see cref="BillingCallContext"/> for the configured product.</summary>
public interface IBillingContext
{
    string Product { get; }
    BillingCallContext For(Guid organizationId);
}

public sealed class BillingContextFactory : IBillingContext
{
    private readonly IOptionsMonitor<BillingClientOptions> _options;
    private readonly ICorrelationIdAccessor? _correlation;

    public BillingContextFactory(IOptionsMonitor<BillingClientOptions> options, ICorrelationIdAccessor? correlation = null)
    {
        _options = options;
        _correlation = correlation;
    }

    public string Product => _options.CurrentValue.Product.Trim().ToLowerInvariant();

    public BillingCallContext For(Guid organizationId)
    {
        var correlation = _correlation?.CorrelationId;
        if (string.IsNullOrWhiteSpace(correlation)) correlation = Activity.Current?.TraceId.ToString();
        if (string.IsNullOrWhiteSpace(correlation)) correlation = Guid.NewGuid().ToString("N");
        var ctx = new BillingCallContext(organizationId, Product, correlation);
        ctx.Validate();
        return ctx;
    }
}
