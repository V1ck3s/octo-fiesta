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
        options.KnownIPNetworks.Clear();
        // Walk back through every trusted proxy of a chain to the first address none of them added
        options.ForwardLimit = null;

        foreach (var entry in trustedProxies.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (TryParseNetwork(entry, out var network))
                options.KnownIPNetworks.Add(network);
            else if (IPAddress.TryParse(entry, out var address))
                options.KnownProxies.Add(address);
            else
                throw new InvalidOperationException($"TRUSTED_PROXIES has an entry that is neither an IP address nor a CIDR range: '{entry}'");
        }
    }

    /// <summary>
    /// Reads a CIDR range. A range written from one of its addresses, like 192.168.1.10/24, is
    /// taken as the range that holds it, as earlier versions did.
    /// </summary>
    private static bool TryParseNetwork(string entry, out System.Net.IPNetwork network)
    {
        network = default;
        var parts = entry.Split('/');
        if (parts.Length != 2 || !IPAddress.TryParse(parts[0], out var address) || !int.TryParse(parts[1], out var prefixLength))
            return false;

        var bytes = address.GetAddressBytes();
        if (prefixLength < 0 || prefixLength > bytes.Length * 8)
            return false;

        for (var i = 0; i < bytes.Length; i++)
        {
            var bitsKept = Math.Clamp(prefixLength - i * 8, 0, 8);
            bytes[i] &= (byte)(0xFF << (8 - bitsKept));
        }

        network = new System.Net.IPNetwork(new IPAddress(bytes), prefixLength);
        return true;
    }
}
