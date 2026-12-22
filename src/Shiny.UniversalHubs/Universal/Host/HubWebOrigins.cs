using System.Buffers.Binary;
using System.Net;

namespace Shiny.UniversalHubs;

/// <summary>
/// Which web pages may use the hubs, for every HTTP host (Shiny.Net.HttpServer, ASP.NET Core). A browser lets any page open
/// a WebSocket to any address, so without this a site the user visits could talk to a hub on the user's own network. Only
/// browsers send an Origin: requests without one pass.
/// </summary>
internal static class HubWebOrigins
{
    /// <param name="anyOrigin">The app lets every page in</param>
    /// <param name="allowed">The origins the app allowed, <see cref="Normalize"/>d</param>
    /// <param name="origin">The Origin header, null when there is none</param>
    /// <param name="host">The Host header</param>
    /// <param name="isPrivate">The request came over TLS or a tunnel, whose names an attacker can't point at this device</param>
    public static bool IsAllowed(bool anyOrigin, IReadOnlySet<string> allowed, string? origin, string? host, bool isPrivate)
    {
        if (anyOrigin || String.IsNullOrEmpty(origin))
            return true;

        // "null" - a sandboxed frame or a file - is no origin at all
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Host.Length == 0)
            return false;

        if (allowed.Contains(Normalize(uri)))
            return true;

        // the page came from this server - and not from a public name someone else pointed at it (DNS rebinding), which
        // would look the same
        return Uri.TryCreate($"{uri.Scheme}://{host}", UriKind.Absolute, out var own)
            && Normalize(own).Equals(Normalize(uri), StringComparison.OrdinalIgnoreCase)
            && (isPrivate || IsLocalName(uri));
    }


    /// <summary>
    /// <paramref name="origin"/> as it is compared - throws when it isn't one
    /// </summary>
    public static string Parse(string origin, string parameter)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.PathAndQuery.Trim('/').Length > 0)
            throw new ArgumentException($"'{origin}' isn't an origin - a scheme, host and port, such as https://app.example.com", parameter);

        return Normalize(uri);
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


    /// <summary>
    /// The frames in an SSE line's POST body (<see cref="UniversalHubProtocol.SsePath"/>) - null when it isn't a whole
    /// number of length-prefixed, non-empty frames
    /// </summary>
    public static List<byte[]>? ReadFrames(ReadOnlySpan<byte> body)
    {
        var frames = new List<byte[]>();
        while (body.Length > 0)
        {
            if (body.Length < sizeof(uint))
                return null;

            var length = BinaryPrimitives.ReadUInt32BigEndian(body);
            if (length == 0 || length > body.Length - sizeof(uint))
                return null;

            frames.Add(body.Slice(sizeof(uint), (int)length).ToArray());
            body = body[(sizeof(uint) + (int)length)..];
        }
        return frames;
    }
}
