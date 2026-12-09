using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Shiny.Net.HttpServer;
using Shiny.Net.HttpServer.Testing;

namespace Shiny.UniversalHubs.Tests;


/// <summary>
/// The app's acceptor (server.Accept) on every transport the tests can fake: decided before a session exists, with what
/// each transport vouches for, its HostProperties reaching the hub, refusals that never reach OnConnectedAsync, an
/// acceptor that waits (and one that waits too long), AcceptAsync's own properties over the acceptor's, revocation, and no
/// change at all without one
/// </summary>
public class AcceptTests : IAsyncLifetime
{
    const string HubName = "deck";
    const string MdnsServiceType = "_accept._tcp";
    const string MultipeerServiceType = "accept-mc";
    const string NearbyServiceId = "com.shiny.accepttest";

    static AcceptTests() => Json.AddContext(TestJsonContext.Default);

    readonly List<ServiceProvider> clientContainers = new();
    readonly List<HubAcceptContext> asked = new();
    readonly FakeMultipeerNetwork multipeer = new();
    readonly FakeNearbyNetwork nearby = new();
    Func<HubAcceptContext, CancellationToken, ValueTask<HubAcceptResult>> decide = (ctx, _) => ValueTask.FromResult(Identify(ctx));
    TestHttpServer app = null!;
    HubLog log = null!;


    /// <summary>
    /// The default decision: everyone in, as "device" = what the transport called them
    /// </summary>
    static HubAcceptResult Identify(HubAcceptContext ctx) => HubAcceptResult.Accept(new Dictionary<string, string>
    {
        ["device"] = ctx.Transport.DisplayName + ":" + (ctx.RemoteName ?? ctx.RemoteId)
    });


    public async ValueTask InitializeAsync()
    {
        this.app = this.BuildHost(true);
        this.log = this.app.Services.GetRequiredService<HubLog>();
        await this.app.Services.GetRequiredService<IUniversalHubHost>().Start();
    }


    TestHttpServer BuildHost(bool withAcceptor, TimeSpan? acceptTimeout = null)
    {
        var builder = HttpServer.CreateBuilder();
        builder.Options.Port = 0;
        builder.Options.HideExceptionDetails = false;

        builder.Services.AddSingleton<IMultipeerLink>(this.multipeer);
        builder.Services.AddSingleton<INearbyRadio>(this.nearby.CreateDevice());
        builder.Services.AddSingleton<HubLog>();
        builder.Services.AddUniversalServer(server =>
        {
            server
                .Configure(o =>
                {
                    o.LocalName = "AcceptHost";
                    o.GetUserId = c => c.HostProperties.GetValueOrDefault("device");
                    if (acceptTimeout != null)
                        o.AcceptTimeout = acceptTimeout.Value;
                })
                .Http(o =>
                {
                    o.Advertise = false;
                    o.ManageHttpServer = false;
                })
                .Multipeer(MultipeerServiceType)
                .Nearby(NearbyServiceId)
                .AddHub<DeckHub>(HubName, h => h.MaxClients(20).UseHttp(MdnsServiceType, serverSentEvents: true).UseMultipeer().UseNearby());

            if (withAcceptor)
            {
                server.Accept(async (ctx, ct) =>
                {
                    lock (this.asked)
                        this.asked.Add(ctx);
                    return await this.decide(ctx, ct);
                });
            }
        });

        var server = builder.Build();

        // the app's own route on the transport's own server, mounting the hub with properties of its own
        var hubs = server.Services.GetRequiredService<HttpHostTransport>();
        server.MapRoute(HttpMethods.Get, "/app/{device}/{hub}", async ctx =>
            await hubs.AcceptAsync(ctx, ctx.Request.RouteValues["hub"]!.ToString()!, new Dictionary<string, string>
            {
                ["device"] = ctx.Request.RouteValues["device"]!.ToString()!,
                ["route"] = "app"
            }),
            new DisableRequestTimeoutAttribute()
        );
        return TestHttpServer.For(server);
    }


    /// <summary>
    /// A new host in place of the first - stopped first, so its advertisements go
    /// </summary>
    async Task Rebuild(Func<TestHttpServer> build)
    {
        await this.app.Services.GetRequiredService<IUniversalHubHost>().Stop();
        await this.app.DisposeAsync();
        this.app = build();
        this.log = this.app.Services.GetRequiredService<HubLog>();
        await this.app.Services.GetRequiredService<IUniversalHubHost>().Start();
    }


    public async ValueTask DisposeAsync()
    {
        foreach (var c in this.clientContainers)
            await c.DisposeAsync();

        await this.app.DisposeAsync();
    }


    IUniversalHubClient<IDeckHub> CreateClient(Action<UniversalHubClientOptions>? configure = null, Action<MultipeerClientOptions>? multipeerOptions = null)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IMultipeerLink>(this.multipeer)
            .AddSingleton<INearbyRadio>(this.nearby.CreateDevice())
            .AddUniversalHubClient<IDeckHub>(HubName, o =>
            {
                if (configure != null)
                {
                    configure(o);
                }
                else
                {
                    o.UseHttp(MdnsServiceType, this.InMemory);
                    o.UseMultipeer(MultipeerServiceType, mc =>
                    {
                        mc.DisplayName = "Phone";
                        multipeerOptions?.Invoke(mc);
                    });
                    o.UseNearby(NearbyServiceId, nb => nb.EndpointName = "Tablet");
                }
                o.AutomaticReconnect = false;
            })
            .BuildServiceProvider();

        this.clientContainers.Add(services);
        return services.GetRequiredService<IUniversalHubClient<IDeckHub>>();
    }


    void InMemory(HttpClientTransportOptions h)
    {
        h.MessageHandlerFactory = () => this.app.Server.CreateInMemoryHandler();
        h.ConnectTimeout = TimeSpan.FromSeconds(5);
    }


    static Task<HubHostInfo> Find<TTransport>(IUniversalHubClient<IDeckHub> client) where TTransport : IHubClientTransport
        => client
            .DiscoverAll([typeof(TTransport)])
            .Where(x => x.IsSeenOver<TTransport>())
            .FirstAsync()
            .ToTask()
            .WaitAsync(TimeSpan.FromSeconds(5));


    async Task<IUniversalHubClient<IDeckHub>> ConnectOver<TTransport>(string name = "Alice", Action<MultipeerClientOptions>? multipeerOptions = null) where TTransport : IHubClientTransport
    {
        var client = this.CreateClient(multipeerOptions: multipeerOptions);
        var host = typeof(TTransport) == typeof(HttpClientTransport)
            ? HttpHubHost.FromUrl(new Uri("http://localhost"))
            : await Find<TTransport>(client);
        await client.Connect(host, new HubConnectOptions(name, "1.0").Only<TTransport>(), TestContext.Current.CancellationToken);
        return client;
    }


    IReadOnlyList<HubAcceptContext> Asked
    {
        get
        {
            lock (this.asked)
                return this.asked.ToList();
        }
    }


    IHubContext<DeckHub> Context => this.app.Services.GetRequiredService<IHubContext<DeckHub>>();


    static async Task WaitFor(Func<bool> condition, int timeoutMs = 5000)
    {
        for (var i = 0; i < timeoutMs / 20 && !condition(); i++)
            await Task.Delay(20);
        Assert.True(condition(), "condition not met in time");
    }


    // ---- HTTP ----

    [Fact]
    public async Task HttpIsDecidedOnTheRequestWithTheAcceptorsIdentity()
    {
        var client = await this.ConnectOver<HttpClientTransport>();

        var ctx = Assert.Single(this.Asked);
        Assert.IsType<HttpHostTransport>(ctx.Transport);
        Assert.Equal(HubName, ctx.Hub?.Key);
        Assert.Equal(HubName, ctx.HubName);
        // decided before the handshake - the request is the evidence, the handshake isn't here yet
        Assert.Null(ctx.Properties);
        Assert.Equal("/hubs/deck", ctx.HttpContext()?.Request.Path);
        Assert.Null(ctx.Multipeer());

        var device = await client.Hub.Device();
        Assert.StartsWith("HTTP", device);
        Assert.Equal(device, await client.Hub.MyUser());
        Assert.Contains($"connected:{device}:{device}:/hubs/deck", this.log.Entries);
    }


    [Fact]
    public async Task HttpRefusedIs403BeforeTheUpgradeAnd401WhenUnidentified()
    {
        this.decide = (ctx, _) => ValueTask.FromResult(
            ctx.HttpContext()!.Request.Headers.ContainsKey("X-Who")
                ? HubAcceptResult.Reject("Not you")
                : HubAcceptResult.Unauthenticated("Who are you?")
        );

        var anonymous = await this.app.Client.GetAsync("/hubs/deck", TestContext.Current.CancellationToken);
        Assert.Equal(401, (int)anonymous.StatusCode);
        Assert.Equal("Who are you?", await anonymous.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        using var request = new HttpRequestMessage(HttpMethod.Get, "/hubs/deck");
        request.Headers.Add("X-Who", "mallory");
        var known = await this.app.Client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(403, (int)known.StatusCode);

        // a client is refused before anything reaches the hub
        var client = this.CreateClient();
        await Assert.ThrowsAnyAsync<Exception>(() => client.Connect(HttpHubHost.FromUrl(new Uri("http://localhost")), new HubConnectOptions("Mallory").Only<HttpClientTransport>(), TestContext.Current.CancellationToken));
        Assert.Equal(HubClientStatus.Disconnected, client.Status);
        Assert.Empty(this.log.Entries);
        Assert.Empty(this.Context.ConnectedClients);
    }


    [Fact]
    public async Task AcceptAsyncsPropertiesWinOverTheAcceptors()
    {
        this.decide = (ctx, _) => ValueTask.FromResult(HubAcceptResult.Accept(new Dictionary<string, string>
        {
            ["device"] = "from-acceptor",
            ["trust"] = "acceptor"
        }));

        var client = this.CreateClient();
        await client.Connect(HttpHubHost.FromUrl(new Uri("http://localhost"), "/app/dev-9"), new HubConnectOptions("Alice").Only<HttpClientTransport>(), TestContext.Current.CancellationToken);

        // the acceptor ran for AcceptAsync too, on the app's own route
        Assert.Equal("/app/dev-9/deck", Assert.Single(this.Asked).HttpContext()?.Request.Path);

        var connected = Assert.Single(this.Context.ConnectedClients);
        Assert.Equal("dev-9", connected.HostProperties["device"]);
        Assert.Equal("app", connected.HostProperties["route"]);
        Assert.Equal("acceptor", connected.HostProperties["trust"]);
        Assert.Equal("dev-9", await client.Hub.Device());
    }


    [Fact]
    public async Task AcceptAsyncIsRefusedByTheAcceptorToo()
    {
        this.decide = (_, _) => ValueTask.FromResult(HubAcceptResult.Reject("Revoked"));

        var response = await this.app.Client.GetAsync("/app/dev-1/deck", TestContext.Current.CancellationToken);
        Assert.Equal(403, (int)response.StatusCode);
        Assert.Empty(this.log.Entries);
    }


    [Fact]
    public async Task ServerSentEventsAreDecidedOnTheEventStreamsRequest()
    {
        var client = this.CreateClient(o => o.UseHttpSse(MdnsServiceType, this.InMemory));
        await client.Connect(HttpHubHost.FromUrl(new Uri("http://localhost")), new HubConnectOptions("Alice"), TestContext.Current.CancellationToken);

        var ctx = Assert.Single(this.Asked);
        Assert.IsType<HttpSseHostTransport>(ctx.Transport);
        Assert.Equal("/hubs/deck/sse", ctx.HttpContext()?.Request.Path);
        Assert.StartsWith("HTTP", await client.Hub.Device());

        this.decide = (_, _) => ValueTask.FromResult(HubAcceptResult.Reject("No"));
        var refused = await this.app.Client.GetAsync("/hubs/deck/sse", TestContext.Current.CancellationToken);
        Assert.Equal(403, (int)refused.StatusCode);
    }


    // ---- Multipeer ----

    [Fact]
    public async Task MultipeerIsDecidedOnTheInvitationWhichNamesTheHub()
    {
        var client = await this.ConnectOver<MultipeerClientTransport>(multipeerOptions: mc => mc.InvitationContext = Encoding.UTF8.GetBytes("pair:1234"));

        var ctx = Assert.Single(this.Asked);
        Assert.IsType<MultipeerHostTransport>(ctx.Transport);
        Assert.Equal(HubName, ctx.Hub?.Key);
        var evidence = ctx.Multipeer();
        Assert.NotNull(evidence);
        Assert.Equal("Phone", evidence.DisplayName);
        Assert.Equal("pair:1234", Encoding.UTF8.GetString(evidence.Context!));
        // the host didn't ask for certificates
        Assert.Null(evidence.CertificateChain);

        Assert.Equal("Multipeer:Phone", await client.Hub.Device());
    }


    [Fact]
    public async Task ARefusedInvitationNeverBecomesASession()
    {
        this.decide = (ctx, _) => ValueTask.FromResult(
            ctx.Multipeer()?.Context is { } bytes && Encoding.UTF8.GetString(bytes) == "pair:1234"
                ? HubAcceptResult.Accept()
                : HubAcceptResult.Reject("Unpaired")
        );

        var client = this.CreateClient(multipeerOptions: mc => mc.InvitationContext = Encoding.UTF8.GetBytes("pair:0000"));
        var found = await Find<MultipeerClientTransport>(client);
        await Assert.ThrowsAnyAsync<Exception>(() => client.Connect(found, new HubConnectOptions("Mallory").Only<MultipeerClientTransport>(), TestContext.Current.CancellationToken));

        Assert.Empty(this.multipeer.Sessions);
        Assert.Empty(this.log.Entries);

        var paired = await this.ConnectOver<MultipeerClientTransport>(multipeerOptions: mc => mc.InvitationContext = Encoding.UTF8.GetBytes("pair:1234"));
        Assert.Equal(HubClientStatus.Connected, paired.Status);
        Assert.Single(this.multipeer.Sessions);
    }


    [Fact]
    public async Task MultipeerCertificatesAreTheEvidenceWhenTheHostVerifiesThem()
    {
        await this.Rebuild(() => this.BuildVerifyingHost());

        // the fake's identity is the certificate's bytes
        var withCertificate = await this.ConnectOver<MultipeerClientTransport>(multipeerOptions: mc => mc.SecurityIdentity = [Encoding.UTF8.GetBytes("cert-of-phone")]);
        Assert.Equal("cert-of-phone", await withCertificate.Hub.Device());

        var without = this.CreateClient();
        var found = await Find<MultipeerClientTransport>(without);
        await Assert.ThrowsAnyAsync<Exception>(() => without.Connect(found, new HubConnectOptions("Anon").Only<MultipeerClientTransport>(), TestContext.Current.CancellationToken));

        // presented none: an empty chain, not "not asked"
        Assert.Equal(2, this.Asked.Count);
        Assert.Empty(this.Asked[1].Multipeer()!.CertificateChain!);
    }


    TestHttpServer BuildVerifyingHost()
    {
        var builder = HttpServer.CreateBuilder();
        builder.Options.Port = 0;
        builder.Services.AddSingleton<IMultipeerLink>(this.multipeer);
        builder.Services.AddSingleton<HubLog>();
        builder.Services.AddUniversalServer(server => server
            .Http(o =>
            {
                o.Advertise = false;
                o.ManageHttpServer = false;
            })
            .Multipeer(MultipeerServiceType, mc => mc.VerifyCertificates = true)
            .AddHub<DeckHub>(HubName, h => h.UseHttp(MdnsServiceType).UseMultipeer())
            .Accept((ctx, _) =>
            {
                lock (this.asked)
                    this.asked.Add(ctx);
                var leaf = ctx.Multipeer()?.CertificateChain?.FirstOrDefault();
                return ValueTask.FromResult(leaf == null
                    ? HubAcceptResult.Reject("No certificate")
                    : HubAcceptResult.Accept(new Dictionary<string, string> { ["device"] = Encoding.UTF8.GetString(leaf) }));
            })
        );
        return TestHttpServer.For(builder.Build());
    }


    // ---- Nearby ----

    [Fact]
    public async Task NearbyIsDecidedOnTheConnectionRequestWithItsDigits()
    {
        var client = await this.ConnectOver<NearbyClientTransport>();

        var ctx = Assert.Single(this.Asked);
        Assert.IsType<NearbyHostTransport>(ctx.Transport);
        // Nearby connects devices, not hubs
        Assert.Null(ctx.Hub);
        var evidence = ctx.Nearby();
        Assert.NotNull(evidence);
        Assert.True(evidence.Incoming);
        Assert.Equal("Tablet", evidence.EndpointName);
        Assert.Matches("^[0-9]{4}$", evidence.AuthenticationDigits!);
        Assert.Equal(8, evidence.RawAuthenticationToken!.Length);

        Assert.Equal("Nearby:Tablet", await client.Hub.Device());
    }


    [Fact]
    public async Task ARefusedNearbyDeviceIsNeverConnected()
    {
        this.decide = (_, _) => ValueTask.FromResult(HubAcceptResult.Reject("Digits didn't match"));

        var client = this.CreateClient();
        var found = await Find<NearbyClientTransport>(client);
        await Assert.ThrowsAnyAsync<Exception>(() => client.Connect(found, new HubConnectOptions("Mallory").Only<NearbyClientTransport>(), TestContext.Current.CancellationToken));

        Assert.Empty(this.nearby.Connections);
        Assert.Empty(this.log.Entries);
    }


    [Fact]
    public async Task AnAcceptorCanWaitForThePerson()
    {
        // the person compares the digits on both screens, then taps Accept
        var tapped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? shown = null;
        this.decide = async (ctx, ct) =>
        {
            shown = ctx.Nearby()?.AuthenticationDigits;
            return await tapped.Task.WaitAsync(ct) ? Identify(ctx) : HubAcceptResult.Reject("Declined");
        };

        var connecting = this.ConnectOver<NearbyClientTransport>();
        await WaitFor(() => shown != null);
        Assert.False(connecting.IsCompleted);
        Assert.Empty(this.nearby.Connections);

        tapped.SetResult(true);
        var client = await connecting;
        Assert.Equal("Nearby:Tablet", await client.Hub.Device());
    }


    [Fact]
    public async Task AnAcceptorThatTakesTooLongRefuses()
    {
        await this.Rebuild(() => this.BuildHost(true, acceptTimeout: TimeSpan.FromMilliseconds(200)));

        // never answers - and ignores its token
        this.decide = async (_, _) =>
        {
            await Task.Delay(Timeout.Infinite);
            return HubAcceptResult.Accept();
        };

        var response = await this.app.Client.GetAsync("/hubs/deck", TestContext.Current.CancellationToken);
        Assert.Equal(403, (int)response.StatusCode);
        Assert.Equal("Not accepted in time", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        var client = this.CreateClient();
        var found = await Find<NearbyClientTransport>(client);
        await Assert.ThrowsAnyAsync<Exception>(() => client.Connect(found, new HubConnectOptions("Slow").Only<NearbyClientTransport>(), TestContext.Current.CancellationToken));
        Assert.Empty(this.log.Entries);
    }


    [Fact]
    public async Task AnAcceptorThatThrowsRefusesWithoutSayingWhy()
    {
        this.decide = (_, _) => throw new InvalidOperationException("the device store is down - internal detail");

        var response = await this.app.Client.GetAsync("/hubs/deck", TestContext.Current.CancellationToken);
        Assert.Equal(403, (int)response.StatusCode);
        Assert.Equal("Not accepted", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }


    // ---- revocation ----

    [Fact]
    public async Task RevokingRefusesThenDisconnectsOnEveryTransport()
    {
        var revoked = new HashSet<string>();
        this.decide = (ctx, _) =>
        {
            var result = Identify(ctx);
            lock (revoked)
                return ValueTask.FromResult(revoked.Contains(result.HostProperties!["device"]) ? HubAcceptResult.Reject("Revoked") : result);
        };

        var http = await this.ConnectOver<HttpClientTransport>();
        var mc = await this.ConnectOver<MultipeerClientTransport>("Bob");
        var nb = await this.ConnectOver<NearbyClientTransport>("Carol");
        await WaitFor(() => this.Context.ConnectedClients.Count == 3);

        // refuse it first, so it can't come straight back, then close what it has open
        lock (revoked)
        {
            revoked.Add("Multipeer:Phone");
            revoked.Add("Nearby:Tablet");
        }
        Assert.Equal(2, await this.Context.Disconnect(c => c.HostProperties.GetValueOrDefault("device") is "Multipeer:Phone" or "Nearby:Tablet", "revoked"));
        await WaitFor(() => mc.Status == HubClientStatus.Disconnected && nb.Status == HubClientStatus.Disconnected);
        Assert.Equal(HubClientStatus.Connected, http.Status);

        await Assert.ThrowsAnyAsync<Exception>(() => this.ConnectOver<MultipeerClientTransport>("Bob"));

        // the same Nearby device straight back - over the connection still lingering from its last session - is asked again
        var asked = this.Asked.Count;
        var host = await Find<NearbyClientTransport>(nb);
        await Assert.ThrowsAnyAsync<Exception>(() => nb.Connect(host, new HubConnectOptions("Carol").Only<NearbyClientTransport>(), TestContext.Current.CancellationToken));
        Assert.Equal(asked + 1, this.Asked.Count);
        Assert.False(this.Asked[^1].Nearby()!.Incoming && this.nearby.Connections.Count == 0, "expected the lingering connection to be reused");
        Assert.Single(this.Context.ConnectedClients);
    }


    // ---- no acceptor ----

    [Fact]
    public async Task WithoutAnAcceptorNothingChanges()
    {
        await this.Rebuild(() => this.BuildHost(false));

        var http = await this.ConnectOver<HttpClientTransport>();
        var mc = await this.ConnectOver<MultipeerClientTransport>("Bob");
        var nb = await this.ConnectOver<NearbyClientTransport>("Carol");

        Assert.Null(await http.Hub.Device());
        Assert.Null(await mc.Hub.Device());
        Assert.Null(await nb.Hub.Device());
        Assert.All(this.Context.ConnectedClients, x => Assert.Empty(x.HostProperties));
        Assert.False(this.app.Services.GetRequiredService<UniversalHubHost>().Acceptance.Enabled);
    }


    [Fact]
    public void OneAcceptorPerServer()
    {
        var services = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(() => services.AddUniversalServer(server => server
            .Accept((_, _) => ValueTask.FromResult(HubAcceptResult.Accept()))
            .Accept<NobodyAcceptor>()
            .AddHub<DeckHub>(HubName, h => h.UseHttp())));
    }


    [Fact]
    public async Task AnAcceptorClassComesFromTheContainer()
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<HubLog>()
            .AddUniversalServer(server => server
                .Http(o => o.ExternalServer = true)
                .Accept<NobodyAcceptor>()
                .AddHub<DeckHub>(HubName, h => h.UseHttp()))
            .BuildServiceProvider();

        // a transport of your own asks through the host
        var host = services.GetRequiredService<IUniversalHubHost>();
        var result = await host.Accept(new HubAcceptContext(services.GetRequiredService<HttpHostTransport>(), "custom-1"), TestContext.Current.CancellationToken);
        Assert.False(result.IsAccepted);
        Assert.Equal("Nobody", result.Reason);
        await services.DisposeAsync();
    }


    [Fact]
    public async Task DisconnectByPredicateHasADefaultForOtherImplementations()
    {
        var client = await this.ConnectOver<HttpClientTransport>();
        IHubContext<DeckHub> wrapped = new WrappedContext(this.Context);

        Assert.Equal(1, await wrapped.Disconnect(c => c.Name == "Alice", "bye"));
        await WaitFor(() => client.Status == HubClientStatus.Disconnected);
    }


    sealed class NobodyAcceptor : IHubAcceptor
    {
        public ValueTask<HubAcceptResult> AcceptAsync(HubAcceptContext context, CancellationToken cancellationToken)
            => ValueTask.FromResult(HubAcceptResult.Reject("Nobody"));
    }


    /// <summary>
    /// An IHubContext written before Disconnect(predicate) existed - it implements everything else
    /// </summary>
    sealed class WrappedContext(IHubContext<DeckHub> inner) : IHubContext<DeckHub>
    {
        public bool IsRunning => inner.IsRunning;
        public Task Start(CancellationToken cancellationToken = default) => inner.Start(cancellationToken);
        public Task Stop(string? reason = null) => inner.Stop(reason);
        public IGroupManager Groups => inner.Groups;
        public IReadOnlyList<HubConnectedClient> ConnectedClients => inner.ConnectedClients;

        public event EventHandler<HubConnectedClient>? ClientConnected { add => inner.ClientConnected += value; remove => inner.ClientConnected -= value; }
        public event EventHandler<HubClientDisconnectedEventArgs>? ClientDisconnected { add => inner.ClientDisconnected += value; remove => inner.ClientDisconnected -= value; }
        public event EventHandler<HubClientRenamedEventArgs>? ClientRenamed { add => inner.ClientRenamed += value; remove => inner.ClientRenamed -= value; }
        public event EventHandler<HubMediaChannelEventArgs>? MediaChannelOpened { add => inner.MediaChannelOpened += value; remove => inner.MediaChannelOpened -= value; }

        public Task Disconnect(string connectionId, string? reason = null) => inner.Disconnect(connectionId, reason);
        public Task<int> DisconnectUser(string userId, string? reason = null) => inner.DisconnectUser(userId, reason);
        public IHubMediaChannel? GetMediaChannel(string connectionId) => inner.GetMediaChannel(connectionId);
        public IHubEndpoint TransportEndpoint => inner.TransportEndpoint;
        public IHubClients<HubPush<TContract>> GetClients<TContract>() where TContract : class => inner.GetClients<TContract>();
    }
}
