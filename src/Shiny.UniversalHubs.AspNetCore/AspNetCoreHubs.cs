using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs;

/// <summary>
/// How hubs are served on ASP.NET Core - for both of its transports (WebSockets, and Server-Sent Events with POSTs)
/// </summary>
public sealed class AspNetCoreHubOptions
{
    /// <summary>
    /// Starts every hub (<see cref="IUniversalHubHost.Start(CancellationToken)"/>) when the app starts, and stops them when
    /// it stops - on by default. Turn it off to start and stop them yourself.
    /// </summary>
    public bool StartWithApp { get; set; } = true;

    /// <summary>
    /// How often an idle WebSocket is pinged, and an idle event stream sent a comment, so proxies keep them open
    /// </summary>
    public TimeSpan KeepAliveInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Lets web pages from these origins (<c>https://app.example.com</c>) connect. Without it a browser may only connect
    /// from a page this same server served; native apps send no origin and are unaffected.
    /// </summary>
    public AspNetCoreHubOptions AllowedOrigins(params IEnumerable<string> origins)
    {
        ArgumentNullException.ThrowIfNull(origins);
        foreach (var origin in origins)
            this.Origins.Add(HubWebOrigins.Parse(origin, nameof(origins)));

        return this;
    }

    /// <summary>
    /// Lets any web page connect - for an app that checks the origin itself (ASP.NET Core's CORS does not cover WebSockets)
    /// </summary>
    public AspNetCoreHubOptions AllowAnyOrigin()
    {
        this.AnyOrigin = true;
        return this;
    }

    internal HashSet<string> Origins { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal bool AnyOrigin { get; private set; }
}


public static class AspNetCoreHubExtensions
{
    /// <summary>
    /// Serves this hub on ASP.NET Core: a WebSocket at <c>{base path}/{hub name}</c>, routed by
    /// <see cref="MapUniversalHubs"/> - the same wire as <c>UseHttp</c>, so <c>HttpClientTransport</c> clients (browsers
    /// included) connect to it unchanged
    /// </summary>
    /// <param name="hub">The hub</param>
    /// <param name="serverSentEvents">Also serve it without WebSockets (<see cref="UseAspNetCoreSse(UniversalHubBuilder)"/>)</param>
    public static UniversalHubBuilder UseAspNetCore(this UniversalHubBuilder hub, bool serverSentEvents = false)
    {
        ArgumentNullException.ThrowIfNull(hub);
        hub.Use<AspNetCoreHostTransport>(null);
        hub.Server.SetUpTransport<AspNetCoreHostTransport>(Register);
        if (serverSentEvents)
            hub.UseAspNetCoreSse();

        return hub;
    }


    /// <summary>
    /// Serves this hub on ASP.NET Core without WebSockets, for clients behind proxies that strip WebSocket upgrades:
    /// Server-Sent Events down (<c>GET {base path}/{hub name}/sse</c>) and POSTs up - the same wire as <c>UseHttpSse</c>,
    /// for <c>HttpSseClientTransport</c> clients
    /// </summary>
    public static UniversalHubBuilder UseAspNetCoreSse(this UniversalHubBuilder hub)
    {
        ArgumentNullException.ThrowIfNull(hub);
        hub.Use<AspNetCoreSseHostTransport>(null);
        hub.Server.SetUpTransport<AspNetCoreSseHostTransport>(Register);

        // server.AspNetCore(...) holds settings both transports share - with no WebSocket hub, they're this one's
        if (!hub.Transports.Contains(typeof(AspNetCoreHostTransport)) && !hub.Server.Hubs.Any(x => x.Transports.Contains(typeof(AspNetCoreHostTransport))))
            hub.Server.TransportSetups.Remove(typeof(AspNetCoreHostTransport));

        return hub;
    }


    /// <summary>
    /// Sets ASP.NET Core up for dynamic hubs, which are served over every transport the server has - static hubs set it up
    /// themselves with UseAspNetCore
    /// </summary>
    /// <param name="server">The server</param>
    /// <param name="serverSentEvents">Serve them without WebSockets too</param>
    public static UniversalServerBuilder AspNetCore(this UniversalServerBuilder server, bool serverSentEvents = false)
    {
        ArgumentNullException.ThrowIfNull(server);
        server.SetUpTransport<AspNetCoreHostTransport>(Register);
        if (serverSentEvents)
            server.SetUpTransport<AspNetCoreSseHostTransport>(Register);
        return server;
    }


    /// <summary>
    /// ASP.NET Core settings for both of its transports: origins, keep-alives, starting with the app
    /// </summary>
    public static UniversalServerBuilder AspNetCore(this UniversalServerBuilder server, Action<AspNetCoreHubOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(configure);
        // settings with no hub on ASP.NET Core yet are a mistake the server's validation reports
        if (!server.IsSetUp<AspNetCoreSseHostTransport>() || server.IsSetUp<AspNetCoreHostTransport>())
            server.SetUpTransport<AspNetCoreHostTransport>(Register);
        server.Configure<AspNetCoreHostTransport, AspNetCoreHubOptions>(configure);
        return server;
    }


    /// <summary>
    /// Routes every hub served on ASP.NET Core: <c>GET {basePath}/{hub}</c> (the WebSocket - <c>CONNECT</c> over HTTP/2), and for hubs served without
    /// WebSockets <c>GET {basePath}/{hub}/sse</c>, <c>POST</c> and <c>DELETE {basePath}/{hub}/sse/{line}</c>. Returns the
    /// group, for ASP.NET Core's conventions: <c>.RequireAuthorization()</c>, <c>.RequireRateLimiting(...)</c>,
    /// <c>.RequireHost(...)</c>. Call <c>app.UseWebSockets()</c> first. Hubs see the request's user as
    /// <c>Context.User</c>, and the acceptor gets the request (<c>context.AspNetCoreContext()</c>).
    /// </summary>
    public static IEndpointConventionBuilder MapUniversalHubs(this IEndpointRouteBuilder endpoints, string basePath = UniversalHubProtocol.DefaultBasePath)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var group = endpoints.MapGroup(UniversalHubProtocol.NormalizeBasePath(basePath));
        var services = endpoints.ServiceProvider;
        // RequestDelegates: no binding by reflection
        if (services.GetService<AspNetCoreHostTransport>() is { } webSockets)
            // CONNECT: a WebSocket over HTTP/2 (RFC 8441)
            group.MapMethods("/{hub}", [HttpMethods.Get, HttpMethods.Connect], ctx => webSockets.Serve(ctx, Route(ctx, "hub"), null, ctx.RequestAborted));

        if (services.GetService<AspNetCoreSseHostTransport>() is { } events)
        {
            group.MapGet("/{hub}/sse", ctx => events.Serve(ctx, Route(ctx, "hub"), null, ctx.RequestAborted));
            group.MapPost("/{hub}/sse/{line}", ctx => events.Deliver(ctx, Route(ctx, "hub"), Route(ctx, "line")));
            group.MapDelete("/{hub}/sse/{line}", ctx => events.HangUp(ctx, Route(ctx, "hub"), Route(ctx, "line")));
        }
        if (services.GetService<AspNetCoreHostTransport>() == null && services.GetService<AspNetCoreSseHostTransport>() == null)
            throw new InvalidOperationException("No hub is served on ASP.NET Core - add one with hub.UseAspNetCore(), or server.AspNetCore() for dynamic hubs");

        return group;
    }


    /// <summary>
    /// The ASP.NET Core request the client connected with - its WebSocket's, or its event stream's: its User, headers and
    /// connection. Null on the other transports.
    /// </summary>
    public static HttpContext? AspNetCoreContext(this HubConnection connection) => connection.Get<HttpContext>();

    /// <summary>
    /// The ASP.NET Core request that wants in, for the app's acceptor, before it is upgraded. Null on the other transports.
    /// </summary>
    public static HttpContext? AspNetCoreContext(this HubAcceptContext context) => context.Get<HttpContext>();


    static string? Route(HttpContext ctx, string name) => ctx.Request.RouteValues.TryGetValue(name, out var value) ? value?.ToString() : null;


    static void Register(IServiceCollection services, UniversalServerBuilder server)
    {
        if (services.Any(x => x.ServiceType == typeof(AspNetCoreHubServer)))
            return;

        var options = new AspNetCoreHubOptions();
        foreach (var c in server.GetConfigurations<AspNetCoreHostTransport, AspNetCoreHubOptions>())
            c(options);

        services.AddSingleton(options);
        services.TryAddSingleton(sp => new AspNetCoreHubServer(
            sp,
            options,
            sp.GetRequiredService<UniversalServerOptions>(),
            sp.GetRequiredService<HubProtocolOptions>(),
            sp.GetService<ILoggerFactory>()
        ));
        if (server.IsSetUp<AspNetCoreHostTransport>())
        {
            services.TryAddSingleton(sp => new AspNetCoreHostTransport(sp.GetRequiredService<AspNetCoreHubServer>()));
            services.AddSingleton<IHubTransport>(sp => sp.GetRequiredService<AspNetCoreHostTransport>());
        }
        if (server.IsSetUp<AspNetCoreSseHostTransport>())
        {
            services.TryAddSingleton(sp => new AspNetCoreSseHostTransport(sp.GetRequiredService<AspNetCoreHubServer>()));
            services.AddSingleton<IHubTransport>(sp => sp.GetRequiredService<AspNetCoreSseHostTransport>());
        }
        if (options.StartWithApp)
            services.AddSingleton<IHostedService>(sp => new AspNetCoreHubLifetime(sp.GetRequiredService<IUniversalHubHost>()));
    }
}


/// <summary>
/// Starts the hubs with the app, and stops them as it begins stopping - before Kestrel, which waits for open requests,
/// and every hub connection is one
/// </summary>
internal sealed class AspNetCoreHubLifetime(IUniversalHubHost host) : IHostedLifecycleService
{
    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartAsync(CancellationToken cancellationToken) => host.Start(cancellationToken);
    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppingAsync(CancellationToken cancellationToken) => host.Stop("The server is shutting down");
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
