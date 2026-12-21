namespace Shiny.UniversalHubs;

/// <summary>
/// HTTP hosting settings - the hubs' WebSocket routes, mDNS and the server's lifetime
/// </summary>
public class HttpTransportOptions
{
    /// <summary>
    /// Each hub is a WebSocket at <c>{BasePath}/{hub name}</c>. Advertised over mDNS, so clients that discover the host need
    /// no setting for it.
    /// </summary>
    public string BasePath { get; set; } = UniversalHubProtocol.DefaultBasePath;

    /// <summary>
    /// Advertise the hubs over mDNS while HTTP hosting runs, so clients on the same network find them
    /// </summary>
    public bool Advertise { get; set; } = true;

    /// <summary>
    /// The mDNS service type for hubs set up with UseHttp() and no service type of their own. Clients browse for the same
    /// one. iOS lists it in NSBonjourServices.
    /// </summary>
    public string ServiceType { get; set; } = UniversalHubProtocol.ServiceType;

    /// <summary>
    /// Start and stop the HttpServer along with HTTP hosting. Turn off when the app runs the server for other things too.
    /// </summary>
    public bool ManageHttpServer { get; set; } = true;

    /// <summary>
    /// The app serves the hubs from an HttpServer of its own - one it builds, rebuilds and routes itself - by handing each
    /// upgrade request to <see cref="HttpHostTransport.AcceptAsync"/> after its own checks. The transport then registers no
    /// HttpServer, maps no route, never starts or stops a server and doesn't advertise over mDNS (<see cref="Advertise"/>,
    /// <see cref="BasePath"/> and <see cref="ManageHttpServer"/> don't apply). A hub also served without WebSockets
    /// (<c>UseHttp(..., serverSentEvents: true)</c> or UseHttpSse) is handed its event stream's GET with
    /// <see cref="HttpSseHostTransport.OpenAsync"/> and its line's POSTs and DELETEs with
    /// <see cref="HttpSseHostTransport.PostAsync"/> and <see cref="HttpSseHostTransport.HangUpAsync"/>. Setting this with
    /// <c>server.HttpServer(...)</c> throws at registration.
    /// </summary>
    public bool ExternalServer { get; set; }

    /// <summary>
    /// Lets web pages from these origins (<c>https://app.example.com</c>, <c>http://localhost:5173</c>) connect. Without
    /// it a browser may only connect from a page this same server served; native apps send no origin and are unaffected.
    /// </summary>
    public HttpTransportOptions AllowedOrigins(params IEnumerable<string> origins)
    {
        ArgumentNullException.ThrowIfNull(origins);
        foreach (var origin in origins)
        {
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.PathAndQuery.Trim('/').Length > 0)
                throw new ArgumentException($"'{origin}' isn't an origin - a scheme, host and port, such as https://app.example.com", nameof(origins));

            this.Origins.Add(HttpOrigins.Normalize(uri));
        }
        return this;
    }


    /// <summary>
    /// Lets any web page connect - for an app that checks the origin itself, or a hub that is meant to be public. Any site
    /// its user visits can then reach hubs on the user's network.
    /// </summary>
    public HttpTransportOptions AllowAnyOrigin()
    {
        this.AnyOrigin = true;
        return this;
    }


    internal HashSet<string> Origins { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal bool AnyOrigin { get; private set; }

    /// <summary>
    /// The mDNS service types a dynamic hub may be advertised under. Empty allows only <see cref="ServiceType"/>. The
    /// platform fixes the list when the app is built - iOS lists every type in NSBonjourServices.
    /// </summary>
    public IList<string> DynamicServiceTypes { get; } = new List<string>();
}


/// <summary>
/// What a hub was told by UseHttp
/// </summary>
/// <param name="ServiceType">The mDNS service type it is advertised under, null for the transport's default</param>
/// <param name="AllowTunnel">Whether clients may reach it through a tunnel (the public internet)</param>
public sealed record HttpHubSettings(string? ServiceType, bool AllowTunnel);


/// <summary>
/// What a hub was told by UseHttpSse - served without WebSockets
/// </summary>
/// <param name="ServiceType">The mDNS service type it is advertised under, null for the transport's default</param>
/// <param name="AllowTunnel">Whether clients may reach it through a tunnel (the public internet)</param>
public sealed record HttpSseHubSettings(string? ServiceType, bool AllowTunnel);
