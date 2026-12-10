using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

namespace octo_fiesta.Middleware;

/// <summary>
/// Reads the client address from X-Forwarded-For, but only when the request comes from a listed proxy.
/// </summary>
public static class TrustedProxies
{
    public static void Configure(ForwardedHeadersOptions options, string trustedProxies)
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor;
        // The framework trusts loopback by default; only the listed proxies are trusted here.
        options.KnownProxies.Clear();
        options.KnownNetworks.Clear();
        // Walk back through every trusted proxy of a chain to the first address none of them added
        options.ForwardLimit = null;

        foreach (var entry in trustedProxies.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (entry.Contains('/') && Microsoft.AspNetCore.HttpOverrides.IPNetwork.TryParse(entry, out var network))
                options.KnownNetworks.Add(network);
            else if (IPAddress.TryParse(entry, out var address))
                options.KnownProxies.Add(address);
            else
                throw new InvalidOperationException($"TRUSTED_PROXIES has an entry that is neither an IP address nor a CIDR range: '{entry}'");
        }
    }
}
