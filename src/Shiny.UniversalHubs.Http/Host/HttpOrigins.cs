namespace Shiny.UniversalHubs;

/// <summary>
/// Which web pages may use the hubs on this transport's server - the rule every HTTP host shares (<see cref="HubWebOrigins"/>)
/// </summary>
internal static class HttpOrigins
{
    public static bool IsAllowed(HttpTransportOptions options, string? origin, string? host, bool isPrivate)
        => HubWebOrigins.IsAllowed(options.AnyOrigin, options.Origins, origin, host, isPrivate);

    public static string Normalize(Uri uri) => HubWebOrigins.Normalize(uri);
}
