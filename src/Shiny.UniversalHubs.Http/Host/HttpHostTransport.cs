using Microsoft.Extensions.Logging;
using Shiny.Net.HttpServer;
using Shiny.Net.HttpServer.WebSockets;

namespace Shiny.UniversalHubs;

public static class HttpConnectionExtensions
{
    /// <summary>
    /// The HTTP request the client connected with - its WebSocket's, or its event stream's when it has no WebSocket
    /// (HttpSseHostTransport): its User, headers and connection. Null on the other transports.
    /// </summary>
    public static HttpContext? HttpContext(this HubConnection connection) => connection.Get<HttpContext>();

    /// <summary>
    /// The HTTP request that wants in, for the app's acceptor - its headers, client certificate
    /// (<c>Connection.ClientCertificate</c>), remote address and User - before it is upgraded. Null on the other transports.
    /// </summary>
    public static HttpContext? HttpContext(this HubAcceptContext context) => context.Get<HttpContext>();
}


public static class HttpHostExtensions
{
    /// <summary>
    /// How this dynamic hub is served over HTTP - by default under HttpTransportOptions.ServiceType, not through tunnels
    /// </summary>
    /// <param name="mdnsServiceType">One of HttpTransportOptions.DynamicServiceTypes</param>
    /// <param name="allowTunnel">Let clients reach it through a tunnel (the public internet)</param>
    public static DynamicHubDefinition UseHttp(this DynamicHubDefinition definition, string? mdnsServiceType = null, bool allowTunnel = false)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (mdnsServiceType != null)
            UniversalHubProtocol.ValidateServiceType(mdnsServiceType);

        return definition.With(new HttpHubSettings(mdnsServiceType, allowTunnel));
    }


    /// <summary>
    /// How this dynamic hub is served over HTTP without WebSockets (HttpSseHostTransport) - by default under
    /// HttpTransportOptions.ServiceType, not through tunnels
    /// </summary>
    /// <param name="mdnsServiceType">One of HttpTransportOptions.DynamicServiceTypes</param>
    /// <param name="allowTunnel">Let clients reach it through a tunnel (the public internet)</param>
    public static DynamicHubDefinition UseHttpSse(this DynamicHubDefinition definition, string? mdnsServiceType = null, bool allowTunnel = false)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (mdnsServiceType != null)
            UniversalHubProtocol.ValidateServiceType(mdnsServiceType);

        return definition.With(new HttpSseHubSettings(mdnsServiceType, allowTunnel));
    }


    /// <summary>
    /// Serves this hub over HTTP: a WebSocket at <c>{BasePath}/{hub name}</c> carrying the hub session (calls, pushes,
    /// files and media channels), advertised over mDNS
    /// </summary>
    /// <param name="mdnsServiceType">
    /// The mDNS service type the hub is advertised under, eg. <c>_unigame._tcp</c> - its clients browse for the same one,
    /// and iOS hosts list it in NSBonjourServices. Null uses <see cref="HttpTransportOptions.ServiceType"/>. Hubs that
    /// share a type share one advertisement.
    /// </param>
    /// <param name="allowTunnel">
    /// Let clients reach this hub through a tunnel - the public internet. Off by default: through a tunnel, a hub that
    /// doesn't allow it answers 404. Set up the tunnel itself on the HttpServer (eg. AddQuickTunnel from
    /// Shiny.Net.HttpServer.Ssh), and put authentication in front of anything you share this way.
    /// </param>
    /// <param name="serverSentEvents">
    /// Also serve it without WebSockets - <see cref="UseHttpSse(UniversalHubBuilder, string?, bool)"/> with the same
    /// service type and tunnel setting - for clients behind proxies that strip WebSocket upgrades. A client that has both
    /// (<c>o.UseHttp(..., h =&gt; h.FallbackToServerSentEvents = true)</c>) tries the WebSocket first.
    /// </param>
    public static UniversalHubBuilder UseHttp(this UniversalHubBuilder hub, string? mdnsServiceType = null, bool allowTunnel = false, bool serverSentEvents = false)
    {
        ArgumentNullException.ThrowIfNull(hub);
        if (mdnsServiceType != null)
            UniversalHubProtocol.ValidateServiceType(mdnsServiceType);

        hub.Use<HttpHostTransport>(new HttpHubSettings(mdnsServiceType, allowTunnel));
        hub.Server.SetUpTransport<HttpHostTransport>(HttpHubServer.Register);
        if (serverSentEvents)
            hub.UseHttpSse(mdnsServiceType, allowTunnel);

        return hub;
    }


    /// <summary>
    /// Serves this hub over HTTP without WebSockets, for clients behind proxies that strip WebSocket upgrades: Server-Sent
    /// Events down (<c>GET {BasePath}/{hub name}/sse</c>) and plain POSTs up, so every message the client sends goes
    /// through the HttpServer's middleware and authentication. The same hub session as every other transport - calls,
    /// pushes, files, media channels, resume - advertised over mDNS beside the WebSocket hubs. Shares the HttpServer and
    /// <see cref="Http"/>'s settings with <see cref="UseHttp(UniversalHubBuilder, string?, bool, bool)"/>.
    /// </summary>
    /// <param name="mdnsServiceType">The mDNS service type the hub is advertised under - null for HttpTransportOptions.ServiceType</param>
    /// <param name="allowTunnel">Let clients reach this hub through a tunnel - the public internet</param>
    public static UniversalHubBuilder UseHttpSse(this UniversalHubBuilder hub, string? mdnsServiceType = null, bool allowTunnel = false)
    {
        ArgumentNullException.ThrowIfNull(hub);
        if (mdnsServiceType != null)
            UniversalHubProtocol.ValidateServiceType(mdnsServiceType);

        hub.Use<HttpSseHostTransport>(new HttpSseHubSettings(mdnsServiceType, allowTunnel));
        hub.Server.SetUpTransport<HttpSseHostTransport>(HttpHubServer.Register);

        // server.Http(...) holds settings both HTTP transports share - with no WebSocket hub, they're this one's
        if (!hub.Transports.Contains(typeof(HttpHostTransport)) && !hub.Server.Hubs.Any(x => x.Transports.Contains(typeof(HttpHostTransport))))
            hub.Server.TransportSetups.Remove(typeof(HttpHostTransport));

        return hub;
    }


    /// <summary>
    /// HTTP hosting settings, for both HTTP transports (WebSocket and Server-Sent Events): the base path, mDNS, the
    /// server's lifetime
    /// </summary>
    public static UniversalServerBuilder Http(this UniversalServerBuilder server, Action<HttpTransportOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(configure);
        server.Configure<HttpHostTransport, HttpTransportOptions>(configure);
        SetUpShared(server);
        return server;
    }


    /// <summary>
    /// The HttpServer itself, for both HTTP transports: address, port, TLS, middleware, your own routes. It binds every
    /// interface on a free port unless the server was already registered with AddShinyHttpServer.
    /// </summary>
    public static UniversalServerBuilder HttpServer(this UniversalServerBuilder server, Action<ShinyHttpServerBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(configure);
        server.Configure<HttpHostTransport, ShinyHttpServerBuilder>(configure);
        SetUpShared(server);
        return server;
    }


    /// <summary>
    /// Sets up HTTP without WebSockets (HttpSseHostTransport) on the server, for dynamic hubs - static hubs set it up
    /// themselves with UseHttpSse. Its settings are <see cref="Http"/>'s.
    /// </summary>
    public static UniversalServerBuilder HttpSse(this UniversalServerBuilder server)
    {
        ArgumentNullException.ThrowIfNull(server);
        server.SetUpTransport<HttpSseHostTransport>(HttpHubServer.Register);
        return server;
    }


    // settings with no HTTP hub yet are a mistake the server's validation reports - unless the hubs are served without
    // WebSockets, when they are that transport's
    static void SetUpShared(UniversalServerBuilder server)
    {
        if (!server.IsSetUp<HttpSseHostTransport>() || server.IsSetUp<HttpHostTransport>())
            server.SetUpTransport<HttpHostTransport>(HttpHubServer.Register);
    }
}


/// <summary>
/// Serves hubs over HTTP: a WebSocket per hub connection at <c>{BasePath}/{hub name}</c>, carrying the same hub session
/// the peer-to-peer transports do (Multipeer, Nearby), and an mDNS advertisement per service type. Added with
/// <c>hub.UseHttp(...)</c>.
/// </summary>
public sealed class HttpHostTransport : IHubTransport, IDynamicHubTransport, IHttpHubTransport
{
    readonly HttpHubServer server;
    readonly UniversalServerOptions serverOptions;
    readonly HubProtocolOptions protocolOptions;
    readonly ILogger? logger;
    readonly object gate = new();
    readonly HashSet<IHubBinding> running = new();
    readonly HashSet<PeerHostSession> sessions = new();


    internal HttpHostTransport(
        HttpHubServer server,
        UniversalServerOptions serverOptions,
        HubProtocolOptions protocolOptions,
        ILogger<HttpHostTransport>? logger = null
    )
    {
        this.server = server;
        this.serverOptions = serverOptions;
        this.protocolOptions = protocolOptions;
        this.logger = logger;
    }


    public string DisplayName => "HTTP";
    public bool IsSupported => true;

    public bool AnyRunning
    {
        get
        {
            lock (this.gate)
                return this.running.Count > 0;
        }
    }

    public bool IsRunning(IHubBinding hub)
    {
        lock (this.gate)
            return this.running.Contains(hub);
    }

    public IReadOnlyList<string> ListenUrls => this.AnyRunning ? this.server.ListenUrls : [];

    internal UniversalHubHost Host => this.server.Host;
    internal UniversalServerOptions ServerOptions => this.serverOptions;
    internal ILogger? Logger => this.logger;

    IReadOnlyList<IHubBinding> IHttpHubTransport.RunningHubs
    {
        get
        {
            lock (this.gate)
                return this.running.ToList();
        }
    }

    string? IHttpHubTransport.ServiceTypeOf(IHubBinding hub) => hub.GetSettings<HttpHubSettings>()?.ServiceType;


    internal IReadOnlyList<PeerHostSession> Sessions
    {
        get
        {
            lock (this.sessions)
                return this.sessions.ToList();
        }
    }

    internal void Remove(PeerHostSession session)
    {
        lock (this.sessions)
            this.sessions.Remove(session);
    }


    /// <summary>
    /// A WebSocket for <c>{BasePath}/{hub}</c>. Through a tunnel, a hub that doesn't allow tunnels (or isn't served over
    /// HTTP) doesn't exist as far as the caller can tell; otherwise the session's handshake says whether the hub is running.
    /// </summary>
    internal ValueTask Accept(HttpContext ctx)
    {
        var key = ctx.Request.RouteValues.TryGetValue("hub", out var value) ? value?.ToString() : null;
        return new ValueTask(this.Serve(ctx, key, null, CancellationToken.None));
    }


    /// <summary>
    /// Serves a hub's WebSocket from a request on an HttpServer the app runs itself - after the app's own checks (a token,
    /// the Origin), at whatever path it routes. Pair it with <see cref="HttpTransportOptions.ExternalServer"/> so the
    /// transport registers, routes and advertises no server of its own; it works on the transport's own server too. The
    /// returned task lasts as long as the WebSocket does - await it from the route's handler.
    /// <list type="bullet">
    /// <item>404 when no hub of that name is served over HTTP (or the request came through a tunnel and the hub doesn't
    /// allow tunnels), then the acceptor (below), then 400 when the request isn't a WebSocket upgrade. A hub that isn't running is refused in the
    /// handshake, as on the transport's own route.</item>
    /// <item>The app's acceptor (<see cref="IHubAcceptor"/>, <c>server.Accept(...)</c>) runs first, as on the transport's own
    /// route: refused, the request is answered 403 (401 for <see cref="HubAcceptResult.Unauthenticated"/>) and never
    /// upgraded. Without one, nothing changes.</item>
    /// <item><paramref name="properties"/> become the connection's <see cref="HubConnectedClient.HostProperties"/>, over the
    /// acceptor's (a key in both takes the value passed here - the app's explicit word on this request wins): trusted
    /// values the client can't forge (eg. the device the app authenticated), seen by ValidateClient
    /// (<c>HandshakeInfo.HostProperties</c>), GetUserId and OnConnectedAsync before the client is told it is in. A
    /// browser's WebSocket can't set headers, so a browser client's credentials go in its handshake properties instead
    /// (<c>HubConnectOptions.Properties</c>) - check them in ValidateClient.</item>
    /// </list>
    /// </summary>
    /// <param name="context">The upgrade request</param>
    /// <param name="hubName">The hub to connect it to - its name, as given to AddHub (case-insensitive)</param>
    /// <param name="properties">What the app knows about the client, for the hub to trust - null for nothing</param>
    /// <param name="cancellationToken">Ends the connection (as the request aborting does)</param>
    public Task AcceptAsync(HttpContext context, string hubName, IReadOnlyDictionary<string, string>? properties = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(hubName);
        return this.Serve(context, hubName, properties, cancellationToken);
    }


    async Task Serve(HttpContext ctx, string? hubName, IReadOnlyDictionary<string, string>? properties, CancellationToken cancellationToken)
    {
        if (!this.server.CheckOrigin(ctx))
            return;

        var hub = this.server.FindHub(hubName, ctx, this, x => x.GetSettings<HttpHubSettings>()?.AllowTunnel == true);
        if (hub == null)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        // the app's acceptor first: a request it refuses learns nothing more about the hub
        var accepted = await HttpHubServer.Accept(this.Host, this, hub, hubName ?? hub.Key, ctx, cancellationToken).ConfigureAwait(false);
        if (accepted == null)
            return;

        if (!ctx.Request.IsWebSocketRequest())
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            await ctx.Response.WriteTextAsync("A WebSocket upgrade is required");
            return;
        }

        var accept = new WebSocketAcceptOptions
        {
            MaxMessageLength = HttpHubServer.MaxMessageLength(this.serverOptions, this.protocolOptions),
            KeepAliveInterval = TimeSpan.FromSeconds(15)
        };
        await using var socket = await ctx.AcceptWebSocketAsync(accept);
        var remote = ctx.Connection.ConnectionId.ToString();
        PeerHostSession? session = null;
        var connection = new WebSocketPeerConnection(
            remote,
            new ServerFrames(socket),
            this.logger,
            HttpHubServer.CreateFileLimits(this.serverOptions, () => session),
            HttpHubServer.MaxMessageLength(this.serverOptions, this.protocolOptions),
            this.serverOptions.MaxQueuedBytes
        );
        // the acceptor's, then the app's own (AcceptAsync) over them - copied, so the app changing its dictionary later
        // changes nothing here
        var hostProperties = HubAcceptResult.Merge(accepted.HostProperties, properties is { Count: > 0 } ? new Dictionary<string, string>(properties) : null);
        session = new PeerHostSession(new SessionTransport(this, hub, ctx, hostProperties), connection);
        lock (this.sessions)
            this.sessions.Add(session);

        this.logger?.LogDebug("HTTP session {Id} from {Remote} for {Hub}", session.ConnectionId, remote, hub.Name);
        session.Start();

        // the WebSocket lives as long as this request does
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, cancellationToken);
        try
        {
            await connection.Completion.WaitAsync(ending.Token);
        }
        catch (OperationCanceledException)
        {
        }
        connection.Dispose();
    }


    public async Task Start(IReadOnlyList<IHubBinding> hubs, CancellationToken cancellationToken)
    {
        await this.server.Starting(cancellationToken).ConfigureAwait(false);
        lock (this.gate)
        {
            foreach (var hub in hubs)
                this.running.Add(hub);
        }

        await this.server.Readvertise(cancellationToken).ConfigureAwait(false);
        if (this.server.IsExternal)
            this.logger?.LogInformation("HTTP hosting {Hubs} on the app's own server", String.Join(", ", hubs.Select(x => x.Name)));
        else
            this.logger?.LogInformation("HTTP hosting {Hubs} on {Urls}", String.Join(", ", hubs.Select(x => x.Name)), String.Join(", ", this.server.Server.ListenUrls));
    }


    public async Task Stop(IReadOnlyList<IHubBinding> hubs, HubDisconnect disconnect)
    {
        // refuse new connections first, then tell everyone connected why they're going
        lock (this.gate)
        {
            foreach (var hub in hubs)
                this.running.Remove(hub);
        }

        await this.server.Readvertise(CancellationToken.None).ConfigureAwait(false);
        await StopSessions(this.Sessions, hubs, disconnect).ConfigureAwait(false);
        await this.server.Stopped().ConfigureAwait(false);
    }


    /// <summary>
    /// Disconnects the sessions of hubs that stopped - and closes those still waiting to hand-shake with one
    /// </summary>
    internal static async Task StopSessions(IReadOnlyList<PeerHostSession> sessions, IReadOnlyList<IHubBinding> hubs, HubDisconnect disconnect)
    {
        var stopping = sessions.Where(x => x.Binding != null && hubs.Contains(x.Binding)).ToList();
        await Task.WhenAll(stopping.Select(x => x.Binding!.Endpoint.Disconnect(x.ConnectionId, disconnect))).ConfigureAwait(false);

        foreach (var session in sessions.Where(x => x.Binding == null && x.PeerTransport is IHttpSessionTransport t && hubs.Contains(t.Requested)))
            session.Close();
    }


    public Task HostRenamed(CancellationToken cancellationToken) => this.server.Readvertise(cancellationToken);


    // ---- dynamic hubs ----

    object? IDynamicHubTransport.CreateSettings(DynamicHubDefinition definition)
    {
        var settings = definition.GetSettings<HttpHubSettings>() ?? new HttpHubSettings(null, false);
        this.server.CheckDynamicServiceType(settings.ServiceType);
        return settings;
    }


    /// <summary>
    /// Groups hubs by the mDNS service type they are advertised under: (service type, comma separated hub names)
    /// </summary>
    internal static IReadOnlyList<(string ServiceType, string Hubs)> GetAdvertisements(IEnumerable<IHubBinding> hubs, string defaultServiceType)
        => HttpHubServer
            .GetAdvertisements(hubs.Select(x => new AdvertisedHub(x.Key, x.GetSettings<HttpHubSettings>()?.ServiceType, false)), defaultServiceType)
            .Select(x => (x.ServiceType, x.WebSocketHubs))
            .ToList();


    /// <summary>
    /// What one HTTP session needs from the transport: the hub its URL named, and the request it came in on
    /// </summary>
    sealed class SessionTransport(HttpHostTransport http, IHubBinding hub, HttpContext context, IReadOnlyDictionary<string, string>? hostProperties) : IHttpSessionTransport
    {
        public IReadOnlyDictionary<string, string>? HostProperties => hostProperties;
        public IHubTransport HubTransport => http;
        public string ConnectionPrefix => HubConnection.HttpPrefix;
        public UniversalHubHost Host => http.Host;
        public UniversalServerOptions ServerOptions => http.ServerOptions;
        public ILogger? Logger => http.Logger;
        public IHubBinding Requested => hub;
        public object PendingScope => hub;

        // only the hub in the URL - the tunnel gate was applied to it
        public IHubBinding? FindRunning(string? key)
            => hub.Key.Equals(key, StringComparison.OrdinalIgnoreCase) && http.IsRunning(hub) ? hub : null;

        public object CreatePeer(IPeerConnection connection) => context;
        public object? GetFeature(object peer, Type type) => HttpHubServer.GetFeature(peer, type);
        public void Remove(PeerHostSession session) => http.Remove(session);
        public IEnumerable<PeerHostSession> Sessions => http.Sessions;
    }


    sealed class ServerFrames(WebSocket socket) : IWebSocketFrames
    {
        public ValueTask Send(ReadOnlyMemory<byte> message, CancellationToken cancellationToken) => socket.SendAsync(message, cancellationToken);

        public async ValueTask<byte[]?> Receive(CancellationToken cancellationToken)
        {
            while (true)
            {
                var message = await socket.ReceiveAsync(cancellationToken).ConfigureAwait(false);
                if (message == null)
                    return null;
                if (!message.IsText)
                    return message.Payload.ToArray();
            }
        }

        public async ValueTask Close(CancellationToken cancellationToken)
        {
            try
            {
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "closed", cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // already gone
            }
        }
    }
}


/// <summary>
/// An HTTP session's transport: the hub its URL named
/// </summary>
internal interface IHttpSessionTransport : IPeerHostTransport
{
    IHubBinding Requested { get; }
}
