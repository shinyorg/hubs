using System.Net;
using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Shiny.Net.Discovery;
using Shiny.Net.HttpServer;
using Shiny.Net.HttpServer.Discovery;

namespace Shiny.UniversalHubs;

/// <summary>
/// What the HTTP hub server needs from each HTTP host transport (WebSocket, Server-Sent Events)
/// </summary>
internal interface IHttpHubTransport
{
    bool AnyRunning { get; }

    /// <summary>
    /// The hubs running on this transport right now
    /// </summary>
    IReadOnlyList<IHubBinding> RunningHubs { get; }

    /// <summary>
    /// The mDNS service type a hub is advertised under on this transport - null for the default
    /// </summary>
    string? ServiceTypeOf(IHubBinding hub);
}


/// <summary>
/// The one HttpServer both HTTP host transports serve on (HttpHostTransport's WebSockets, HttpSseHostTransport's event
/// streams): its registration and routes, starting and stopping it while either transport runs hubs, and one mDNS
/// advertisement per service type listing both transports' hubs.
/// </summary>
internal sealed class HttpHubServer(
    IServiceProvider services,
    HttpTransportOptions options,
    UniversalServerOptions serverOptions,
    ILogger<HttpHubServer>? logger = null
)
{
    readonly SemaphoreSlim gate = new(1, 1);
    readonly List<IHttpServerAdvertiser> advertisers = new();
    bool startedServer;


    public HttpServer Server => services.GetRequiredService<HttpServer>();
    public HttpTransportOptions Options => options;
    public UniversalHubHost Host => services.GetRequiredService<UniversalHubHost>();

    IEnumerable<IHttpHubTransport> Transports => new IHttpHubTransport?[]
    {
        services.GetService<HttpHostTransport>(),
        services.GetService<HttpSseHostTransport>()
    }.OfType<IHttpHubTransport>();


    /// <summary>
    /// Registers the HttpServer, its routes and both HTTP host transports - once, however many of them are set up. Only the
    /// transports that are set up become IHubTransports.
    /// </summary>
    public static void Register(IServiceCollection services, UniversalServerBuilder server)
    {
        if (services.Any(x => x.ServiceType == typeof(HttpHubServer)))
            return;

        var options = new HttpTransportOptions();
        foreach (var c in server.GetConfigurations<HttpHostTransport, HttpTransportOptions>())
            c(options);

        foreach (var type in options.DynamicServiceTypes)
            UniversalHubProtocol.ValidateServiceType(type);

        var webSockets = server.IsSetUp<HttpHostTransport>();
        var events = server.IsSetUp<HttpSseHostTransport>();

        if (options.ExternalServer)
        {
            RegisterExternal(services, server, options, events);
            return;
        }

        var serverExisted = services.Any(x => x.ServiceType == typeof(HttpServerOptions));
        services.AddShinyHttpServer(http =>
        {
            if (!serverExisted)
            {
                // reachable from other devices, on whatever port is free - mDNS tells clients which
                http.Options.Address = IPAddress.Any;
                http.Options.Port = 0;
            }
            foreach (var c in server.GetConfigurations<HttpHostTransport, ShinyHttpServerBuilder>())
                c(http);

            http.Services.AddMdns();
            http.Services.AddSingleton(options);
            // also the marker that keeps the second set-up transport from registering all this again
            http.Services.TryAddSingleton(sp => new HttpHubServer(
                sp,
                sp.GetRequiredService<HttpTransportOptions>(),
                sp.GetRequiredService<UniversalServerOptions>(),
                sp.GetService<ILogger<HttpHubServer>>()
            ));

            if (webSockets)
            {
                http.Services.TryAddSingleton(sp => new HttpHostTransport(
                    sp.GetRequiredService<HttpHubServer>(),
                    sp.GetRequiredService<UniversalServerOptions>(),
                    sp.GetRequiredService<HubProtocolOptions>(),
                    sp.GetService<ILogger<HttpHostTransport>>()
                ));
                http.Services.AddSingleton<IHubTransport>(sp => sp.GetRequiredService<HttpHostTransport>());
                http.Configure(app => app.MapRoute(
                    HttpMethods.Get,
                    UniversalHubProtocol.HubPath(options.BasePath, "{hub}"),
                    ctx => ctx.RequestServices.GetRequiredService<HttpHostTransport>().Accept(ctx),
                    new DisableRequestTimeoutAttribute()
                ));
            }

            if (events)
            {
                http.Services.TryAddSingleton(sp => new HttpSseHostTransport(
                    sp.GetRequiredService<HttpHubServer>(),
                    sp.GetRequiredService<UniversalServerOptions>(),
                    sp.GetRequiredService<HubProtocolOptions>(),
                    sp.GetService<ILogger<HttpSseHostTransport>>()
                ));
                http.Services.AddSingleton<IHubTransport>(sp => sp.GetRequiredService<HttpSseHostTransport>());
                var path = UniversalHubProtocol.SsePath(options.BasePath, "{hub}");
                http.Configure(app =>
                {
                    app.MapRoute(HttpMethods.Get, path, ctx => ctx.RequestServices.GetRequiredService<HttpSseHostTransport>().Open(ctx), new DisableRequestTimeoutAttribute());
                    app.MapRoute(HttpMethods.Post, path + "/{line}", ctx => ctx.RequestServices.GetRequiredService<HttpSseHostTransport>().Post(ctx));
                    app.MapRoute(HttpMethods.Delete, path + "/{line}", ctx => ctx.RequestServices.GetRequiredService<HttpSseHostTransport>().HangUp(ctx));
                });
            }
        }, autoStart: false); // IUniversalHubHost starts and stops it
    }


    /// <summary>
    /// The app serves the hubs on its own HttpServer (HttpTransportOptions.ExternalServer), handing requests to
    /// HttpHostTransport.AcceptAsync (and, for hubs served without WebSockets too, HttpSseHostTransport.OpenAsync, PostAsync
    /// and HangUpAsync): the transports and what they share, in the app's container - no HttpServer, no routes, no mDNS
    /// </summary>
    static void RegisterExternal(IServiceCollection services, UniversalServerBuilder server, HttpTransportOptions options, bool events)
    {
        if (server.GetConfigurations<HttpHostTransport, ShinyHttpServerBuilder>().Any())
            throw new InvalidOperationException("HttpTransportOptions.ExternalServer uses the app's own HttpServer - configure that server, not server.HttpServer(...)");

        options.Advertise = false;
        options.ManageHttpServer = false;
        services.AddSingleton(options);
        services.TryAddSingleton(sp => new HttpHubServer(
            sp,
            options,
            sp.GetRequiredService<UniversalServerOptions>(),
            sp.GetService<ILogger<HttpHubServer>>()
        ));
        services.TryAddSingleton(sp => new HttpHostTransport(
            sp.GetRequiredService<HttpHubServer>(),
            sp.GetRequiredService<UniversalServerOptions>(),
            sp.GetRequiredService<HubProtocolOptions>(),
            sp.GetService<ILogger<HttpHostTransport>>()
        ));
        services.AddSingleton<IHubTransport>(sp => sp.GetRequiredService<HttpHostTransport>());

        if (events)
        {
            services.TryAddSingleton(sp => new HttpSseHostTransport(
                sp.GetRequiredService<HttpHubServer>(),
                sp.GetRequiredService<UniversalServerOptions>(),
                sp.GetRequiredService<HubProtocolOptions>(),
                sp.GetService<ILogger<HttpSseHostTransport>>()
            ));
            services.AddSingleton<IHubTransport>(sp => sp.GetRequiredService<HttpSseHostTransport>());
        }
    }


    /// <summary>
    /// The app runs the HttpServer (HttpTransportOptions.ExternalServer): there's none here to start, stop, route or
    /// advertise
    /// </summary>
    /// <summary>
    /// Whether the page this request came from may use the hubs - answers 403 when not
    /// </summary>
    public bool CheckOrigin(HttpContext ctx)
    {
        if (HttpOrigins.IsAllowed(options, ctx.Request.Headers["Origin"].ToString(), ctx.Request.Headers["Host"].ToString(), ctx.Request.IsHttps || ctx.Connection.IsTunneled))
            return true;

        logger?.LogWarning("Refused a web page from {Origin} - allow it with HttpTransportOptions.AllowedOrigins", ctx.Request.Headers["Origin"].ToString());
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        return false;
    }


    public bool IsExternal => options.ExternalServer;


    /// <summary>
    /// The addresses the transport's own HttpServer listens on - none when the app runs the server
    /// </summary>
    public IReadOnlyList<string> ListenUrls => this.IsExternal ? [] : this.Server.ListenUrls;


    /// <summary>
    /// Asks the app's acceptor about a request before it becomes a session, with the request as its evidence. Refused, the
    /// request is answered (403, or 401 when the acceptor couldn't tell who it is) and null comes back.
    /// </summary>
    public static async Task<HubAcceptResult?> Accept(UniversalHubHost host, IHubTransport transport, IHubBinding hub, string hubName, HttpContext ctx, CancellationToken cancellationToken)
    {
        if (!host.Acceptance.Enabled)
            return HubAcceptResult.Accepted;

        using var ending = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, cancellationToken);
        var result = await host.Acceptance.Accept(
            new HubAcceptContext(transport, ctx.Connection.ConnectionId.ToString())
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
            await ctx.Response.WriteTextAsync(result.Reason).ConfigureAwait(false);
        return null;
    }


    /// <summary>
    /// The running hub a request names, served over <paramref name="transport"/> - null when there's none, or when the
    /// request came through a tunnel and the hub doesn't allow tunnels: either way it doesn't exist as far as the caller
    /// can tell
    /// </summary>
    public IHubBinding? FindHub(HttpContext ctx, IHubTransport transport, Func<IHubBinding, bool> allowsTunnel)
        => this.FindHub(ctx.Request.RouteValues.TryGetValue("hub", out var value) ? value?.ToString() : null, ctx, transport, allowsTunnel);


    /// <summary>
    /// The hub named <paramref name="key"/>, served over <paramref name="transport"/> - null as above
    /// </summary>
    public IHubBinding? FindHub(string? key, HttpContext ctx, IHubTransport transport, Func<IHubBinding, bool> allowsTunnel)
    {
        var hub = this.Host.FindByKey(key);
        if (hub == null || !hub.UsesTransport(transport))
            return null;

        return ctx.Connection.IsTunneled && !allowsTunnel(hub) ? null : hub;
    }


    /// <summary>
    /// Starts the HttpServer when this is managing it and it isn't running yet
    /// </summary>
    public async Task Starting(CancellationToken cancellationToken)
    {
        // the app's own server is the app's to start - and its network permissions the app's to ask for
        if (this.IsExternal)
            return;

        await LocalNetworkAccess.Ensure(services).ConfigureAwait(false);
        await this.gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var server = this.Server;
            if (options.ManageHttpServer && !server.IsRunning)
            {
                await server.StartAsync(cancellationToken).ConfigureAwait(false);
                this.startedServer = true;
            }
        }
        finally
        {
            this.gate.Release();
        }
    }


    /// <summary>
    /// Stops the HttpServer once no HTTP transport runs a hub - when this started it
    /// </summary>
    public async Task Stopped()
    {
        await this.gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (this.startedServer && !this.Transports.Any(x => x.AnyRunning))
            {
                this.startedServer = false;
                await this.Server.StopAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            this.gate.Release();
        }
    }


    /// <summary>
    /// The transport-independent check of a dynamic hub's mDNS service type
    /// </summary>
    public string CheckDynamicServiceType(string? serviceType)
    {
        var type = serviceType ?? options.ServiceType;
        IList<string> allowed = options.DynamicServiceTypes.Count == 0 ? [options.ServiceType] : options.DynamicServiceTypes;
        if (!allowed.Contains(type, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{type} isn't one of this host's dynamic hub service types ({String.Join(", ", allowed)})");

        return type;
    }


    /// <summary>
    /// Replaces the mDNS advertisements with ones for the hubs running over HTTP now, on either transport
    /// </summary>
    public async Task Readvertise(CancellationToken cancellationToken)
    {
        if (this.IsExternal)
            return;

        await this.gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var advertiser in this.advertisers)
            {
                try
                {
                    await advertiser.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    logger?.LogDebug(ex, "mDNS goodbye failed");
                }
            }
            this.advertisers.Clear();

            var hubs = this.Transports
                .SelectMany(t => t.RunningHubs.Select(h => new AdvertisedHub(h.Key, t.ServiceTypeOf(h), t is HttpSseHostTransport)))
                .ToList();
            if (!options.Advertise || hubs.Count == 0)
                return;

            try
            {
                await this.Advertise(hubs, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // hosting still works for anyone who has the address - only discovery is lost
                logger?.LogWarning(ex, "mDNS advertising failed");
            }
        }
        finally
        {
            this.gate.Release();
        }
    }


    async Task Advertise(IReadOnlyList<AdvertisedHub> hubs, CancellationToken cancellationToken)
    {
        var mdns = services.GetService<IMdnsManager>() ?? throw new InvalidOperationException("No IMdnsManager is registered");
        var name = String.IsNullOrWhiteSpace(serverOptions.LocalName) ? "Hub host" : serverOptions.LocalName;

        foreach (var ad in GetAdvertisements(hubs, options.ServiceType))
        {
            var advertiser = await this.Server.AdvertiseAsync(mdns, o =>
            {
                o.ServiceType = ad.ServiceType;
                o.InstanceName = name;
                o.Path = options.BasePath;
                o.TxtRecords[UniversalHubProtocol.TxtProtocol] = UniversalHubProtocol.Version.ToString();
                o.TxtRecords[UniversalHubProtocol.TxtHostId] = serverOptions.HostId;
                o.TxtRecords[UniversalHubProtocol.TxtName] = name;
                if (ad.WebSocketHubs.Length > 0)
                    o.TxtRecords[UniversalHubProtocol.TxtHubs] = ad.WebSocketHubs;
                if (ad.SseHubs.Length > 0)
                    o.TxtRecords[UniversalHubProtocol.TxtSse] = ad.SseHubs;
            }, cancellationToken).ConfigureAwait(false);
            this.advertisers.Add(advertiser);
        }
    }


    /// <summary>
    /// One advertisement per mDNS service type: the WebSocket hubs under it (<c>hubs=</c>) and the Server-Sent Events ones
    /// (<c>sse=</c>), each comma separated
    /// </summary>
    internal static IReadOnlyList<HttpAdvertisement> GetAdvertisements(IEnumerable<AdvertisedHub> hubs, string defaultServiceType)
    {
        var list = new List<HttpAdvertisement>();
        foreach (var group in hubs.GroupBy(x => x.ServiceType ?? defaultServiceType, StringComparer.OrdinalIgnoreCase))
        {
            var ws = Keys(group.Where(x => !x.Sse), group.Key, UniversalHubProtocol.TxtHubs);
            var sse = Keys(group.Where(x => x.Sse), group.Key, UniversalHubProtocol.TxtSse);
            list.Add(new HttpAdvertisement(group.First().ServiceType ?? defaultServiceType, ws, sse));
        }
        return list;
    }


    static string Keys(IEnumerable<AdvertisedHub> hubs, string serviceType, string txtKey)
    {
        var keys = String.Join(",", hubs.Select(x => x.Key.ToLowerInvariant()).Distinct());

        // a TXT string holds 255 bytes including "key="
        if (keys.Length + txtKey.Length + 1 > 255)
            throw new InvalidOperationException($"Too many hubs to advertise as {serviceType} over mDNS - their names don't fit in one TXT record");

        return keys;
    }


    /// <summary>
    /// The request's user, for <c>HubConnection.Get&lt;ClaimsPrincipal&gt;()</c> - both HTTP transports hand hubs the
    /// request as the session's peer
    /// </summary>
    public static object? GetFeature(object peer, Type type)
        => peer is HttpContext ctx && type.IsAssignableFrom(typeof(ClaimsPrincipal)) && type.IsInstanceOfType(ctx.User) ? ctx.User : null;


    /// <summary>
    /// The largest message either side sends: a full payload or media packet, with the peer-link framing
    /// </summary>
    public static int MaxMessageLength(UniversalServerOptions serverOptions, HubProtocolOptions protocolOptions) => Math.Max(
        Math.Max(protocolOptions.MaxPayloadSize, serverOptions.MediaChannels?.MaxPacketSize ?? 0),
        WebSocketPeerConnection.FileChunkSize
    ) + 64 * 1024;


    /// <summary>
    /// A client sends files only as uploads: once it has hand-shaken with a hub, to a host that takes uploads, under the
    /// host's size limit. The session itself then matches each file to the upload it asked for.
    /// </summary>
    public static WebSocketFileLimits CreateFileLimits(UniversalServerOptions serverOptions, Func<PeerHostSession?> session)
    {
        var ft = serverOptions.FileTransfers;
        return new WebSocketFileLimits(
            ft?.MaxUploadSize,
            WebSocketFileLimits.DefaultMaxOpenFiles,
            (name, _) => ft is { AllowUploads: true }
                && session()?.Binding != null
                && PeerProtocol.ReadFileResourceId(name) != null
        );
    }
}


/// <summary>
/// A hub to advertise: its key, its service type (null for the default) and whether it's served without WebSockets
/// </summary>
internal sealed record AdvertisedHub(string Key, string? ServiceType, bool Sse);

/// <summary>
/// One mDNS advertisement: comma separated hub keys, empty when there are none of that kind
/// </summary>
internal sealed record HttpAdvertisement(string ServiceType, string WebSocketHubs, string SseHubs);
