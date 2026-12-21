using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Shiny.Net.HttpServer;
using Shiny.Net.HttpServer.Sse;

namespace Shiny.UniversalHubs;

/// <summary>
/// Serves hubs over HTTP without WebSockets, for clients behind proxies that strip WebSocket upgrades: the same hub session
/// as every other transport, over an event stream (<c>GET {BasePath}/{hub name}/sse</c>, Server-Sent Events) down and plain
/// POSTs up - so every message a client sends goes through the HttpServer's middleware and authentication. Shares the
/// HttpServer, its settings and its mDNS advertisements with <see cref="HttpHostTransport"/>. Added with
/// <c>hub.UseHttpSse(...)</c> (or <c>hub.UseHttp(..., serverSentEvents: true)</c> for both).
/// </summary>
public sealed class HttpSseHostTransport : IHubTransport, IDynamicHubTransport, IHttpHubTransport
{
    /// <summary>
    /// How often an idle event stream gets a comment, so proxies don't close it
    /// </summary>
    internal static TimeSpan KeepAliveInterval { get; set; } = TimeSpan.FromSeconds(15);

    internal const string LineEvent = "line";
    internal const string ContentType = "application/octet-stream";

    readonly HttpHubServer server;
    readonly UniversalServerOptions serverOptions;
    readonly HubProtocolOptions protocolOptions;
    readonly ILogger? logger;
    readonly object gate = new();
    readonly HashSet<IHubBinding> running = new();
    readonly HashSet<PeerHostSession> sessions = new();
    readonly ConcurrentDictionary<string, SseLine> lines = new(StringComparer.Ordinal);


    internal HttpSseHostTransport(
        HttpHubServer server,
        UniversalServerOptions serverOptions,
        HubProtocolOptions protocolOptions,
        ILogger<HttpSseHostTransport>? logger = null
    )
    {
        this.server = server;
        this.serverOptions = serverOptions;
        this.protocolOptions = protocolOptions;
        this.logger = logger;
    }


    public string DisplayName => "HTTP (SSE)";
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

    /// <summary>
    /// Lines with an open event stream
    /// </summary>
    internal int LineCount => this.lines.Count;

    IReadOnlyList<IHubBinding> IHttpHubTransport.RunningHubs
    {
        get
        {
            lock (this.gate)
                return this.running.ToList();
        }
    }

    string? IHttpHubTransport.ServiceTypeOf(IHubBinding hub) => hub.GetSettings<HttpSseHubSettings>()?.ServiceType;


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
    /// Ends every line's event stream without a goodbye, as a dropped connection would - for tests
    /// </summary>
    internal void DropLines()
    {
        foreach (var line in this.lines.Values)
            line.Stop();
    }


    int MaxMessageLength => HttpHubServer.MaxMessageLength(this.serverOptions, this.protocolOptions);

    IHubBinding? FindHub(string? key, HttpContext ctx) => this.server.FindHub(key, ctx, this, x => x.GetSettings<HttpSseHubSettings>()?.AllowTunnel == true);

    static string? RouteValue(HttpContext ctx, string name) => ctx.Request.RouteValues.TryGetValue(name, out var value) ? value?.ToString() : null;


    /// <summary>
    /// <c>GET {BasePath}/{hub}/sse</c>: opens a line - its event stream lives as long as this request, and carries the
    /// host's side of one hub session
    /// </summary>
    internal ValueTask Open(HttpContext ctx) => new(this.Serve(ctx, RouteValue(ctx, "hub"), null, CancellationToken.None));


    /// <summary>
    /// Serves a hub's event stream (opens a line) from a request on an HttpServer the app runs itself - after the app's own
    /// checks, at whatever path it routes: the counterpart of <see cref="HttpHostTransport.AcceptAsync"/> for clients that
    /// can't open a WebSocket (a proxy strips the upgrade, or a browser won't open one to a host whose certificate it was
    /// only told to accept for the page). Pair it with <see cref="HttpTransportOptions.ExternalServer"/> and the hub's
    /// <c>UseHttp(..., serverSentEvents: true)</c>, and route the line's POSTs and DELETEs (<c>{the same path}/{line}</c>,
    /// where the client sends them) to <see cref="PostAsync"/> and <see cref="HangUpAsync"/>. The returned task lasts as long
    /// as the event stream does - await it from the route's handler.
    /// <list type="bullet">
    /// <item>404 when no hub of that name is served without WebSockets (or the request came through a tunnel and the hub
    /// doesn't allow tunnels), then the acceptor, as <see cref="HttpHostTransport.AcceptAsync"/>.</item>
    /// <item><paramref name="properties"/> become the connection's <see cref="HubConnectedClient.HostProperties"/>, over the
    /// acceptor's, as <see cref="HttpHostTransport.AcceptAsync"/>'s do.</item>
    /// </list>
    /// </summary>
    /// <param name="context">The event stream's GET</param>
    /// <param name="hubName">The hub to connect it to - its name, as given to AddHub (case-insensitive)</param>
    /// <param name="properties">What the app knows about the client, for the hub to trust - null for nothing</param>
    /// <param name="cancellationToken">Ends the line (as the request aborting does)</param>
    public Task OpenAsync(HttpContext context, string hubName, IReadOnlyDictionary<string, string>? properties = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(hubName);
        return this.Serve(context, hubName, properties, cancellationToken);
    }


    /// <summary>
    /// A line's next frames from a request on the app's own server (<see cref="OpenAsync"/>): 204 once they're taken in, 404
    /// when there's no such line on that hub, 413 for a body over the largest message, 400 (and the line hung up) for one
    /// that isn't length-prefixed frames
    /// </summary>
    /// <param name="context">The POST</param>
    /// <param name="hubName">The hub the line was opened on</param>
    /// <param name="line">The line's id, as the client has it (the last segment of the URL it POSTs to)</param>
    public Task PostAsync(HttpContext context, string hubName, string line)
    {
        ArgumentNullException.ThrowIfNull(context);
        return this.Deliver(context, hubName, line).AsTask();
    }


    /// <summary>
    /// A line's client hanging up, from a request on the app's own server (<see cref="OpenAsync"/>): 204, or 404 when there's
    /// no such line on that hub
    /// </summary>
    public Task HangUpAsync(HttpContext context, string hubName, string line)
    {
        ArgumentNullException.ThrowIfNull(context);
        return this.HangUp(context, hubName, line).AsTask();
    }


    async Task Serve(HttpContext ctx, string? hubName, IReadOnlyDictionary<string, string>? properties, CancellationToken cancellationToken)
    {
        if (!this.server.CheckOrigin(ctx))
            return;

        var hub = this.FindHub(hubName, ctx);
        if (hub == null)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var accepted = await HttpHubServer.Accept(this.Host, this, hub, hubName ?? hub.Key, ctx, cancellationToken).ConfigureAwait(false);
        if (accepted == null)
            return;

        // the line lives as long as this request does, or until the app's token ends it
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, cancellationToken);
        var stream = await ServerSentEventStream.StartAsync(ctx, cancellationToken: ending.Token).ConfigureAwait(false);
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var line = new SseLine(id, hub, stream, ctx.User, ending.Token);
        this.lines[id] = line;
        try
        {
            await stream.SendAsync(ServerSentEvent.Named(LineEvent, id), ending.Token).ConfigureAwait(false);

            var remote = ctx.Connection.ConnectionId.ToString();
            PeerHostSession? session = null;
            var connection = new WebSocketPeerConnection(
                remote,
                line,
                this.logger,
                HttpHubServer.CreateFileLimits(this.serverOptions, () => session),
                this.MaxMessageLength,
                this.serverOptions.MaxQueuedBytes
            );
            // the acceptor's, then the app's own (OpenAsync) over them - copied, as AcceptAsync does
            var hostProperties = HubAcceptResult.Merge(accepted.HostProperties, properties is { Count: > 0 } ? new Dictionary<string, string>(properties) : null);
            session = new PeerHostSession(new SessionTransport(this, hub, ctx), connection, hostProperties);
            lock (this.sessions)
                this.sessions.Add(session);

            this.logger?.LogDebug("HTTP SSE session {Id} from {Remote} for {Hub}", session.ConnectionId, remote, hub.Name);
            session.Start();

            var keepAlive = line.KeepAlive(KeepAliveInterval);
            try
            {
                await connection.Completion.WaitAsync(ending.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            connection.Dispose();
            line.Stop();
            await keepAlive.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ending.IsCancellationRequested)
        {
            // the client went (or the app ended it) before its line was set up
        }
        finally
        {
            this.lines.TryRemove(new KeyValuePair<string, SseLine>(id, line));
            line.Stop();
        }
    }


    /// <summary>
    /// <c>POST {BasePath}/{hub}/sse/{line}</c>: the client's next frames, in order - each a big-endian u32 length and the
    /// frame. 204 once they're taken in.
    /// </summary>
    internal ValueTask Post(HttpContext ctx) => this.Deliver(ctx, RouteValue(ctx, "hub"), RouteValue(ctx, "line"));


    async ValueTask Deliver(HttpContext ctx, string? hubName, string? lineId)
    {
        if (this.FindLine(ctx, hubName, lineId) is not { } line)
            return;

        var max = this.MaxMessageLength + sizeof(uint);
        if (!ctx.Request.IsMaxBodySizeReadOnly)
            ctx.Request.MaxBodySize = max;
        if (ctx.Request.ContentLength > max)
        {
            ctx.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }

        byte[] body;
        try
        {
            body = await ReadBody(ctx.Request.Body, max, ctx.RequestAborted).ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            ctx.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }

        var frames = ReadFrames(body);
        if (frames == null)
        {
            this.logger?.LogWarning("Closing line {Line}: a POST that isn't length-prefixed frames", line.Id);
            line.HangUp();
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (!line.Deliver(frames))
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        ctx.Response.StatusCode = StatusCodes.Status204NoContent;
    }


    /// <summary>
    /// <c>DELETE {BasePath}/{hub}/sse/{line}</c>: the client hangs up
    /// </summary>
    internal ValueTask HangUp(HttpContext ctx) => this.HangUp(ctx, RouteValue(ctx, "hub"), RouteValue(ctx, "line"));


    ValueTask HangUp(HttpContext ctx, string? hubName, string? lineId)
    {
        if (this.FindLine(ctx, hubName, lineId) is { } line)
        {
            line.HangUp();
            ctx.Response.StatusCode = StatusCodes.Status204NoContent;
        }
        return ValueTask.CompletedTask;
    }


    /// <summary>
    /// The line a POST or DELETE names, on the hub its URL names - or the refusal written: 404 when there's no such line
    /// (or the hub isn't reachable this way), 403 when the line was opened by a signed-in user and this request isn't theirs
    /// </summary>
    SseLine? FindLine(HttpContext ctx, string? hubName, string? id)
    {
        if (!this.server.CheckOrigin(ctx))
            return null;

        var hub = this.FindHub(hubName, ctx);
        SseLine? line = null;
        if (hub != null && id != null && this.lines.TryGetValue(id, out var found) && ReferenceEquals(found.Hub, hub))
            line = found;

        if (line == null)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return null;
        }
        if (!line.IsUser(ctx.User))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return null;
        }
        return line;
    }


    static async Task<byte[]> ReadBody(Stream body, int max, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await body.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > max)
                throw new InvalidDataException("The body is too large");

            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }


    /// <summary>
    /// The frames in a POST body - null when it isn't a whole number of length-prefixed, non-empty frames
    /// </summary>
    internal static List<byte[]>? ReadFrames(ReadOnlySpan<byte> body)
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
            this.logger?.LogInformation("HTTP SSE hosting {Hubs} on the app's own server", String.Join(", ", hubs.Select(x => x.Name)));
        else
            this.logger?.LogInformation("HTTP SSE hosting {Hubs} on {Urls}", String.Join(", ", hubs.Select(x => x.Name)), String.Join(", ", this.server.Server.ListenUrls));
    }


    public async Task Stop(IReadOnlyList<IHubBinding> hubs, HubDisconnect disconnect)
    {
        lock (this.gate)
        {
            foreach (var hub in hubs)
                this.running.Remove(hub);
        }

        await this.server.Readvertise(CancellationToken.None).ConfigureAwait(false);
        await HttpHostTransport.StopSessions(this.Sessions, hubs, disconnect).ConfigureAwait(false);
        await this.server.Stopped().ConfigureAwait(false);
    }


    public Task HostRenamed(CancellationToken cancellationToken) => this.server.Readvertise(cancellationToken);


    object? IDynamicHubTransport.CreateSettings(DynamicHubDefinition definition)
    {
        var settings = definition.GetSettings<HttpSseHubSettings>() ?? new HttpSseHubSettings(null, false);
        this.server.CheckDynamicServiceType(settings.ServiceType);
        return settings;
    }


    sealed class SessionTransport(HttpSseHostTransport http, IHubBinding hub, HttpContext context) : IHttpSessionTransport
    {
        public IHubTransport HubTransport => http;
        public string ConnectionPrefix => HubConnection.HttpSsePrefix;
        public UniversalHubHost Host => http.Host;
        public UniversalServerOptions ServerOptions => http.ServerOptions;
        public ILogger? Logger => http.Logger;
        public IHubBinding Requested => hub;
        public object PendingScope => hub;

        public IHubBinding? FindRunning(string? key)
            => hub.Key.Equals(key, StringComparison.OrdinalIgnoreCase) && http.IsRunning(hub) ? hub : null;

        public object CreatePeer(IPeerConnection connection) => context;
        public object? GetFeature(object peer, Type type) => HttpHubServer.GetFeature(peer, type);
        public void Remove(PeerHostSession session) => http.Remove(session);
        public IEnumerable<PeerHostSession> Sessions => http.Sessions;
    }


    /// <summary>
    /// One client's line: the event stream it reads (the host's frames, base64, one per event) and the frames its POSTs
    /// bring in, as the message pipe under a <see cref="WebSocketPeerConnection"/>
    /// </summary>
    internal sealed class SseLine(string id, IHubBinding hub, ServerSentEventStream stream, ClaimsPrincipal user, CancellationToken requestAborted) : IWebSocketFrames
    {
        readonly Channel<byte[]> incoming = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
        readonly CancellationTokenSource stopped = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        readonly string? userName = user.Identity?.IsAuthenticated == true ? user.Identity.Name ?? String.Empty : null;

        public string Id => id;
        public IHubBinding Hub => hub;


        /// <summary>
        /// Whether a request may use this line: any request when it was opened anonymously, otherwise only the same user's
        /// </summary>
        public bool IsUser(ClaimsPrincipal requester)
            => this.userName == null || (requester.Identity?.IsAuthenticated == true && String.Equals(requester.Identity.Name ?? String.Empty, this.userName, StringComparison.Ordinal));


        /// <summary>
        /// Takes in a POST's frames - false when the line has hung up
        /// </summary>
        public bool Deliver(IReadOnlyList<byte[]> frames)
        {
            var all = true;
            foreach (var frame in frames)
                all = this.incoming.Writer.TryWrite(frame) && all;

            return all;
        }


        public void HangUp() => this.incoming.Writer.TryComplete();


        public void Stop()
        {
            this.incoming.Writer.TryComplete();
            try
            {
                this.stopped.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }


        /// <summary>
        /// A comment every <paramref name="interval"/> until the line stops
        /// </summary>
        public async Task KeepAlive(TimeSpan interval)
        {
            try
            {
                while (!this.stopped.IsCancellationRequested)
                {
                    await Task.Delay(interval, this.stopped.Token).ConfigureAwait(false);
                    await stream.SendHeartbeatAsync(this.stopped.Token).ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // stopped, or the stream is gone - the session sees that itself
            }
        }


        public ValueTask Send(ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
        {
            if (this.stopped.IsCancellationRequested)
                throw new HubDisconnectedException("The event stream has closed");

            return stream.SendAsync(Convert.ToBase64String(message.Span), cancellationToken);
        }


        public async ValueTask<byte[]?> Receive(CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, this.stopped.Token);
            try
            {
                return await this.incoming.Reader.WaitToReadAsync(linked.Token).ConfigureAwait(false) && this.incoming.Reader.TryRead(out var frame)
                    ? frame
                    : null;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // the event stream ended: the client is gone
                return null;
            }
        }


        // the event stream ends when the request that holds it returns - once the connection completes
        public ValueTask Close(CancellationToken cancellationToken)
        {
            this.incoming.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
