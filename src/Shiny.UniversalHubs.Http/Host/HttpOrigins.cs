using System.Net;

namespace Shiny.UniversalHubs;

/// <summary>
/// Which web pages may use the hubs. A browser lets any page open a WebSocket to any address, so without this a site the
/// user visits could talk to a hub on the user's own network. Only browsers send an Origin: requests without one pass.
/// </summary>
internal static class HttpOrigins
{
    /// <param name="origin">The Origin header, null when there is none</param>
    /// <param name="host">The Host header</param>
    /// <param name="isPrivate">The request came over TLS or a tunnel, whose names an attacker can't point at this device</param>
    public static bool IsAllowed(HttpTransportOptions options, string? origin, string? host, bool isPrivate)
    {
        if (options.AnyOrigin || String.IsNullOrEmpty(origin))
            return true;

        // "null" - a sandboxed frame or a file - is no origin at all
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Host.Length == 0)
            return false;

        if (options.Origins.Contains(Normalize(uri)))
            return true;

        // the page came from this server - and not from a public name someone else pointed at it (DNS rebinding), which
        // would look the same
        return Uri.TryCreate($"{uri.Scheme}://{host}", UriKind.Absolute, out var own)
            && Normalize(own).Equals(Normalize(uri), StringComparison.OrdinalIgnoreCase)
            && (isPrivate || IsLocalName(uri));
    }


    /// <summary>
    /// A name that only means something on this network: an address, localhost, a .local name or a bare machine name
    /// </summary>
    static bool IsLocalName(Uri uri)
    {
        var host = uri.IdnHost.TrimEnd('.');
        return IPAddress.TryParse(host.Trim('[', ']'), out _)
            || !host.Contains('.')
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
    }


    // with its port always written out, so https://a and https://a:443 are the same
    public static string Normalize(Uri uri) => $"{uri.Scheme}://{uri.IdnHost}:{uri.Port}";
}
