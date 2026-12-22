using System.Buffers;
using System.Net.WebSockets;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs;

/// <summary>
/// Serves hubs on ASP.NET Core: a WebSocket per hub connection at <c>{base path}/{hub name}</c>, carrying the same hub
/// session every peer-link transport does, behind the app's own middleware, authentication and authorization. Added with
/// <c>hub.UseAspNetCore()</c> and routed with <c>app.MapUniversalHubs()</c>.
/// </summary>
public sealed class AspNetCoreHostTransport : IHubTransport, IDynamicHubTransport
{
    readonly AspNetCoreHubServer server;
    readonly AspNetCoreHubs hubs = new();


    internal AspNetCoreHostTransport(AspNetCoreHubServer server) => this.server = server;


    // the wire is HTTP's, as its clients call it - the type tells the two hosts apart
    public string DisplayName => "HTTP";
    public bool IsSupported => true;
    public bool IsRunning(IHubBinding hub) => this.hubs.IsRunning(hub);

    public Task Start(IReadOnlyList<IHubBinding> hubs, CancellationToken cancellationToken)
    {
        this.hubs.Start(hubs);
        this.server.Logger?.LogInformation("ASP.NET Core hosting {Hubs}", String.Join(", ", hubs.Select(x => x.Name)));
        return Task.CompletedTask;
    }

    public Task Stop(IReadOnlyList<IHubBinding> hubs, HubDisconnect disconnect) => this.hubs.Stop(hubs, disconnect);

    object? IDynamicHubTransport.CreateSettings(DynamicHubDefinition definition) => null;


    /// <summary>
    /// Serves a hub's WebSocket from a request the app routed itself - after its own checks, at whatever path it likes.
    /// <see cref="AspNetCoreHubExtensions.MapUniversalHubs"/> does this for <c>{base path}/{hub}</c>. The returned task lasts
    /// as long as the WebSocket does: await it from the endpoint.
    /// <list type="bullet">
    /// <item>403 for a web page from an origin that isn't allowed, 404 when no hub of that name is served on ASP.NET Core,
    /// then the app's acceptor (403, or 401 when it couldn't tell who it is), then 400 when the request isn't a WebSocket
    /// upgrade. A hub that isn't running is refused in the handshake.</item>
    /// <item><paramref name="properties"/> become the connection's <see cref="HubConnectedClient.HostProperties"/>, over
    /// the acceptor's: values the client can't forge, seen by ValidateClient, GetUserId and OnConnectedAsync.</item>
    /// </list>
    /// </summary>
    public Task AcceptAsync(HttpContext context, string hubName, IReadOnlyDictionary<string, string>? properties = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(hubName);
        return this.Serve(context, hubName, properties, cancellationToken);
    }


    internal async Task Serve(HttpContext ctx, string? hubName, IReadOnlyDictionary<string, string>? properties, CancellationToken cancellationToken)
    {
        if (!this.server.CheckOrigin(ctx))
            return;

        var hub = this.server.FindHub(hubName, this);
        if (hub == null)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        // the app's acceptor first: a request it refuses learns nothing more about the hub
        var accepted = await this.server.Accept(this, hub, hubName ?? hub.Key, ctx, cancellationToken).ConfigureAwait(false);
        if (accepted == null)
            return;

        if (!ctx.WebSockets.IsWebSocketRequest)
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            await ctx.Response.WriteAsync("A WebSocket upgrade is required", cancellationToken).ConfigureAwait(false);
            return;
        }

        using var socket = await ctx.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext { KeepAliveInterval = this.server.Options.KeepAliveInterval }).ConfigureAwait(false);
        var remote = ctx.Connection.Id;
        var connection = new WebSocketPeerConnection(
            remote,
            new SocketFrames(socket, this.server.MaxMessageLength),
            this.server.Logger,
            this.server.MaxMessageLength,
            this.server.ServerOptions.MaxQueuedBytes,
            isEncrypted: ctx.Request.IsHttps,
            metrics: this.server.Host.Metrics
        );
        var hostProperties = HubAcceptResult.Merge(accepted.HostProperties, properties is { Count: > 0 } ? new Dictionary<string, string>(properties) : null);
        var session = new PeerHostSession(new AspNetCoreSession(this, this.hubs, this.server, hub, ctx, HubConnection.AspNetCorePrefix), connection, hostProperties);
        this.hubs.Add(session);
        this.server.Logger?.LogDebug("ASP.NET Core session {Id} from {Remote} for {Hub}", session.ConnectionId, remote, hub.Name);
        session.Start();

        // the WebSocket lives as long as this request does
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, cancellationToken);
        try
        {
            await connection.Completion.WaitAsync(ending.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        connection.Dispose();
    }


    /// <summary>
    /// An ASP.NET Core WebSocket as the message pipe under a <see cref="WebSocketPeerConnection"/>: one binary message per
    /// frame, none past the largest message
    /// </summary>
    internal sealed class SocketFrames(WebSocket socket, int maxMessageLength) : IWebSocketFrames
    {
        // one sender at a time, whatever the connection does
        readonly SemaphoreSlim sending = new(1, 1);


        public async ValueTask Send(ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
        {
            await this.sending.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await socket.SendAsync(message, WebSocketMessageType.Binary, true, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                this.sending.Release();
            }
        }


        public async ValueTask<byte[]?> Receive(CancellationToken cancellationToken)
        {
            var buffer = new ArrayBufferWriter<byte>(16 * 1024);
            byte[]? frame = null;
            var reading = true;
            while (reading)
            {
                ValueWebSocketReceiveResult result;
                try
                {
                    result = await socket.ReceiveAsync(buffer.GetMemory(16 * 1024), cancellationToken).ConfigureAwait(false);
                }
                catch (WebSocketException)
                {
                    return null;
                }

                if (result.MessageType == WebSocketMessageType.Close)
                    return null;

                buffer.Advance(result.Count);
                // never more of one message than the largest there may be
                if (buffer.WrittenCount > maxMessageLength)
                {
                    await this.CloseWith(WebSocketCloseStatus.MessageTooBig, cancellationToken).ConfigureAwait(false);
                    return null;
                }

                if (result.EndOfMessage)
                {
                    // text isn't part of the wire: skipped, as the other HTTP host does
                    if (result.MessageType == WebSocketMessageType.Binary)
                    {
                        frame = buffer.WrittenSpan.ToArray();
                        reading = false;
                    }
                    else
                    {
                        buffer.Clear();
                    }
                }
            }
            return frame;
        }


        public ValueTask Close(CancellationToken cancellationToken) => this.CloseWith(WebSocketCloseStatus.NormalClosure, cancellationToken);


        async ValueTask CloseWith(WebSocketCloseStatus status, CancellationToken cancellationToken)
        {
            try
            {
                await socket.CloseOutputAsync(status, "closed", cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // already gone
            }
        }
    }
}


/// <summary>
/// What both ASP.NET Core transports share: the app's settings, the host, the acceptor, the origin rule
/// </summary>
internal sealed class AspNetCoreHubServer(
    IServiceProvider services,
    AspNetCoreHubOptions options,
    UniversalServerOptions serverOptions,
    HubProtocolOptions protocolOptions,
    ILoggerFactory? loggerFactory
)
{
    public AspNetCoreHubOptions Options => options;
    public UniversalServerOptions ServerOptions => serverOptions;
    public UniversalHubHost Host => services.GetRequiredService<UniversalHubHost>();
    public ILogger? Logger { get; } = loggerFactory?.CreateLogger("Shiny.UniversalHubs.AspNetCore");

    /// <summary>
    /// The largest message either side sends: a full payload or a lane's chunk, with the peer-link framing
    /// </summary>
    public int MaxMessageLength { get; } = Math.Max(protocolOptions.MaxPayloadSize, WebSocketPeerConnection.FileChunkSize) + 64 * 1024;


    /// <summary>
    /// Whether the page this request came from may use the hubs - answers 403 when not
    /// </summary>
    public bool CheckOrigin(HttpContext ctx)
    {
        if (HubWebOrigins.IsAllowed(options.AnyOrigin, options.Origins, ctx.Request.Headers.Origin.ToString(), ctx.Request.Host.Value, ctx.Request.IsHttps))
            return true;

        this.Logger?.LogWarning("Refused a web page from {Origin} - allow it with AspNetCoreHubOptions.AllowedOrigins", ctx.Request.Headers.Origin.ToString());
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        return false;
    }


    /// <summary>
    /// The hub named <paramref name="key"/>, served over <paramref name="transport"/> - null when there's none
    /// </summary>
    public IHubBinding? FindHub(string? key, IHubTransport transport)
        => this.Host.FindByKey(key) is { } hub && hub.UsesTransport(transport) ? hub : null;


    /// <summary>
    /// Asks the app's acceptor about a request before it becomes a session, with the request as its evidence. Refused, the
    /// request is answered (403, or 401 when the acceptor couldn't tell who it is) and null comes back.
    /// </summary>
    public async Task<HubAcceptResult?> Accept(IHubTransport transport, IHubBinding hub, string hubName, HttpContext ctx, CancellationToken cancellationToken)
    {
        if (!this.Host.Acceptance.Enabled)
            return HubAcceptResult.Accepted;

        using var ending = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, cancellationToken);
        var result = await this.Host.Acceptance.Accept(
            new HubAcceptContext(transport, ctx.Connection.Id)
            {
                Hub = hub,
                HubName = hubName,
                RemoteName = ctx.Connection.RemoteIpAddress?.ToString(),
                Evidence = ctx
            },
            ending.Token
        ).ConfigureAwait(false);

        if (result.IsAccepted)
            return result;

        ctx.Response.StatusCode = result.IsUnauthenticated ? StatusCodes.Status401Unauthorized : StatusCodes.Status403Forbidden;
        if (result.Reason != null)
            await ctx.Response.WriteAsync(result.Reason, cancellationToken).ConfigureAwait(false);
        return null;
    }
}


/// <summary>
/// One transport's running hubs and open sessions
/// </summary>
internal sealed class AspNetCoreHubs
{
    readonly HashSet<IHubBinding> running = new();
    readonly HashSet<PeerHostSession> sessions = new();


    public bool IsRunning(IHubBinding hub)
    {
        lock (this.running)
            return this.running.Contains(hub);
    }


    public void Start(IReadOnlyList<IHubBinding> hubs)
    {
        lock (this.running)
            this.running.UnionWith(hubs);
    }


    public async Task Stop(IReadOnlyList<IHubBinding> hubs, HubDisconnect disconnect)
    {
        // refuse new connections first, then tell everyone connected why they're going
        lock (this.running)
            this.running.ExceptWith(hubs);

        var sessions = this.Sessions;
        var stopping = sessions.Where(x => x.Binding != null && hubs.Contains(x.Binding)).ToList();
        await Task.WhenAll(stopping.Select(x => x.Binding!.Endpoint.Disconnect(x.ConnectionId, disconnect))).ConfigureAwait(false);

        // and those still waiting to hand-shake with one
        foreach (var session in sessions.Where(x => x.Binding == null && x.PeerTransport is AspNetCoreSession s && hubs.Contains(s.Requested)))
            session.Close();
    }


    public IReadOnlyList<PeerHostSession> Sessions
    {
        get
        {
            lock (this.sessions)
                return this.sessions.ToList();
        }
    }

    public void Add(PeerHostSession session)
    {
        lock (this.sessions)
            this.sessions.Add(session);
    }

    public void Remove(PeerHostSession session)
    {
        lock (this.sessions)
            this.sessions.Remove(session);
    }
}


/// <summary>
/// What one ASP.NET Core session needs from its transport: the hub its URL named, and the request it came in on
/// </summary>
internal sealed class AspNetCoreSession(
    IHubTransport transport,
    AspNetCoreHubs hubs,
    AspNetCoreHubServer server,
    IHubBinding hub,
    HttpContext context,
    string prefix
) : IPeerHostTransport
{
    public IHubTransport HubTransport => transport;
    public string ConnectionPrefix => prefix;
    public UniversalHubHost Host => server.Host;
    public UniversalServerOptions ServerOptions => server.ServerOptions;
    public ILogger? Logger => server.Logger;
    public IHubBinding Requested => hub;
    public object PendingScope => hub;

    // only the hub in the URL
    public IHubBinding? FindRunning(string? key)
        => hub.Key.Equals(key, StringComparison.OrdinalIgnoreCase) && hubs.IsRunning(hub) ? hub : null;

    public object CreatePeer(IPeerConnection connection) => context;

    // the request's user, for HubConnection.Get<ClaimsPrincipal>() and signing in
    public object? GetFeature(object peer, Type type)
        => peer is HttpContext ctx && type.IsInstanceOfType(ctx.User) ? ctx.User : null;

    public void Remove(PeerHostSession session) => hubs.Remove(session);
    public IEnumerable<PeerHostSession> Sessions => hubs.Sessions;
}
