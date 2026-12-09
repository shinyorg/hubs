using Microsoft.Extensions.DependencyInjection;
using Shiny.Net.HttpServer;
using Shiny.Net.HttpServer.Testing;

namespace Shiny.UniversalHubs.Tests;


[UniversalHubContract]
public interface IDeckHub
{
    Task<string?> Device();
    Task<string?> MyUser();
    Task<string?> ClientSaid(string key);
}


public class DeckHub(HubLog log) : UniversalHub<IDeckHub>
{
    public override Task OnConnectedAsync(HubConnection connection)
    {
        log.Add($"connected:{connection.HostProperties.GetValueOrDefault("device")}:{connection.UserId}:{connection.HttpContext()?.Request.Path}");
        return Task.CompletedTask;
    }

    public Task<string?> Device() => Task.FromResult(this.Connection.HostProperties.GetValueOrDefault("device"));
    public Task<string?> MyUser() => Task.FromResult(this.Context.UserId);
    public Task<string?> ClientSaid(string key) => Task.FromResult(this.Connection.Client.Properties.GetValueOrDefault(key));
}


/// <summary>
/// Hubs on an HttpServer the app builds and routes itself (HttpTransportOptions.ExternalServer +
/// HttpHostTransport.AcceptAsync): the app's own checks before the hub, the identity it passes in as HostProperties,
/// handshake credentials in ValidateClient, revoking a device, and a server rebuilt under running hubs
/// </summary>
public class AppServerTests : IAsyncLifetime
{
    const string HubName = "deck";
    const string Token = "secret-token";

    static AppServerTests() => Json.AddContext(TestJsonContext.Default);

    readonly HashSet<string> knownDevices = ["dev-1", "dev-2"];
    readonly List<ServiceProvider> clientContainers = new();
    readonly List<string> validated = new();
    ServiceProvider hubServices = null!;
    TestHttpServer app = null!;
    HubLog log = null!;


    public async ValueTask InitializeAsync()
    {
        // the app's container: hubs, but no HttpServer
        this.hubServices = new ServiceCollection()
            .AddLogging()
            .AddSingleton<HubLog>()
            .AddUniversalServer(server => server
                .Configure(o => o.GetUserId = c => c.HostProperties.GetValueOrDefault("device"))
                .Http(o => o.ExternalServer = true)
                .AddHub<DeckHub>(HubName, h => h
                    .MaxClients(10)
                    .ValidateClient(info =>
                    {
                        var device = info.HostProperties?.GetValueOrDefault("device");
                        var token = info.Properties?.GetValueOrDefault("token");
                        lock (this.validated)
                            this.validated.Add($"{device}:{token}");

                        // a client with no device from the app has to bring the token in its handshake
                        return device != null || token == Token ? null : "Bad token";
                    })
                    .UseHttp()
                )
            )
            .BuildServiceProvider();

        this.log = this.hubServices.GetRequiredService<HubLog>();
        this.app = this.BuildAppServer();

        var host = this.hubServices.GetRequiredService<IUniversalHubHost>();
        TransportAssert.Equal([typeof(HttpHostTransport)], await host.Start());
    }


    /// <summary>
    /// The app's own server: <c>/api/p/{device}/{hub}</c> checks the device before the hub sees anything and hands it
    /// over as a host property; <c>/open/{hub}</c> checks nothing, so the handshake's token must do
    /// </summary>
    TestHttpServer BuildAppServer()
    {
        var builder = HttpServer.CreateBuilder();
        builder.Options.Port = 0;
        builder.Options.HideExceptionDetails = false;
        var server = builder.Build();
        var hubs = this.hubServices.GetRequiredService<HttpHostTransport>();

        server.MapRoute(HttpMethods.Get, "/api/p/{device}/{hub}", async ctx =>
        {
            var device = ctx.Request.RouteValues["device"]?.ToString();
            if (device == null || !this.IsKnown(device))
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            await hubs.AcceptAsync(ctx, ctx.Request.RouteValues["hub"]!.ToString()!, new Dictionary<string, string> { ["device"] = device });
        }, new DisableRequestTimeoutAttribute());

        server.MapRoute(HttpMethods.Get, "/open/{hub}", async ctx =>
            await hubs.AcceptAsync(ctx, ctx.Request.RouteValues["hub"]!.ToString()!),
            new DisableRequestTimeoutAttribute()
        );

        return TestHttpServer.For(server);
    }


    bool IsKnown(string device)
    {
        lock (this.knownDevices)
            return this.knownDevices.Contains(device);
    }


    public async ValueTask DisposeAsync()
    {
        foreach (var c in this.clientContainers)
            await c.DisposeAsync();

        await this.app.DisposeAsync();
        await this.hubServices.DisposeAsync();
    }


    IUniversalHubClient<IDeckHub> CreateClient()
    {
        var server = this.app;
        var services = new ServiceCollection()
            .AddLogging()
            .AddUniversalHubClient<IDeckHub>(HubName, o => o.UseHttp(configure: h =>
            {
                // read when connecting, so a client made before a rebuild reaches the new server
                h.MessageHandlerFactory = () => this.app.Server.CreateInMemoryHandler();
                h.ConnectTimeout = TimeSpan.FromSeconds(5);
            }))
            .BuildServiceProvider();

        this.clientContainers.Add(services);
        return services.GetRequiredService<IUniversalHubClient<IDeckHub>>();
    }


    async Task<IUniversalHubClient<IDeckHub>> ConnectAs(string device, Dictionary<string, string>? properties = null)
    {
        var client = this.CreateClient();
        await client.Connect(HttpHubHost.FromUrl(new Uri("http://localhost"), $"/api/p/{device}"), new HubConnectOptions(device, "1.0", properties), TestContext.Current.CancellationToken);
        return client;
    }


    static async Task WaitFor(Func<bool> condition, int timeoutMs = 5000)
    {
        for (var i = 0; i < timeoutMs / 20 && !condition(); i++)
            await Task.Delay(20);
        Assert.True(condition(), "condition not met in time");
    }


    [Fact]
    public async Task AHubIsServedFromTheAppsOwnServer()
    {
        var client = await this.ConnectAs("dev-1");

        Assert.Equal(HubClientStatus.Connected, client.Status);
        Assert.IsType<HttpClientTransport>(client.Transport);
        Assert.Equal("dev-1", await client.Hub.Device());

        // the transport registered no server of its own, so it lists no addresses
        Assert.Null(this.hubServices.GetService<HttpServer>());
        Assert.Empty(this.hubServices.GetRequiredService<HttpHostTransport>().ListenUrls);
    }


    [Fact]
    public async Task HostPropertiesReachValidateClientGetUserIdAndOnConnected()
    {
        var client = await this.ConnectAs("dev-2");

        Assert.Equal("dev-2", await client.Hub.MyUser());
        lock (this.validated)
            Assert.Contains("dev-2:", this.validated);

        // OnConnectedAsync ran with the device, the user from it and the request, before the client was told it was in
        Assert.Contains("connected:dev-2:dev-2:/api/p/dev-2/deck", this.log.Entries);

        var context = this.hubServices.GetRequiredService<IHubContext<DeckHub>>();
        var connected = Assert.Single(context.ConnectedClients);
        Assert.Equal("dev-2", connected.HostProperties["device"]);
        Assert.Equal("dev-2", connected.UserId);
    }


    [Fact]
    public async Task TheClientCantForgeHostProperties()
    {
        var client = await this.ConnectAs("dev-1", new Dictionary<string, string> { ["device"] = "dev-2" });

        // what the app said wins; what the client said stays in Properties, for what it's worth
        Assert.Equal("dev-1", await client.Hub.Device());
        Assert.Equal("dev-1", await client.Hub.MyUser());
        Assert.Equal("dev-2", await client.Hub.ClientSaid("device"));
    }


    [Fact]
    public async Task ARenameKeepsTheHostProperties()
    {
        var client = await this.ConnectAs("dev-1");
        await client.Rename("Allan's phone", TestContext.Current.CancellationToken);

        // ValidateClient ran again for the new name, still seeing the device
        lock (this.validated)
            Assert.Equal(["dev-1:", "dev-1:"], this.validated);
        Assert.Equal("dev-1", await client.Hub.Device());
    }


    [Fact]
    public async Task AnUnknownDeviceIsRefusedBeforeTheHubRuns()
    {
        var client = this.CreateClient();

        await Assert.ThrowsAnyAsync<Exception>(() => client.Connect(HttpHubHost.FromUrl(new Uri("http://localhost"), "/api/p/stranger"), new HubConnectOptions("stranger"), TestContext.Current.CancellationToken));

        Assert.Equal(HubClientStatus.Disconnected, client.Status);
        lock (this.validated)
            Assert.Empty(this.validated);
        Assert.Empty(this.log.Entries);
    }


    [Fact]
    public async Task ValidateClientSeesTheHandshakesToken()
    {
        // a browser's WebSocket can't set headers: its credentials travel in the handshake properties
        var good = this.CreateClient();
        await good.Connect(HttpHubHost.FromUrl(new Uri("http://localhost"), "/open"), new HubConnectOptions("browser", "1.0", new() { ["token"] = Token }), TestContext.Current.CancellationToken);
        Assert.Equal(HubClientStatus.Connected, good.Status);
        Assert.Null(await good.Hub.Device());

        var bad = this.CreateClient();
        var ex = await Assert.ThrowsAsync<HubException>(() => bad.Connect(HttpHubHost.FromUrl(new Uri("http://localhost"), "/open"), new HubConnectOptions("intruder", "1.0", new() { ["token"] = "guess" }), TestContext.Current.CancellationToken));
        Assert.Contains("Bad token", ex.Message);
        Assert.Equal(HubClientStatus.Disconnected, bad.Status);

        lock (this.validated)
            Assert.Equal([":secret-token", ":guess"], this.validated);
        Assert.Single(this.hubServices.GetRequiredService<IHubContext<DeckHub>>().ConnectedClients);
    }


    [Fact]
    public async Task AnUnknownHubIsNotFound()
    {
        var client = this.CreateClient();
        await Assert.ThrowsAnyAsync<Exception>(() => client.Connect(HttpHubHost.FromUrl(new Uri("http://localhost"), "/open/nothing-here"), new HubConnectOptions("x"), TestContext.Current.CancellationToken));
        Assert.Equal(HubClientStatus.Disconnected, client.Status);

        var response = await this.app.Client.GetAsync("/open/nothing-here", TestContext.Current.CancellationToken);
        Assert.Equal(404, (int)response.StatusCode);

        // a request for a real hub that isn't an upgrade
        response = await this.app.Client.GetAsync("/open/deck", TestContext.Current.CancellationToken);
        Assert.Equal(400, (int)response.StatusCode);
    }


    [Fact]
    public async Task RevokingADeviceClosesEveryConnectionOfIt()
    {
        var phone = await this.ConnectAs("dev-1");
        var again = await this.ConnectAs("dev-1");
        var other = await this.ConnectAs("dev-2");
        var context = this.hubServices.GetRequiredService<IHubContext<DeckHub>>();
        await WaitFor(() => context.ConnectedClients.Count == 3);

        // refuse it first, so it can't come straight back, then close what it has open
        lock (this.knownDevices)
            this.knownDevices.Remove("dev-1");
        Assert.Equal(2, await context.Disconnect(c => c.HostProperties.GetValueOrDefault("device") == "dev-1", "revoked"));

        await WaitFor(() => phone.Status == HubClientStatus.Disconnected && again.Status == HubClientStatus.Disconnected);
        await WaitFor(() => context.ConnectedClients.Count == 1);
        Assert.Equal(HubClientStatus.Connected, other.Status);
        Assert.Equal("dev-2", await other.Hub.Device());

        await Assert.ThrowsAnyAsync<Exception>(() => this.ConnectAs("dev-1"));
        Assert.Equal(0, await context.Disconnect(c => c.HostProperties.GetValueOrDefault("device") == "dev-1"));

        // the user id came from the device too, so this works as well
        Assert.Equal(1, await context.DisconnectUser("dev-2"));
        await WaitFor(() => other.Status == HubClientStatus.Disconnected);
    }


    [Fact]
    public async Task AServerRebuiltUnderRunningHubsServesThemAgain()
    {
        var before = await this.ConnectAs("dev-1");
        Assert.Equal("dev-1", await before.Hub.Device());
        before.Disconnect();

        // the app tears its server down (a port change, TLS turned on) and builds a new one; the hubs keep running
        await this.app.DisposeAsync();
        this.app = this.BuildAppServer();

        var after = await this.ConnectAs("dev-2");
        Assert.Equal("dev-2", await after.Hub.Device());
    }


    [Fact]
    public async Task AStoppedHubIsRefusedInTheHandshake()
    {
        var context = this.hubServices.GetRequiredService<IHubContext<DeckHub>>();
        await context.Stop();

        var ex = await Assert.ThrowsAsync<HubException>(() => this.ConnectAs("dev-1"));
        Assert.Contains("not running", ex.Message);

        await context.Start(TestContext.Current.CancellationToken);
        var client = await this.ConnectAs("dev-1");
        Assert.Equal("dev-1", await client.Hub.Device());
    }


    // what the host app attached at accept time is the host's alone - it never goes out in a handshake
    [Fact]
    public void HostPropertiesAreNeverOnTheWire()
    {
        var info = new Shiny.UniversalHubs.Protocol.HandshakeInfo(1, "Alice", "1.0", new() { ["token"] = "t" })
        {
            HostProperties = new Dictionary<string, string> { ["device"] = "dev-1" }
        };
        var json = System.Text.Encoding.UTF8.GetString(Shiny.UniversalHubs.Protocol.ProtocolSerializer.Serialize(info));
        Assert.DoesNotContain("dev-1", json);
        Assert.DoesNotContain("HostProperties", json);
        Assert.Null(Shiny.UniversalHubs.Protocol.ProtocolSerializer.ReadHandshake(System.Text.Encoding.UTF8.GetBytes(json)).HostProperties);
    }


    [Fact]
    public void AnExternalServerServesWebSocketsOnly()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddUniversalServer(server => server
            .Http(o => o.ExternalServer = true)
            .AddHub<DeckHub>(HubName, h => h.UseHttp(serverSentEvents: true))
        ));
        Assert.Contains("ExternalServer", ex.Message);

        ex = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddUniversalServer(server => server
            .Http(o => o.ExternalServer = true)
            .HttpServer(http => http.Options.Port = 5000)
            .AddHub<DeckHub>(HubName, h => h.UseHttp())
        ));
        Assert.Contains("ExternalServer", ex.Message);
    }
}
