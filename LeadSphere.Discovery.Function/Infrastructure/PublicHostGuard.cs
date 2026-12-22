using System.Net;
using System.Net.Sockets;

namespace LeadSphere.Discovery.Function.Infrastructure;

/// <summary>
/// AI Search domains come from a language model, so they are untrusted input: before fetching a page the host must be a plain public DNS name
/// (no IP literals, no localhost/internal names) and resolve only to public addresses. Prevents server-side request forgery.
/// </summary>
public static class PublicHostGuard
{
    public static bool LooksLikePublicHostName(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        host = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (host.Length > 253 || !host.Contains('.')) return false;
        if (IPAddress.TryParse(host, out _)) return false;
        if (host.EndsWith(".local") || host.EndsWith(".internal") || host.EndsWith(".localhost") || host.EndsWith(".lan") || host == "localhost") return false;
        foreach (var label in host.Split('.'))
        {
            if (label.Length is 0 or > 63) return false;
            if (!label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') || label.StartsWith('-') || label.EndsWith('-')) return false;
        }
        return true;
    }

    public static bool IsPublicAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.None)) return false;
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            return !(ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || (ip.GetAddressBytes()[0] & 0xFE) == 0xFC);
        var b = ip.GetAddressBytes();
        return !(b[0] == 10
            || (b[0] == 172 && b[1] is >= 16 and <= 31)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 169 && b[1] == 254)
            || (b[0] == 100 && b[1] is >= 64 and <= 127)
            || b[0] == 0 || b[0] >= 224);
    }

    /// <summary>
    /// <c>SocketsHttpHandler.ConnectCallback</c> that only ever connects to public addresses. Applied at connect time, so it also covers redirects
    /// and DNS answers that change between a pre-check and the request.
    /// </summary>
    public static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, cancellationToken);
        if (addresses.Length == 0 || !addresses.All(IsPublicAddress))
            throw new HttpRequestException($"Blocked connection to a non-public address ({host}).");
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public static async Task<bool> IsPublicAsync(string? host, CancellationToken ct)
    {
        if (!LooksLikePublicHostName(host)) return false;
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(host!.Trim(), ct);
            return addresses.Length > 0 && addresses.All(IsPublicAddress);
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            return false;
        }
    }
}
