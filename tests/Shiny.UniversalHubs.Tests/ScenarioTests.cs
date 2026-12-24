using Microsoft.Extensions.DependencyInjection;
using Shiny.Net.HttpServer;
using Shiny.Net.HttpServer.Discovery;
using Shiny.Net.HttpServer.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Shiny.UniversalHubs.Scenarios;

namespace Shiny.UniversalHubs.Tests;

/// <summary>
/// The shared scenarios (tests/Shiny.UniversalHubs.Scenarios) against each transport's fake - the same checks the
/// device tests run over real radios. Bluetooth runs the real BLE client and host over FakeHostingManager and a
/// FakeBlePeripheral wired to it: the L2CAP link, which every hub client on the device shares.
/// </summary>
public class ScenarioTests
{
    public static TheoryData<string, string> Cases()
    {
        var data = new TheoryData<string, string>();
        foreach (var transport in ScenarioTransportFixture.Transports)
        {
            // the in-memory HTTP server has no mDNS, and the Bluetooth fake no scan - their clients are handed the host
            var scenarios = ScenarioTransportFixture.HandedTheHost(transport)
                ? ScenarioCatalog.All.Where(x => x.Area != "Discovery")
                : ScenarioCatalog.All;

            foreach (var scenario in scenarios)
                data.Add(transport, scenario.Name);
        }
        return data;
    }


    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Scenario(string transport, string name)
    {
        await using var fixture = await ScenarioTransportFixture.Create(transport);
        var scenario = ScenarioCatalog.All.Single(x => x.Name == name);

        var result = await ScenarioRunner.RunOne(fixture.CreateContext(), scenario, TestContext.Current.CancellationToken);

        Assert.True(
            result.Outcome == ScenarioOutcome.Passed,
            $"{transport} {name}: {result.Message}\n{result.StackTrace}\n{String.Join('\n', result.Log)}"
        );
    }


    // the whole catalogue in order on one client, as a device runs it - state one scenario leaves behind (an open media
    // channel, a reader) must not break the next. A fresh fixture per case can't see that.
    [Theory]
    [MemberData(nameof(Transports))]
    public async Task AllInOrderOnOneClient(string transport)
    {
        await using var fixture = await ScenarioTransportFixture.Create(transport);
        var scenarios = ScenarioTransportFixture.HandedTheHost(transport)
            ? ScenarioCatalog.All.Where(x => x.Area != "Discovery")
            : ScenarioCatalog.All;

        var results = await ScenarioRunner.Run(fixture.CreateContext, scenarios, cancellationToken: TestContext.Current.CancellationToken);

        var failed = results.Where(x => x.Outcome != ScenarioOutcome.Passed).Select(x => $"{x.Name}: {x.Message}").ToList();
        Assert.True(failed.Count == 0, $"{transport}:\n{String.Join('\n', failed)}");
    }


    // both sides prefer a format of their own, so a value read or written in the wrong one fails the scenario
    [Theory]
    [MemberData(nameof(Transports))]
    public async Task AllInOrderInAnotherFormat(string transport)
    {
        var (host, client) = (new ScrambledSerializer(), new ScrambledSerializer());
        await using var fixture = await ScenarioTransportFixture.Create(transport, host, client);
        var scenarios = ScenarioTransportFixture.HandedTheHost(transport)
            ? ScenarioCatalog.All.Where(x => x.Area != "Discovery")
            : ScenarioCatalog.All;

        var results = await ScenarioRunner.Run(fixture.CreateContext, scenarios, cancellationToken: TestContext.Current.CancellationToken);

        var failed = results.Where(x => x.Outcome != ScenarioOutcome.Passed).Select(x => $"{x.Name}: {x.Message}").ToList();
        Assert.True(failed.Count == 0, $"{transport}:\n{String.Join('\n', failed)}");
        Assert.True(host.Used > 0 && client.Used > 0);
    }


    // the same on a link between paired devices: calls, streams, files, media and resumes, all of it inside the encryption
    [Theory]
    [MemberData(nameof(Transports))]
    public async Task AllInOrderBetweenPairedDevices(string transport)
    {
        await using var fixture = await ScenarioTransportFixture.Create(transport, paired: true);
        var scenarios = ScenarioTransportFixture.HandedTheHost(transport)
            ? ScenarioCatalog.All.Where(x => x.Area != "Discovery")
            : ScenarioCatalog.All;

        var results = await ScenarioRunner.Run(fixture.CreateContext, scenarios, cancellationToken: TestContext.Current.CancellationToken);

        var failed = results.Where(x => x.Outcome != ScenarioOutcome.Passed).Select(x => $"{x.Name}: {x.Message}\n{x.StackTrace}").ToList();
        Assert.True(failed.Count == 0, $"{transport}:\n{String.Join('\n', failed)}");

        // asked once, on both sides, for the whole run
        Assert.Equal(2, fixture.Codes.Count);
        Assert.Single(fixture.Codes.Distinct());
    }


    // seen in a release run (AllInOrderBetweenPairedDevices, now and then): a paired client over GATT that left and came
    // straight back could open its new pipe while the old one was still closing. The host knows a link by the central alone,
    // so the new pairing could reach the old link, and the client waited out the step ("Pairing took too long"). Its next
    // pipe now waits for the last one to unsubscribe. The race needs the full run's traffic to show; this keeps the
    // leave-and-return path itself honest on a slow radio.
    [Fact]
    public async Task APairedGattClientThatLeavesComesStraightBack()
    {
        await using var fixture = await ScenarioTransportFixture.Create(ScenarioTransportFixture.BluetoothGatt, paired: true);
        // a busy radio: the goodbye and the close are still going out when the client comes back
        fixture.BleDevice!.WriteDelay = TimeSpan.FromMilliseconds(40);
        var scenarios = Enumerable.Repeat(ScenarioCatalog.Filter("Disconnect.ClientLeaves").Single(), 5);

        var results = await ScenarioRunner.Run(fixture.CreateContext, scenarios, cancellationToken: TestContext.Current.CancellationToken);

        var failed = results.Where(x => x.Outcome != ScenarioOutcome.Passed).Select(x => $"{x.Name}: {x.Message}").ToList();
        Assert.True(failed.Count == 0, String.Join('\n', failed));
        Assert.Single(fixture.Codes.Distinct());   // paired once, recognized on every return
    }


    public static TheoryData<string> Transports() => new(ScenarioTransportFixture.Transports);


    // found by the device tests: a Mac reported an iPhone host under a name from days before (iOS puts the name in the
    // scan response, which the Mac cached), so the host was never found by name. Seen with no HostId under another name,
    // a host is asked who it is - once per device for the run - and the side hub then matches the same device.
    [Fact]
    public async Task ABluetoothHostAdvertisedUnderAStaleNameIsAskedWhoItIs()
    {
        await using var fixture = await ScenarioTransportFixture.Create(ScenarioTransportFixture.BluetoothLE);
        var hostIds = new ScenarioHostIds(x => x.Endpoint<BleHubEndpoint>()?.Id);
        using var advertising = fixture.AdvertiseBle("uht-ios-4d71");
        var scenarios = ScenarioCatalog.Filter("Discovery.FindsHost,Calls.Connect,TwoHubs");

        var results = await ScenarioRunner.Run(() => fixture.CreateDiscoveringContext(hostIds), scenarios, cancellationToken: TestContext.Current.CancellationToken);

        var failed = results.Where(x => x.Outcome != ScenarioOutcome.Passed).Select(x => $"{x.Name}: {x.Message}\n{String.Join('\n', x.Log)}").ToList();
        Assert.True(failed.Count == 0, String.Join('\n', failed));
        Assert.Single(results[0].Log, x => x.Contains("asked, it is scenario-host"));
        Assert.DoesNotContain(results.Skip(1).SelectMany(x => x.Log), x => x.Contains("asked"));   // once for the run
    }
}


/// <summary>
/// A scenario host and a client of it over one transport's fake
/// </summary>
sealed class ScenarioTransportFixture : IAsyncDisposable
{
    public const string Http = "Http";
    public const string HttpSse = "HttpSse";
    public const string Multipeer = "Multipeer";
    public const string Nearby = "Nearby";
    public const string BluetoothLE = "BluetoothLE";
    public const string BluetoothGatt = "BluetoothGatt";   // the L2CAP link off: hubs over GATT frames
    public const string AspNetCore = "AspNetCore";         // the HTTP clients against Kestrel on loopback
    public const string AspNetCoreSse = "AspNetCoreSse";
    public const string AspNetCoreHttp2 = "AspNetCoreHttp2";   // WebSockets over HTTP/2: every hub connection one stream
    public static readonly string[] Transports = [Http, HttpSse, Multipeer, Nearby, BluetoothLE, BluetoothGatt, AspNetCore, AspNetCoreSse, AspNetCoreHttp2];

    // ASP.NET Core advertises nothing over mDNS: its clients are given its address
    public static bool HandedTheHost(string transport) => transport is Http or HttpSse or BluetoothLE or BluetoothGatt or AspNetCore or AspNetCoreSse or AspNetCoreHttp2;

    const string HostId = "scenario-host";
    bool paired;

    readonly string workDirectory = Path.Combine(Path.GetTempPath(), "universalhubs-scenarios-client", Guid.NewGuid().ToString("N"));
    TestHttpServer? app;
    Microsoft.AspNetCore.Builder.WebApplication? web;
    IServiceProvider hostServices = null!;
    ServiceProvider clientServices = null!;
    Type clientTransport = null!;
    HubHostInfo? knownHost;
    HubHostInfo? knownSideHost;
    FakeBleManager? bleManager;
    FakeBlePeripheral? bleDevice;

    /// <summary>
    /// The scenario host's Bluetooth device, as the client sees it - null off Bluetooth
    /// </summary>
    public FakeBlePeripheral? BleDevice => this.bleDevice;


    public static async Task<ScenarioTransportFixture> Create(string transport, IHubSerializer? hostSerializer = null, IHubSerializer? clientSerializer = null, bool paired = false)
    {
        ScenarioConstants.RegisterJson();
        var fixture = new ScenarioTransportFixture { paired = paired };
        await fixture.Start(transport, hostSerializer, clientSerializer);
        return fixture;
    }


    public ScenarioContext CreateContext() => new(
        this.clientServices.GetRequiredService<IUniversalHubClient<IScenarioHub>>(),
        this.clientTransport,
        new ScenarioTarget(HostId, null),
        "Tester",
        this.workDirectory,
        knownHost: this.knownHost,
        sideClient: this.clientServices.GetRequiredService<IUniversalHubClient<IScenarioSideHub>>(),
        knownSideHost: this.knownSideHost
    );


    /// <summary>
    /// A Bluetooth client that has to discover the host - by its name, "ScenarioHost", which it may not be advertised as
    /// </summary>
    public ScenarioContext CreateDiscoveringContext(ScenarioHostIds hostIds) => new(
        this.clientServices.GetRequiredService<IUniversalHubClient<IScenarioHub>>(),
        this.clientTransport,
        new ScenarioTarget(HostId, "ScenarioHost"),
        "Tester",
        this.workDirectory,
        sideClient: this.clientServices.GetRequiredService<IUniversalHubClient<IScenarioSideHub>>(),
        hostIds: hostIds
    );


    /// <summary>
    /// Advertises the Bluetooth host under <paramref name="name"/> to whoever is scanning, until disposed - connecting
    /// reaches the real host through its FakeBlePeripheral
    /// </summary>
    public IDisposable AdvertiseBle(string name)
    {
        var ble = this.bleManager ?? throw new InvalidOperationException("Bluetooth fixture only");
        ble.Known[this.bleDevice!.Uuid] = this.bleDevice;
        var cts = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                if (ble.IsScanning)
                    ble.Advertise(this.bleDevice.Uuid, name);
                await Task.Delay(20, cts.Token).ConfigureAwait(false);
            }
        }, cts.Token);
        return cts;
    }


    static HubHostInfo KnownHttpHost(string hubName, Type? transport = null, Uri? baseAddress = null) => new HubHostInfo("ScenarioHost", "ScenarioHost", HostId).With(
        transport ?? typeof(HttpClientTransport),
        new HttpHubEndpoint(new DiscoveredHttpServer("ScenarioHost", baseAddress ?? new Uri("http://localhost/hubs"), [], baseAddress?.Port ?? 80, new Dictionary<string, string>
        {
            [transport == typeof(HttpSseClientTransport) ? "sse" : "hubs"] = hubName,
            ["proto"] = UniversalHubProtocol.Version.ToString(),
            ["hostId"] = HostId
        })),
        []
    );


    async Task Start(string transport, IHubSerializer? hostSerializer, IHubSerializer? clientSerializer)
    {
        var multipeer = new FakeMultipeerNetwork();
        var nearby = new FakeNearbyNetwork();

        var hosting = new FakeHostingManager();

        var builder = HttpServer.CreateBuilder();
        builder.Options.Port = 0;
        builder.Options.HideExceptionDetails = false;
        var web = transport is AspNetCore or AspNetCoreSse or AspNetCoreHttp2 ? Microsoft.AspNetCore.Builder.WebApplication.CreateSlimBuilder() : null;
        web?.Logging.ClearProviders();
        var services = web?.Services ?? builder.Services;
        if (transport is BluetoothLE or BluetoothGatt)
            services.AddSingleton<Shiny.BluetoothLE.Hosting.IBleHostingManager>(hosting);
        else
            services.AddSingleton(NoBluetoothHosting.Create());
        services.AddScenarioHost();
        services.AddSingleton<IHubKeyStore>(new MemoryKeys());
        if (hostSerializer != null)
            services.AddSingleton(hostSerializer);

        switch (transport)
        {
            case AspNetCore or AspNetCoreHttp2:
                services.AddUniversalServer(server => this.Server(server)
                    .AddHub<ScenarioHub>(ScenarioConstants.HubName, h => this.Hub(h).UseAspNetCore())
                    .AddHub<ScenarioSideHub>(ScenarioConstants.SideHubName, h => this.Hub(h).UseAspNetCore()));
                break;

            case AspNetCoreSse:
                services.AddUniversalServer(server => this.Server(server)
                    .AddHub<ScenarioHub>(ScenarioConstants.HubName, h => this.Hub(h).Compress<AspNetCoreSseHostTransport>(64).UseAspNetCoreSse())
                    .AddHub<ScenarioSideHub>(ScenarioConstants.SideHubName, h => this.Hub(h).Compress<AspNetCoreSseHostTransport>(64).UseAspNetCoreSse()));
                break;

            case Http:
                builder.Services.AddUniversalServer(server => this.Server(server)
                    .Http(o =>
                    {
                        o.Advertise = false;
                        o.ManageHttpServer = false;
                    })
                    .AddHub<ScenarioHub>(ScenarioConstants.HubName, h => this.Hub(h).UseHttp(ScenarioConstants.MdnsServiceType))
                    .AddHub<ScenarioSideHub>(ScenarioConstants.SideHubName, h => this.Hub(h).UseHttp(ScenarioConstants.MdnsServiceType)));
                break;

            case HttpSse:
                builder.Services.AddUniversalServer(server => this.Server(server)
                    .Http(o =>
                    {
                        o.Advertise = false;
                        o.ManageHttpServer = false;
                    })
                    .AddHub<ScenarioHub>(ScenarioConstants.HubName, h => this.Hub(h).Compress<HttpSseHostTransport>(64).UseHttpSse(ScenarioConstants.MdnsServiceType))
                    .AddHub<ScenarioSideHub>(ScenarioConstants.SideHubName, h => this.Hub(h).Compress<HttpSseHostTransport>(64).UseHttpSse(ScenarioConstants.MdnsServiceType)));
                break;

            case Multipeer:
                builder.Services.AddSingleton<IMultipeerLink>(multipeer);
                builder.Services.AddUniversalServer(server => this.Server(server)
                    .Multipeer(ScenarioConstants.MultipeerServiceType)
                    .AddHub<ScenarioHub>(ScenarioConstants.HubName, h => this.Hub(h).UseMultipeer().Compress<MultipeerHostTransport>(64))
                    .AddHub<ScenarioSideHub>(ScenarioConstants.SideHubName, h => this.Hub(h).UseMultipeer().Compress<MultipeerHostTransport>(64)));
                break;

            case Nearby:
                builder.Services.AddSingleton<INearbyRadio>(nearby.CreateDevice());
                builder.Services.AddUniversalServer(server => this.Server(server)
                    .Nearby(ScenarioConstants.NearbyServiceId)
                    .AddHub<ScenarioHub>(ScenarioConstants.HubName, h => this.Hub(h).UseNearby())
                    .AddHub<ScenarioSideHub>(ScenarioConstants.SideHubName, h => this.Hub(h).UseNearby()));
                break;

            case BluetoothLE or BluetoothGatt:
                builder.Services.AddUniversalServer(server => this.Server(server)
                    .BluetoothLE(o =>
                    {
                        o.ClientSweepInterval = TimeSpan.FromMinutes(5);
                        o.L2CapLink = transport == BluetoothLE;
                    })
                    .AddHub<ScenarioHub>(ScenarioConstants.HubName, h => this.Hub(h).UseBluetoothLE(ScenarioConstants.ServiceUuid, ScenarioConstants.CharacteristicUuid).Compress<BleHostTransport>(64))
                    .AddHub<ScenarioSideHub>(ScenarioConstants.SideHubName, h => this.Hub(h).UseBluetoothLE(ScenarioConstants.ServiceUuid, ScenarioConstants.SideCharacteristicUuid)));
                break;

            default:
                throw new ArgumentException($"No fake for {transport}");
        }

        Uri? webAddress = null;
        if (web != null)
        {
            // Kestrel on a loopback port, the hubs started with the app
            // HTTP/2 without TLS: on an endpoint that speaks nothing else
            web.WebHost.UseKestrel(k => k.Listen(System.Net.IPAddress.Loopback, 0, x =>
            {
                if (transport == AspNetCoreHttp2)
                    x.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http2;
            }));
            this.web = web.Build();
            this.web.UseWebSockets();
            this.web.MapUniversalHubs();
            this.hostServices = this.web.Services;
            this.hostServices.StartScenarioHost();
            await this.web.StartAsync();
            var address = this.web.Urls.First();
            webAddress = new Uri(address.TrimEnd('/') + UniversalHubProtocol.DefaultBasePath);
        }
        else
        {
            this.app = TestHttpServer.For(builder.Build());
            this.hostServices = this.app.Services;
            this.hostServices.StartScenarioHost();
            await this.hostServices.GetRequiredService<IUniversalHubHost>().Start();
        }

        var client = new ServiceCollection().AddLogging().AddSingleton<IHubKeyStore>(new MemoryKeys());
        if (clientSerializer != null)
            client.AddSingleton(clientSerializer);
        switch (transport)
        {
            case AspNetCore or AspNetCoreHttp2:
                this.clientTransport = typeof(HttpClientTransport);
                client.AddUniversalHubClient<IScenarioHub>(ScenarioConstants.HubName, o => this.Client(o).UseHttp(ScenarioConstants.MdnsServiceType, h => h.Http2 = transport == AspNetCoreHttp2));
                client.AddUniversalHubClient<IScenarioSideHub>(ScenarioConstants.SideHubName, o => this.Client(o).UseHttp(ScenarioConstants.MdnsServiceType, h => h.Http2 = transport == AspNetCoreHttp2));
                this.knownHost = KnownHttpHost(ScenarioConstants.HubName, baseAddress: webAddress);
                this.knownSideHost = KnownHttpHost(ScenarioConstants.SideHubName, baseAddress: webAddress);
                break;

            case AspNetCoreSse:
                this.clientTransport = typeof(HttpSseClientTransport);
                client.AddUniversalHubClient<IScenarioHub>(ScenarioConstants.HubName, o => this.Client(o).UseHttpSse(ScenarioConstants.MdnsServiceType));
                client.AddUniversalHubClient<IScenarioSideHub>(ScenarioConstants.SideHubName, o => this.Client(o).UseHttpSse(ScenarioConstants.MdnsServiceType));
                this.knownHost = KnownHttpHost(ScenarioConstants.HubName, typeof(HttpSseClientTransport), webAddress);
                this.knownSideHost = KnownHttpHost(ScenarioConstants.SideHubName, typeof(HttpSseClientTransport), webAddress);
                break;

            case Http:
                this.clientTransport = typeof(HttpClientTransport);
                client.AddUniversalHubClient<IScenarioHub>(ScenarioConstants.HubName, o => this.Client(o).UseHttp(
                    ScenarioConstants.MdnsServiceType,
                    h => h.MessageHandlerFactory = () => this.app!.Server.CreateInMemoryHandler()
                ));
                client.AddUniversalHubClient<IScenarioSideHub>(ScenarioConstants.SideHubName, o => this.Client(o).UseHttp(
                    ScenarioConstants.MdnsServiceType,
                    h => h.MessageHandlerFactory = () => this.app!.Server.CreateInMemoryHandler()
                ));
                this.knownHost = KnownHttpHost(ScenarioConstants.HubName);
                this.knownSideHost = KnownHttpHost(ScenarioConstants.SideHubName);
                break;

            case HttpSse:
                this.clientTransport = typeof(HttpSseClientTransport);
                client.AddUniversalHubClient<IScenarioHub>(ScenarioConstants.HubName, o => this.Client(o).UseHttpSse(
                    ScenarioConstants.MdnsServiceType,
                    h => h.MessageHandlerFactory = () => this.app!.Server.CreateInMemoryHandler()
                ));
                client.AddUniversalHubClient<IScenarioSideHub>(ScenarioConstants.SideHubName, o => this.Client(o).UseHttpSse(
                    ScenarioConstants.MdnsServiceType,
                    h => h.MessageHandlerFactory = () => this.app!.Server.CreateInMemoryHandler()
                ));
                this.knownHost = KnownHttpHost(ScenarioConstants.HubName, typeof(HttpSseClientTransport));
                this.knownSideHost = KnownHttpHost(ScenarioConstants.SideHubName, typeof(HttpSseClientTransport));
                break;

            case Multipeer:
                this.clientTransport = typeof(MultipeerClientTransport);
                client.AddSingleton<IMultipeerLink>(multipeer);
                client.AddUniversalHubClient<IScenarioHub>(ScenarioConstants.HubName, o => this.Client(o).UseMultipeer(ScenarioConstants.MultipeerServiceType, mc => mc.DisplayName = "Tester"));
                client.AddUniversalHubClient<IScenarioSideHub>(ScenarioConstants.SideHubName, o => this.Client(o).UseMultipeer(ScenarioConstants.MultipeerServiceType, mc => mc.DisplayName = "Tester"));
                break;

            case Nearby:
                this.clientTransport = typeof(NearbyClientTransport);
                client.AddSingleton<INearbyRadio>(nearby.CreateDevice());
                client.AddUniversalHubClient<IScenarioHub>(ScenarioConstants.HubName, o => this.Client(o).UseNearby(ScenarioConstants.NearbyServiceId, nb => nb.EndpointName = "Tester"));
                client.AddUniversalHubClient<IScenarioSideHub>(ScenarioConstants.SideHubName, o => this.Client(o).UseNearby(ScenarioConstants.NearbyServiceId, nb => nb.EndpointName = "Tester"));
                break;

            case BluetoothLE or BluetoothGatt:
                this.clientTransport = typeof(BleClientTransport);
                this.bleManager = new FakeBleManager();
                client.AddSingleton<Shiny.BluetoothLE.IBleManager>(this.bleManager);
                client.AddUniversalHubClient<IScenarioHub>(ScenarioConstants.HubName, o => this.Client(o).UseBluetoothLE(ScenarioConstants.ServiceUuid, ScenarioConstants.CharacteristicUuid));
                client.AddUniversalHubClient<IScenarioSideHub>(ScenarioConstants.SideHubName, o => this.Client(o).UseBluetoothLE(ScenarioConstants.ServiceUuid, ScenarioConstants.SideCharacteristicUuid));

                // both hub clients see the same device - as on a phone, they share its connection and L2CAP link
                var device = new FakeBlePeripheral(hosting, "scenario-host-ble", "ScenarioHost");
                this.bleDevice = device;
                this.knownHost = new HubHostInfo("ScenarioHost", "ScenarioHost", HostId).With(typeof(BleClientTransport), new BleHubEndpoint(device, "ScenarioHost", -50), []);
                this.knownSideHost = this.knownHost;
                break;
        }
        this.clientServices = client.BuildServiceProvider();
    }


    UniversalHubBuilder Hub(UniversalHubBuilder hub) => this.paired ? hub.RequirePairing() : hub;

    // both people say yes: what is tested here is everything after that
    UniversalHubClientOptions Client(UniversalHubClientOptions options)
        => this.paired ? options.Pairing(p => p.Confirm((_, code, _) => this.Compare(code))) : options;

    Task<bool> Compare(string code)
    {
        this.Codes.Add(code);
        return Task.FromResult(true);
    }

    /// <summary>
    /// The codes shown, on both sides
    /// </summary>
    public System.Collections.Concurrent.ConcurrentBag<string> Codes { get; } = new();


    UniversalServerBuilder Server(UniversalServerBuilder server) => (this.paired ? server.Pairing(p => p.Confirm((_, code, _) => this.Compare(code))) : server)
        .Configure(o =>
        {
            o.LocalName = "ScenarioHost";
            o.HostId = HostId;
        })
        .AcceptForScenarios();


    public async ValueTask DisposeAsync()
    {
        await this.clientServices.DisposeAsync();
        if (this.app != null)
            await this.app.DisposeAsync();
        if (this.web != null)
        {
            await this.web.StopAsync();
            await this.web.DisposeAsync();
        }
        foreach (var dir in new[] { this.workDirectory }.Where(Directory.Exists))
            Directory.Delete(dir, true);
    }
}
