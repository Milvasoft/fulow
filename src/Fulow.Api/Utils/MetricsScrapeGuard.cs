using ForwardedHeadersOptions = Microsoft.AspNetCore.Builder.ForwardedHeadersOptions;
using Microsoft.Extensions.Options;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Fulow.Api.Utils;

/// <summary>
/// Decides who may read the Prometheus scraping endpoint. It is anonymous (Prometheus scrapes without credentials), so it
/// answers only callers from <c>FulowConfig:OpenTelemetry:ScrapeAllowedNetworks</c> that did not come through a proxy.
/// </summary>
/// <remarks>
/// The default networks are loopback and the private ranges, where an in-cluster or same-host Prometheus scrapes from.
/// A request that came through a reverse proxy or ingress carries a forwarding header and is refused, because the proxy's
/// own private address says nothing about the caller. So is a request from a proxy listed under
/// <c>FulowConfig:ForwardedHeaders</c>, with or without such a header. A proxy that adds no forwarding header and is not
/// listed cannot be told apart from a scraper on its network: set <c>FulowConfig:OpenTelemetry:ScrapeToken</c> then, and
/// Prometheus sends it as a bearer token (<c>authorization: { credentials: ... }</c>); with a token, only the token counts.
/// Set the networks to <c>0.0.0.0/0</c> and <c>::/0</c> to allow everyone, as earlier versions did.
/// </remarks>
public static class MetricsScrapeGuard
{
    /// <summary>
    /// Networks allowed when the configuration names none.
    /// </summary>
    public static readonly string[] DefaultAllowedNetworks = ["127.0.0.0/8", "::1/128", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "fc00::/7"];

    private static readonly string[] _forwardingHeaders = ["X-Forwarded-For", "Forwarded", "X-Real-IP"];

    /// <summary>
    /// Parses the configured networks, or the defaults when none is configured. Throws on an invalid CIDR.
    /// </summary>
    public static IPNetwork[] ParseNetworks(IEnumerable<string> configured)
    {
        var networks = configured?.Where(n => !string.IsNullOrWhiteSpace(n)).ToArray();

        return [.. (networks is { Length: > 0 } ? networks : DefaultAllowedNetworks).Select(n => IPNetwork.TryParse(n.Trim(), out var network)
            ? network
            : throw new InvalidOperationException($"FulowConfig:OpenTelemetry:ScrapeAllowedNetworks contains an invalid CIDR: '{n}'"))];
    }

    /// <summary>
    /// True when the caller may read the metrics.
    /// </summary>
    public static bool IsAllowed(HttpContext context, IReadOnlyCollection<IPNetwork> networks, string token = null)
    {
        if (!string.IsNullOrEmpty(token))
        {
            var header = context.Request.Headers.Authorization.ToString();

            return header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                   && CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(header[7..].Trim())), SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        }

        var allowsEveryone = networks.Any(n => n.PrefixLength == 0);

        if (!allowsEveryone && _forwardingHeaders.Any(h => context.Request.Headers.ContainsKey(h)))
            return false;

        var address = context.Connection.RemoteIpAddress;

        if (address is null)
            return allowsEveryone;

        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        // A listed proxy passes requests on from anywhere.
        if (!allowsEveryone && context.RequestServices?.GetService<IOptions<ForwardedHeadersOptions>>()?.Value is { } proxies
            && (proxies.KnownProxies.Any(p => (p.IsIPv4MappedToIPv6 ? p.MapToIPv4() : p).Equals(address)) || proxies.KnownIPNetworks.Any(n => n.Contains(address))))
            return false;

        return networks.Any(n => n.BaseAddress.AddressFamily == address.AddressFamily && n.Contains(address));
    }
}
