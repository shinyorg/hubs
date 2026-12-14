using Microsoft.Extensions.DependencyInjection;
using Shiny.Net.HttpServer;
using Shiny.Net.HttpServer.Testing;

namespace Shiny.UniversalHubs.Tests;


/// <summary>
/// Hubs on an HttpServer the app builds and routes itself, served without WebSockets too (HttpTransportOptions.ExternalServer
/// + UseHttp(serverSentEvents: true)): the app hands the event stream's GET to HttpSseHostTransport.OpenAsync and the line's
/// POSTs and DELETEs to PostAsync and HangUpAsync after its own checks, and a client that falls back to Server-Sent Events
/// gets the same hub session, with the identity the app passed in
/// </summary>
public class AppServerSseTests : IAsyncLifetime
{
    const string HubName = "deck";

    static AppServerSseTests() => Json.AddContext(TestJsonContext.Default);

    readonly HashSet<string> knownDevices = ["dev-1", "dev-2"];
    readonly List<ServiceProvider> clientContainers = new();
    ServiceProvider hubServices = null!;
    TestHttpServer app = null!;
    int webSocketsRefused;


    public async ValueTask InitializeAsync()
    {
        this.hubServices = new ServiceCollection()
            .AddLogging()
            .AddSingleton<HubLog>()
            .AddUniversalServer(server => server
                .Configure(o => o.GetUserId = c => c.HostProperties.GetValueOrDefault("device"))
                .Http(o => o.ExternalServer = true)
                .AddHub<DeckHub>(HubName, h => h.UseHttp(serverSentEvents: true))
            )
            .BuildServiceProvider();

        this.app = this.BuildAppServer();
        var host = this.hubServices.GetRequiredService<IUniversalHubHost>();
        TransportAssert.Equal([typeof(HttpHostTransport), typeof(HttpSseHostTransport)], await host.Start());
    }


    /// <summary>
    /// The app's own server: <c>/api/p/{device}/{hub}</c> refuses every WebSocket (as a browser that won't open one to the
    /// host behaves), and <c>/api/p/{device}/{hub}/sse</c> (and each line under it) checks the device first
    /// </summary>
    TestHttpServer BuildAppServer()
    {
        var builder = HttpServer.CreateBuilder();
        builder.Options.Port = 0;
        builder.Options.HideExceptionDetails = false;
        var server = builder.Build();
        var events = this.hubServices.GetRequiredService<HttpSseHostTransport>();

        server.MapRoute(HttpMethods.Get, "/api/p/{device}/{hub}", ctx =>
        {
            Interlocked.Increment(ref this.webSocketsRefused);
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return ValueTask.CompletedTask;
        });
        server.MapRoute(HttpMethods.Get, "/api/p/{device}/{hub}/sse", async ctx =>
        {
            if (this.Device(ctx) is not { } device)
                return;
            await events.OpenAsync(ctx, ctx.Request.RouteValues["hub"]!.ToString()!, new Dictionary<string, string> { ["device"] = device });
        }, new DisableRequestTimeoutAttribute());
        server.MapRoute(HttpMethods.Post, "/api/p/{device}/{hub}/sse/{line}", async ctx =>
        {
            if (this.Device(ctx) != null)
                await events.PostAsync(ctx, ctx.Request.RouteValues["hub"]!.ToString()!, ctx.Request.RouteValues["line"]!.ToString()!);
        });
        server.MapRoute(HttpMethods.Delete, "/api/p/{device}/{hub}/sse/{line}", async ctx =>
        {
            if (this.Device(ctx) != null)
                await events.HangUpAsync(ctx, ctx.Request.RouteValues["hub"]!.ToString()!, ctx.Request.RouteValues["line"]!.ToString()!);
        });

        return TestHttpServer.For(server);
    }


    /// <summary>The device the URL names, when it's known; otherwise 401 is written and null comes back.</summary>
    string? Device(HttpContext ctx)
    {
        var device = ctx.Request.RouteValues["device"]?.ToString();
        bool known;
        lock (this.knownDevices)
            known = device != null && this.knownDevices.Contains(device);
        if (known)
            return device;

        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return null;
    }


    public async ValueTask DisposeAsync()
    {
        foreach (var c in this.clientContainers)
            await c.DisposeAsync();

        await this.app.DisposeAsync();
        await this.hubServices.DisposeAsync();
    }


    async Task<IUniversalHubClient<IDeckHub>> ConnectAs(string device)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddUniversalHubClient<IDeckHub>(HubName, o => o.UseHttp(configure: h =>
            {
                h.MessageHandlerFactory = () => this.app.Server.CreateInMemoryHandler();
                h.ConnectTimeout = TimeSpan.FromSeconds(5);
                h.FallbackToServerSentEvents = true;
            }))
            .BuildServiceProvider();
        this.clientContainers.Add(services);

        var client = services.GetRequiredService<IUniversalHubClient<IDeckHub>>();
        await client.Connect(HttpHubHost.FromUrl(new Uri("http://localhost"), $"/api/p/{device}"), new HubConnectOptions(device), TestContext.Current.CancellationToken);
        return client;
    }


    [Fact]
    public async Task AClientWhoseWebSocketIsRefusedGetsTheHubOverTheAppsEventStream()
    {
        var client = await this.ConnectAs("dev-1");

        Assert.Equal(HubClientStatus.Connected, client.Status);
        Assert.IsType<HttpSseClientTransport>(client.Transport);
        Assert.True(Volatile.Read(ref this.webSocketsRefused) > 0);

        // calls go up as the app's POSTs, answers come down its event stream, with what the app said of the client
        Assert.Equal("dev-1", await client.Hub.Device());
        Assert.Equal("dev-1", await client.Hub.MyUser());
        var connected = Assert.Single(this.hubServices.GetRequiredService<IHubContext<DeckHub>>().ConnectedClients);
        Assert.Equal("dev-1", connected.UserId);
    }


    [Fact]
    public async Task HangingUpEndsTheConnectionOnTheHost()
    {
        var client = await this.ConnectAs("dev-2");
        var context = this.hubServices.GetRequiredService<IHubContext<DeckHub>>();
        Assert.Single(context.ConnectedClients);

        await client.Disconnect();

        for (var i = 0; i < 250 && context.ConnectedClients.Count > 0; i++)
            await Task.Delay(20, TestContext.Current.CancellationToken);
        Assert.Empty(context.ConnectedClients);
    }


    [Fact]
    public async Task AnUnknownDeviceIsRefusedAndALineIsOnlyFoundOnItsOwnHub()
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddUniversalHubClient<IDeckHub>(HubName, o => o.UseHttpSse(configure: h => h.MessageHandlerFactory = () => this.app.Server.CreateInMemoryHandler()))
            .BuildServiceProvider();
        this.clientContainers.Add(services);
        var stranger = services.GetRequiredService<IUniversalHubClient<IDeckHub>>();
        await Assert.ThrowsAnyAsync<Exception>(() => stranger.Connect(HttpHubHost.FromUrl(new Uri("http://localhost"), "/api/p/stranger"), new HubConnectOptions("stranger"), TestContext.Current.CancellationToken));
        Assert.Empty(this.hubServices.GetRequiredService<IHubContext<DeckHub>>().ConnectedClients);

        // a POST to a line that isn't there, or to a hub that isn't served, is not found
        var response = await this.app.Client.PostAsync("/api/p/dev-1/deck/sse/0123456789abcdef", new ByteArrayContent([0, 0, 0, 1, 1]), TestContext.Current.CancellationToken);
        Assert.Equal(404, (int)response.StatusCode);
        response = await this.app.Client.GetAsync("/api/p/dev-1/nothing-here/sse", TestContext.Current.CancellationToken);
        Assert.Equal(404, (int)response.StatusCode);
    }
}
