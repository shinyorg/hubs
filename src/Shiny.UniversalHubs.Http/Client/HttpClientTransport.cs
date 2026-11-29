using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reactive.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shiny.Net.HttpServer.Discovery;

namespace Shiny.UniversalHubs;

public static class HttpHubClientExtensions
{
    /// <summary>
    /// Reaches the hub over HTTP: hosts found over mDNS, or an address you have (<see cref="HttpHubHost.FromUrl"/>)
    /// </summary>
    /// <param name="mdnsServiceType">The mDNS service type to browse - the one the host gave the hub's UseHttp. Null for the default.</param>
    /// <param name="configure">Timeouts, and the HTTP stack</param>
    public static UniversalHubClientOptions UseHttp(this UniversalHubClientOptions options, string? mdnsServiceType = null, Action<HttpClientTransportOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (mdnsServiceType != null)
            UniversalHubProtocol.ValidateServiceType(mdnsServiceType);

        var http = new HttpClientTransportOptions { ServiceType = mdnsServiceType ?? UniversalHubProtocol.ServiceType };
        configure?.Invoke(http);

        return options.UseTransport(
            sp => new HttpClientTransport(
                http,
                // resolved on first discovery, so connecting to a known host needs no mDNS stack
                () => sp.GetService<IHttpServerLocator>(),
                sp.GetService<ILoggerFactory>(),
                sp
            ),
            services => services.AddHttpServerLocator()
        );
    }
}


/// <summary>
/// How a hub client connects over HTTP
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
    /// The largest WebSocket message taken from a host - it must hold the host's largest payload (its MaxPayloadSize) and
    /// media packet, with some framing. A larger message closes the connection. Never less than the client's own
    /// MaxPayloadSize plus 64 KB.
    /// </summary>
    public int MaxMessageSize { get; set; } = 4 * 1024 * 1024;
}


/// <summary>
/// Hosts you have the address of rather than discovered
/// </summary>
public static class HttpHubHost
{
    /// <summary>
    /// A host you have the address of - a tunnel's public URL, a typed address, a QR code. Pass it to
    /// <see cref="IUniversalHubClient{TContract}.Connect"/>; it is reached over HTTP only.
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
        return new HubHostInfo(root, serverUrl.Host, null).With(typeof(HttpClientTransport), new HttpHubEndpoint(server), []);
    }
}


/// <summary>
/// A host seen over mDNS, or given by address (<see cref="HttpHubHost.FromUrl"/>)
/// </summary>
public sealed record HttpHubEndpoint(DiscoveredHttpServer Server) : HubEndpoint;


/// <summary>
/// A hub client's HTTP side: browses mDNS for hosts listing the hub, and connects to its WebSocket. Added with
/// <c>o.UseHttp(...)</c>.
/// </summary>
public sealed class HttpClientTransport : IHubClientTransport
{
    readonly HttpClientTransportOptions options;
    readonly Lazy<IHttpServerLocator?> locator;
    readonly IServiceProvider? services;
    readonly ILoggerFactory? loggerFactory;
    readonly ILogger? logger;


    internal HttpClientTransport(HttpClientTransportOptions options, Func<IHttpServerLocator?> locator, ILoggerFactory? loggerFactory, IServiceProvider? services = null)
    {
        this.services = services;
        this.options = options;
        this.locator = new(locator);
        this.loggerFactory = loggerFactory;
        this.logger = loggerFactory?.CreateLogger<HttpClientTransport>();
    }


    public string DisplayName => "HTTP";
    public bool IsSupported => true;


    public IObservable<HubHostSighting> Discover(HubClientContext client) => Observable.Create<HubHostSighting>(async (observer, ct) =>
    {
        if (this.locator.Value is not { } wifi)
            return;

        await LocalNetworkAccess.Ensure(this.services).ConfigureAwait(false);
        try
        {
            await foreach (var e in wifi.WatchAsync(this.options.ServiceType, ct).ConfigureAwait(false))
            {
                if (this.Serves(client.HubName, e.Server))
                {
                    var name = e.Server.TxtRecords.TryGetValue(UniversalHubProtocol.TxtName, out var n) ? n : e.Server.InstanceName;
                    var hostId = e.Server.TxtRecords.TryGetValue(UniversalHubProtocol.TxtHostId, out var id) ? id : null;
                    observer.OnNext(new HubHostSighting(name, e.Found ? hostId : null, e.Found ? new HttpHubEndpoint(e.Server) : null));
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    });


    /// <summary>
    /// A host that restarted listens on a new port, and when it was killed it never said goodbye, so mDNS can still hand
    /// out its old address. When no address answers, look the host up again by name and try what it advertises now.
    /// </summary>
    public async Task Connect(HubClientContext client, HubHostInfo host, CancellationToken cancellationToken)
    {
        var server = host.Endpoint<HttpHubEndpoint>()?.Server ?? throw new HubException($"{host.Name} was not seen over HTTP");
        await LocalNetworkAccess.Ensure(this.services).ConfigureAwait(false);
        try
        {
            await this.ConnectHttp(client, server, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!UniversalHubClientErrors.IsRefusal(ex) && !cancellationToken.IsCancellationRequested)
        {
            var fresh = await this.Rediscover(client.HubName, server, cancellationToken).ConfigureAwait(false);
            if (fresh == null)
                throw;

            this.logger?.LogInformation("{Host} moved to {Address} - retrying there", server.InstanceName, fresh.BaseAddress);
            await this.ConnectHttp(client, fresh, cancellationToken).ConfigureAwait(false);
        }
    }


    async Task<DiscoveredHttpServer?> Rediscover(string hubName, DiscoveredHttpServer stale, CancellationToken cancellationToken)
    {
        // an address the app was given (HttpHubHost.FromUrl) has no advertisement to look up again
        if (stale.TxtRecords.Count == 0 || this.options.RediscoverTimeout <= TimeSpan.Zero || this.locator.Value is not { } wifi)
            return null;

        try
        {
            // wait for an answer that differs from the one that failed - the first answer is often that same one again
            // (a Mac's mDNS record can resolve to the USB link to a plugged-in iPhone before its Wi-Fi address shows up)
            return await wifi.FindFirstAsync(
                this.options.ServiceType,
                this.options.RediscoverTimeout,
                x => x.InstanceName.Equals(stale.InstanceName, StringComparison.OrdinalIgnoreCase) && this.Serves(hubName, x) && IsNewAnswer(stale, x),
                cancellationToken
            ).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            this.logger?.LogDebug(ex, "Could not look {Host} up again", stale.InstanceName);
            return null;
        }
    }


    async Task ConnectHttp(HubClientContext client, DiscoveredHttpServer server, CancellationToken cancellationToken)
    {
        var errors = new List<Exception>();
        var maxMessageSize = Math.Max(this.options.MaxMessageSize, client.Client.Services.Options.MaxPayloadSize + 64 * 1024);
        foreach (var address in Addresses(server))
        {
            var baseUri = address == null ? server.BaseAddress : server.BaseAddressFor(address);
            var hubUri = ToWebSocket(new Uri($"{baseUri.ToString().TrimEnd('/')}/{Uri.EscapeDataString(client.HubName)}"));

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(this.options.ConnectTimeout);
            IPeerConnection? connection = null;
            try
            {
                connection = await this.Open(hubUri, maxMessageSize, timeout.Token).ConfigureAwait(false);
                var opened = connection;
                await client.Connect(
                    events => new PeerHubTransport(
                        this.DisplayName,
                        opened,
                        events,
                        client.HubName,
                        this.loggerFactory?.CreateLogger<PeerHubTransport>(),
                        // a resume opens a new WebSocket to the same address
                        client.ConnectOptions.AutomaticReconnect ? ct => this.Open(hubUri, maxMessageSize, ct) : null
                    ),
                    timeout.Token
                ).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (UniversalHubClientErrors.IsRefusal(ex) || cancellationToken.IsCancellationRequested)
            {
                connection?.Dispose();
                throw;
            }
            catch (Exception ex)
            {
                connection?.Dispose();
                this.logger?.LogDebug(ex, "{Uri} did not answer", hubUri);
                errors.Add(ex);
            }
        }
        throw errors.Count == 1 ? errors[0] : new AggregateException("No address of the host answered", errors);
    }


    async Task<IPeerConnection> Open(Uri uri, int maxMessageSize, CancellationToken cancellationToken)
    {
        var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        // the transport's HTTP stack when it has a custom one (tests); otherwise the WebSocket's own sockets
        var invoker = this.options.MessageHandlerFactory is { } factory ? new HttpMessageInvoker(factory()) : null;
        try
        {
            await socket.ConnectAsync(uri, invoker, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            socket.Dispose();
            invoker?.Dispose();
            throw new HubException($"Could not connect to {uri}: {ex.Message}", ex);
        }
        return new WebSocketPeerConnection(uri.Authority, new ClientFrames(socket, invoker, maxMessageSize, this.logger), this.logger);
    }


    /// <summary>
    /// Hubs are WebSockets: http becomes ws, https wss
    /// </summary>
    static Uri ToWebSocket(Uri uri) => new UriBuilder(uri) { Scheme = uri.Scheme == Uri.UriSchemeHttps ? "wss" : "ws" }.Uri;


    bool Serves(string hubName, DiscoveredHttpServer server)
    {
        if (!server.TxtRecords.TryGetValue(UniversalHubProtocol.TxtHubs, out var hubs))
            return false;

        if (!hubs.Split(',').Any(x => x.Trim().Equals(hubName, StringComparison.OrdinalIgnoreCase)))
            return false;

        if (server.TxtRecords.TryGetValue(UniversalHubProtocol.TxtProtocol, out var proto) && proto != UniversalHubProtocol.Version.ToString())
        {
            this.logger?.LogInformation("Ignoring {Host}: it speaks UniversalHubs protocol {Protocol}", server.InstanceName, proto);
            return false;
        }
        return true;
    }


    /// <summary>
    /// The advertised base address first, then every other resolved address with IPv4 ahead of IPv6
    /// </summary>
    /// <summary>
    /// The addresses to try, in order - null is the advertised base address. Link-local ones (169.254.x.x, fe80::) go last:
    /// a host often has one on a link the client can't use (a Mac's USB link to a plugged-in iPhone), and mDNS can
    /// advertise it first.
    /// </summary>
    internal static IEnumerable<IPAddress?> Addresses(DiscoveredHttpServer server)
    {
        var baseHost = server.BaseAddress.Host.Trim('[', ']');
        var baseIsLinkLocal = IPAddress.TryParse(baseHost, out var baseIp) && IsLinkLocal(baseIp);

        var others = server.Addresses
            .Where(x => !x.Equals(IPAddress.Loopback) && !x.Equals(IPAddress.IPv6Loopback))
            .Where(x => !baseHost.Equals(x.ToString(), StringComparison.OrdinalIgnoreCase))
            .OrderBy(x => IsLinkLocal(x) ? 1 : 0)
            .ThenBy(x => x.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
            .ToList();

        if (!baseIsLinkLocal)
            yield return null;

        foreach (var address in others.Where(x => !IsLinkLocal(x)))
            yield return address;

        if (baseIsLinkLocal)
            yield return null;

        foreach (var address in others.Where(IsLinkLocal))
            yield return address;
    }


    /// <summary>
    /// Whether a fresh mDNS answer could get somewhere the stale one didn't - the same addresses again would only fail
    /// the same way
    /// </summary>
    internal static bool IsNewAnswer(DiscoveredHttpServer stale, DiscoveredHttpServer fresh)
        => fresh.BaseAddress != stale.BaseAddress || !fresh.Addresses.SequenceEqual(stale.Addresses);


    static bool IsLinkLocal(IPAddress address)
    {
        var mapped = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return mapped.AddressFamily == AddressFamily.InterNetwork
            ? mapped.GetAddressBytes() is [169, 254, ..]
            : mapped.IsIPv6LinkLocal;
    }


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
