using System.Net;
using System.Net.WebSockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shiny.Net.HttpServer.Discovery;

namespace Shiny.UniversalHubs;

public static class HttpHubClientExtensions
{
    /// <summary>
    /// Reaches the hub over HTTP: hosts found over mDNS, or an address you have (<see cref="HttpHubHost.FromUrl"/>). With
    /// <see cref="HttpClientTransportOptions.FallbackToServerSentEvents"/>, HTTP without WebSockets is added right after it
    /// (<see cref="UseHttpSse"/>, with the same settings), for hosts behind proxies that strip WebSocket upgrades.
    /// </summary>
    /// <param name="mdnsServiceType">The mDNS service type to browse - the one the host gave the hub's UseHttp. Null for the default.</param>
    /// <param name="configure">Timeouts, the HTTP stack, and the Server-Sent Events fallback</param>
    public static UniversalHubClientOptions UseHttp(this UniversalHubClientOptions options, string? mdnsServiceType = null, Action<HttpClientTransportOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var http = CreateOptions(mdnsServiceType, configure);

        options.UseTransport(
            sp => new HttpClientTransport(
                http,
                // resolved on first discovery, so connecting to a known host needs no mDNS stack
                () => sp.GetService<IHttpServerLocator>(),
                sp.GetService<ILoggerFactory>(),
                sp
            ),
            services => services.AddHttpServerLocator()
        );
        return http.FallbackToServerSentEvents ? AddSse(options, http) : options;
    }


    /// <summary>
    /// Reaches the hub over HTTP without WebSockets - an event stream (Server-Sent Events) down and POSTs up - for hosts
    /// that serve it (<c>hub.UseHttpSse()</c>), found over mDNS or by address (<see cref="HttpHubHost.FromUrl"/>). Works
    /// through proxies that strip WebSocket upgrades. For a WebSocket first and this as its fallback, use
    /// <c>UseHttp(..., h =&gt; h.FallbackToServerSentEvents = true)</c>.
    /// </summary>
    /// <param name="mdnsServiceType">The mDNS service type to browse - the one the host gave the hub's UseHttpSse. Null for the default.</param>
    /// <param name="configure">Timeouts, and the HTTP stack</param>
    public static UniversalHubClientOptions UseHttpSse(this UniversalHubClientOptions options, string? mdnsServiceType = null, Action<HttpClientTransportOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        return AddSse(options, CreateOptions(mdnsServiceType, configure));
    }


    /// <summary>
    /// Hosts and connects over HTTP, finding each other over mDNS on the local network
    /// </summary>
    /// <param name="mdnsServiceType"><c>_{name}._tcp</c> unless given - iOS apps list it in NSBonjourServices</param>
    /// <param name="configure">Timeouts and the HTTP stack, for connecting</param>
    public static T UseHttp<T>(this T builder, string? mdnsServiceType = null, Action<HttpClientTransportOptions>? configure = null) where T : class, ITwoWayTransportBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        var type = mdnsServiceType ?? $"_{builder.Name}._tcp";
        UniversalHubProtocol.ValidateServiceType(type);
        builder.AddTransport(hub => hub.UseHttp(type), client => client.UseHttp(type, configure));
        return builder;
    }


    static UniversalHubClientOptions AddSse(UniversalHubClientOptions options, HttpClientTransportOptions http)
        => options.UseTransport(
            sp => new HttpSseClientTransport(
                http,
                () => sp.GetService<IHttpServerLocator>(),
                sp.GetService<ILoggerFactory>(),
                sp
            ),
            services => services.AddHttpServerLocator()
        );


    // what a timer can wait for, with room for the host's heartbeat on top
    static readonly TimeSpan MaxKeepAlive = TimeSpan.FromDays(24);

    static bool IsKeepAlive(TimeSpan value)
        => value == Timeout.InfiniteTimeSpan || (value > TimeSpan.Zero && value <= MaxKeepAlive);


    static HttpClientTransportOptions CreateOptions(string? mdnsServiceType, Action<HttpClientTransportOptions>? configure)
    {
        if (mdnsServiceType != null)
            UniversalHubProtocol.ValidateServiceType(mdnsServiceType);

        var http = new HttpClientTransportOptions { ServiceType = mdnsServiceType ?? UniversalHubProtocol.ServiceType };
        configure?.Invoke(http);
        if (!IsKeepAlive(http.KeepAliveInterval))
            throw new ArgumentException($"KeepAliveInterval must be positive and at most {MaxKeepAlive.TotalDays} days, or Timeout.InfiniteTimeSpan", nameof(configure));
        if (!IsKeepAlive(http.KeepAliveTimeout))
            throw new ArgumentException($"KeepAliveTimeout must be positive and at most {MaxKeepAlive.TotalDays} days, or Timeout.InfiniteTimeSpan", nameof(configure));
        return http;
    }
}


/// <summary>
/// How a hub client connects over HTTP - with or without WebSockets
/// </summary>
public sealed class HttpClientTransportOptions
{
    /// <summary>
    /// The mDNS service type browsed for - the hub's own, as the host set it with UseHttp
    /// </summary>
    public string ServiceType { get; internal set; } = UniversalHubProtocol.ServiceType;

    /// <summary>
    /// How long one address gets to answer before the next address (or the next transport) is tried
    /// </summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(6);

    /// <summary>
    /// When none of a discovered host's addresses answer, how long to spend looking it up again over mDNS - a host that
    /// restarted (or was killed without a goodbye) is on a new port. Zero turns this off.
    /// </summary>
    public TimeSpan RediscoverTimeout { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// The HTTP stack - tests swap in an in-memory handler
    /// </summary>
    public Func<HttpMessageHandler>? MessageHandlerFactory { get; set; }

    /// <summary>
    /// The largest message taken from a host - it must hold the host's largest payload (its MaxPayloadSize)
    /// with some framing. A larger message closes the connection. Never less than the client's own MaxPayloadSize
    /// plus 64 KB.
    /// </summary>
    public int MaxMessageSize { get; set; } = 4 * 1024 * 1024;

    /// <summary>
    /// Set on <c>UseHttp</c>: also reach the hub without WebSockets (<see cref="HttpSseClientTransport"/>), with these same
    /// settings, as the next transport after the WebSocket - when a host's WebSocket doesn't answer (a proxy strips the
    /// upgrade), the connect falls back to its event stream. The host serves it with <c>hub.UseHttp(..., serverSentEvents: true)</c>.
    /// </summary>
    public bool FallbackToServerSentEvents { get; set; }

    /// <summary>
    /// Ask for WebSockets over HTTP/2 (RFC 8441): every hub connection to one host is then a stream on one shared TCP
    /// connection, rather than a connection each. Over https it is negotiated, and a host without it is reached over
    /// HTTP/1.1. Over plain http, HTTP/2 needs a host that speaks it without TLS (Kestrel with only HTTP/2 on that
    /// endpoint): it is tried first, and a host that doesn't take it is reached over HTTP/1.1 from then on. Hosts on
    /// ASP.NET Core (Shiny.UniversalHubs.AspNetCore) take it; Shiny.Net.HttpServer's take HTTP/1.1. A browser picks for
    /// itself, so it is ignored there. With <see cref="MessageHandlerFactory"/>, one handler from it serves all of this
    /// hub client's sockets.
    /// </summary>
    public bool Http2 { get; set; }

    /// <summary>
    /// How long the link may be quiet before the client asks the host to answer - over a WebSocket or an event stream,
    /// and in a browser too. A WebSocket is also pinged this often (not in a browser), so proxies keep it open. At most
    /// 24 days; Timeout.InfiniteTimeSpan for neither (and then no <see cref="KeepAliveTimeout"/> either).
    /// </summary>
    public TimeSpan KeepAliveInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How long, once the client has asked, the host may stay silent before the link is given up for dead - a host that
    /// lost power, or a network that went away without closing anything. The client then resumes, or reports
    /// Disconnected, instead of looking connected until TCP gives up minutes later. Anything the host sends counts, so a
    /// busy link is never given up for an answer stuck behind its data. At most 24 days; Timeout.InfiniteTimeSpan turns
    /// it off.
    /// </summary>
    public TimeSpan KeepAliveTimeout { get; set; } = TimeSpan.FromSeconds(20);

    internal PeerLiveness? Liveness => this.KeepAliveInterval == Timeout.InfiniteTimeSpan || this.KeepAliveTimeout == Timeout.InfiniteTimeSpan
        ? null
        : new PeerLiveness(this.KeepAliveInterval, this.KeepAliveTimeout);
}


/// <summary>
/// Hosts you have the address of rather than discovered
/// </summary>
public static class HttpHubHost
{
    /// <summary>
    /// A host you have the address of - a tunnel's public URL, a typed address, a QR code. Pass it to
    /// <see cref="IUniversalHubClient{TContract}.Connect"/>; it is reached over HTTP only - its WebSocket, then its event
    /// stream when the client has <see cref="HttpSseClientTransport"/> too.
    /// </summary>
    /// <param name="serverUrl">The server's address, eg. <c>https://abc.a.pinggy.link</c> or <c>http://192.168.1.20:5000</c></param>
    /// <param name="basePath">The server's base path - the host's HttpTransportOptions.BasePath, <c>/hubs</c> unless it was changed</param>
    public static HubHostInfo FromUrl(Uri serverUrl, string basePath = UniversalHubProtocol.DefaultBasePath)
    {
        ArgumentNullException.ThrowIfNull(serverUrl);
        if (!serverUrl.IsAbsoluteUri || (serverUrl.Scheme != Uri.UriSchemeHttp && serverUrl.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("An absolute http or https address is required", nameof(serverUrl));

        var root = serverUrl.GetLeftPart(UriPartial.Authority);
        var baseAddress = new Uri(root + UniversalHubProtocol.NormalizeBasePath(basePath));
        var server = new DiscoveredHttpServer(serverUrl.Host, baseAddress, [], serverUrl.Port, new Dictionary<string, string>());
        var endpoint = new HttpHubEndpoint(server);
        IReadOnlyList<Type> order = [typeof(HttpClientTransport), typeof(HttpSseClientTransport)];
        return new HubHostInfo(root, serverUrl.Host, null)
            .With(typeof(HttpClientTransport), endpoint, order)
            .With(typeof(HttpSseClientTransport), endpoint, order);
    }
}


/// <summary>
/// A host seen over mDNS, or given by address (<see cref="HttpHubHost.FromUrl"/>) - by both HTTP client transports
/// </summary>
public sealed record HttpHubEndpoint(DiscoveredHttpServer Server) : HubEndpoint;


/// <summary>
/// A hub client's HTTP side: browses mDNS for hosts listing the hub, and connects to its WebSocket. Added with
/// <c>o.UseHttp(...)</c>.
/// </summary>
public sealed class HttpClientTransport : IHubClientTransport
{
    readonly HttpClientTransportOptions options;
    readonly ILogger? logger;
    readonly HttpHubDialer dialer;
    readonly HubMetrics metrics;


    internal HttpClientTransport(HttpClientTransportOptions options, Func<IHttpServerLocator?> locator, ILoggerFactory? loggerFactory, IServiceProvider? services = null)
    {
        this.options = options;
        this.logger = loggerFactory?.CreateLogger<HttpClientTransport>();
        this.metrics = HubMetrics.From(services);
        this.dialer = new HttpHubDialer(this.DisplayName, UniversalHubProtocol.TxtHubs, options, new(locator), loggerFactory, services, this.logger, this.Open);
    }


    public string DisplayName => "HTTP";
    public bool IsSupported => true;

    public IObservable<HubHostSighting> Discover(HubClientContext client) => this.dialer.Discover(client);

    public Task Connect(HubClientContext client, HubHostInfo host, CancellationToken cancellationToken) => this.dialer.Connect(client, host, cancellationToken);


    async Task<IPeerConnection> Open(Uri hubUri, int maxMessageSize, CancellationToken cancellationToken)
    {
        var uri = ToWebSocket(hubUri);
        var socket = new ClientWebSocket();
        // a browser's WebSocket (Blazor WebAssembly) has no keep-alive setting - it throws. The pings keep proxies and NATs
        // from closing an idle socket; whether the host is still there is the peer link's to tell (Liveness), since a pong
        // can wait behind whatever the host is sending.
        if (!OperatingSystem.IsBrowser())
            socket.Options.KeepAliveInterval = this.options.KeepAliveInterval;

        // the transport's HTTP stack when it has a custom one (tests); for HTTP/2, the one every hub client shares, so their
        // sockets share its connections; otherwise the WebSocket's own sockets, or the browser's
        var http2 = this.options.Http2 && !OperatingSystem.IsBrowser() && !HttpHubSockets.NoHttp2(uri);
        var factory = this.options.MessageHandlerFactory;
        // over HTTP/2, one invoker for all of this transport's sockets, so they share connections
        var owned = factory != null && !http2 ? new HttpMessageInvoker(factory()) : null;
        var invoker = owned ?? (http2 ? this.SharedInvoker() : null);
        if (http2)
        {
            socket.Options.HttpVersion = HttpVersion.Version20;
            // over TLS the server says what it speaks; without TLS asking is all there is
            socket.Options.HttpVersionPolicy = uri.Scheme == "wss" ? HttpVersionPolicy.RequestVersionOrLower : HttpVersionPolicy.RequestVersionExact;
        }
        try
        {
            if (invoker == null)
                await socket.ConnectAsync(uri, cancellationToken).ConfigureAwait(false);
            else
                await socket.ConnectAsync(uri, invoker, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (http2 && !cancellationToken.IsCancellationRequested && !HttpHubSockets.IsUnreachable(ex))
        {
            // not over HTTP/2 here: HTTP/1.1, now and from now on
            socket.Dispose();
            owned?.Dispose();
            this.logger?.LogDebug(ex, "{Uri} took no WebSocket over HTTP/2 - using HTTP/1.1", uri);
            HttpHubSockets.MarkNoHttp2(uri);
            return await this.Open(hubUri, maxMessageSize, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            socket.Dispose();
            owned?.Dispose();
            throw new HubException($"Could not connect to {uri}: {ex.Message}", ex);
        }
        // the shared invoker outlives the socket
        return new WebSocketPeerConnection(uri.Authority, new ClientFrames(socket, owned, maxMessageSize, this.logger), this.logger, maxMessageSize: maxMessageSize, isEncrypted: HttpHubDialer.IsPrivate(uri), metrics: this.metrics, liveness: this.options.Liveness);
    }


    HttpMessageInvoker? http2Invoker;

    // the app's own HTTP stack (MessageHandlerFactory) made once, or the one every hub client shares
    HttpMessageInvoker SharedInvoker()
    {
        if (OperatingSystem.IsBrowser())
            throw new PlatformNotSupportedException();

        if (this.options.MessageHandlerFactory is not { } factory)
            return HttpHubSockets.Shared;

        if (Volatile.Read(ref this.http2Invoker) is { } existing)
            return existing;

        var created = new HttpMessageInvoker(factory());
        var won = Interlocked.CompareExchange(ref this.http2Invoker, created, null);
        if (won != null)
            created.Dispose();
        return won ?? created;
    }


    /// <summary>
    /// Hubs are WebSockets: http becomes ws, https wss
    /// </summary>
    static Uri ToWebSocket(Uri uri) => new UriBuilder(uri) { Scheme = uri.Scheme == Uri.UriSchemeHttps ? "wss" : "ws" }.Uri;


    internal static IEnumerable<IPAddress?> Addresses(DiscoveredHttpServer server) => HttpHubDialer.Addresses(server);

    internal static bool IsNewAnswer(DiscoveredHttpServer stale, DiscoveredHttpServer fresh) => HttpHubDialer.IsNewAnswer(stale, fresh);


    /// <summary>
    /// The client's WebSocket - one reader, so one receive buffer. A message over the limit closes the socket
    /// (MessageTooBig) rather than piling up in memory.
    /// </summary>
    internal sealed class ClientFrames(WebSocket socket, HttpMessageInvoker? invoker, int maxMessageSize, ILogger? logger) : IWebSocketFrames
    {
        readonly byte[] buffer = new byte[64 * 1024];


        public ValueTask Send(ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
            => socket.SendAsync(message, WebSocketMessageType.Binary, true, cancellationToken);


        public async ValueTask<byte[]?> Receive(CancellationToken cancellationToken)
        {
            MemoryStream? message = null;
            try
            {
                while (true)
                {
                    var result = await socket.ReceiveAsync(this.buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                        return null;

                    if ((message?.Length ?? 0) + result.Count > maxMessageSize)
                    {
                        logger?.LogWarning("The host sent a WebSocket message over {Max} bytes - closing", maxMessageSize);
                        await this.CloseTooBig().ConfigureAwait(false);
                        return null;
                    }

                    if (result.EndOfMessage && message == null)
                    {
                        // the whole message in one read - the usual case; text isn't part of the protocol, so it's skipped
                        if (result.MessageType == WebSocketMessageType.Binary)
                            return this.buffer.AsSpan(0, result.Count).ToArray();
                    }
                    else
                    {
                        message ??= new MemoryStream();
                        message.Write(this.buffer, 0, result.Count);
                        if (result.EndOfMessage)
                        {
                            if (result.MessageType == WebSocketMessageType.Binary)
                                return message.ToArray();

                            message.SetLength(0);
                        }
                    }
                }
            }
            finally
            {
                message?.Dispose();
            }
        }


        async Task CloseTooBig()
        {
            try
            {
                using var timeout = new CancellationTokenSource(WebSocketPeerConnection.CloseTimeout);
                await socket.CloseOutputAsync(WebSocketCloseStatus.MessageTooBig, "Message too big", timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger?.LogDebug(ex, "Could not close the WebSocket");
            }
        }


        public async ValueTask Close(CancellationToken cancellationToken)
        {
            try
            {
                // after the host's close too - that completes the closing handshake
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "closed", cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // already gone
            }
            finally
            {
                socket.Dispose();
                invoker?.Dispose();
            }
        }
    }
}


/// <summary>
/// The HTTP stack every hub client in the app shares for WebSockets over HTTP/2, so the sockets to one host are streams on
/// one connection - and the hosts found not to take them
/// </summary>
internal static class HttpHubSockets
{
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> http1Only = new(StringComparer.OrdinalIgnoreCase);
    static HttpMessageInvoker? shared;


    [System.Runtime.Versioning.UnsupportedOSPlatform("browser")]
    public static HttpMessageInvoker Shared
    {
        get
        {
            if (Volatile.Read(ref shared) is { } invoker)
                return invoker;

            var created = new HttpMessageInvoker(new SocketsHttpHandler
            {
                // past what one connection's streams may be, another connection
                EnableMultipleHttp2Connections = true,
                KeepAlivePingDelay = TimeSpan.FromSeconds(15),
                KeepAlivePingTimeout = TimeSpan.FromSeconds(15),
                KeepAlivePingPolicy = HttpKeepAlivePingPolicy.WithActiveRequests
            });
            var won = Interlocked.CompareExchange(ref shared, created, null);
            if (won != null)
                created.Dispose();
            return won ?? created;
        }
    }


    public static bool NoHttp2(Uri uri) => http1Only.ContainsKey(uri.Authority);

    /// <summary>
    /// Nothing answered at all - which says nothing about HTTP/2
    /// </summary>
    public static bool IsUnreachable(Exception ex)
    {
        for (Exception? e = ex; e != null; e = e.InnerException)
        {
            if (e is System.Net.Sockets.SocketException)
                return true;
        }
        return false;
    }
    public static void MarkNoHttp2(Uri uri) => http1Only[uri.Authority] = true;
}
