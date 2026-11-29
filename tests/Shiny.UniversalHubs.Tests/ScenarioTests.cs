using Microsoft.Extensions.DependencyInjection;
using Shiny.Net.HttpServer;
using Shiny.Net.HttpServer.Discovery;
using Shiny.Net.HttpServer.Testing;
using Shiny.UniversalHubs.Scenarios;

namespace Shiny.UniversalHubs.Tests;

/// <summary>
/// The shared scenarios (tests/Shiny.UniversalHubs.Scenarios) against each transport's fake - the same checks the
/// device tests run over real radios. Bluetooth isn't here yet: its fake can't carry a whole connection (see
/// docs/plans/file-transfers-and-link-quality.md).
/// </summary>
public class ScenarioTests
{
    public static TheoryData<string, string> Cases()
    {
        var data = new TheoryData<string, string>();
        foreach (var transport in ScenarioTransportFixture.Transports)
        {
            // the in-memory HTTP server has no mDNS - its client is handed the host, so there is nothing to discover
            var scenarios = transport == ScenarioTransportFixture.Http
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
        var scenarios = transport == ScenarioTransportFixture.Http
            ? ScenarioCatalog.All.Where(x => x.Area != "Discovery")
            : ScenarioCatalog.All;

        var results = await ScenarioRunner.Run(fixture.CreateContext, scenarios, cancellationToken: TestContext.Current.CancellationToken);

        var failed = results.Where(x => x.Outcome != ScenarioOutcome.Passed).Select(x => $"{x.Name}: {x.Message}").ToList();
        Assert.True(failed.Count == 0, $"{transport}:\n{String.Join('\n', failed)}");
    }


    public static TheoryData<string> Transports() => new(ScenarioTransportFixture.Transports);
}


/// <summary>
/// A scenario host and a client of it over one transport's fake
/// </summary>
sealed class ScenarioTransportFixture : IAsyncDisposable
{
    public const string Http = "Http";
    public const string Multipeer = "Multipeer";
    public const string Nearby = "Nearby";
    public static readonly string[] Transports = [Http, Multipeer, Nearby];

    const string HostId = "scenario-host";

    readonly string filesDirectory = Path.Combine(Path.GetTempPath(), "universalhubs-scenarios", Guid.NewGuid().ToString("N"));
    readonly string workDirectory = Path.Combine(Path.GetTempPath(), "universalhubs-scenarios-client", Guid.NewGuid().ToString("N"));
    TestHttpServer app = null!;
    ServiceProvider clientServices = null!;
    Type clientTransport = null!;
    HubHostInfo? knownHost;


    public static async Task<ScenarioTransportFixture> Create(string transport)
    {
        ScenarioConstants.RegisterJson();
        var fixture = new ScenarioTransportFixture();
        await fixture.Start(transport);
        return fixture;
    }


    public ScenarioContext CreateContext() => new(
        this.clientServices.GetRequiredService<IUniversalHubClient<IScenarioHub>>(),
        this.clientTransport,
        new ScenarioTarget(HostId, null),
        "Tester",
        this.workDirectory,
        knownHost: this.knownHost
    );


    async Task Start(string transport)
    {
        var multipeer = new FakeMultipeerNetwork();
        var nearby = new FakeNearbyNetwork();

        var builder = HttpServer.CreateBuilder();
        builder.Options.Port = 0;
        builder.Options.HideExceptionDetails = false;
        builder.Services.AddSingleton(NoBluetoothHosting.Create());
        builder.Services.AddScenarioHost();

        switch (transport)
        {
            case Http:
                builder.Services.AddUniversalServer(server => this.Server(server)
                    .Http(o =>
                    {
                        o.Advertise = false;
                        o.ManageHttpServer = false;
                    })
                    .AddHub<ScenarioHub>(ScenarioConstants.HubName, h => h.UseHttp(ScenarioConstants.MdnsServiceType)));
                break;

            case Multipeer:
                builder.Services.AddSingleton<IMultipeerLink>(multipeer);
                builder.Services.AddUniversalServer(server => this.Server(server)
                    .Multipeer(ScenarioConstants.MultipeerServiceType)
                    .AddHub<ScenarioHub>(ScenarioConstants.HubName, h => h.UseMultipeer()));
                break;

            case Nearby:
                builder.Services.AddSingleton<INearbyRadio>(nearby.CreateDevice());
                builder.Services.AddUniversalServer(server => this.Server(server)
                    .Nearby(ScenarioConstants.NearbyServiceId)
                    .AddHub<ScenarioHub>(ScenarioConstants.HubName, h => h.UseNearby()));
                break;

            default:
                throw new ArgumentException($"No fake for {transport}");
        }

        this.app = TestHttpServer.For(builder.Build());
        this.app.Services.StartScenarioHost();
        await this.app.Services.GetRequiredService<IUniversalHubHost>().Start();

        var client = new ServiceCollection().AddLogging();
        switch (transport)
        {
            case Http:
                this.clientTransport = typeof(HttpClientTransport);
                client.AddUniversalHubClient<IScenarioHub>(ScenarioConstants.HubName, o => o.UseHttp(
                    ScenarioConstants.MdnsServiceType,
                    h => h.MessageHandlerFactory = () => this.app.Server.CreateInMemoryHandler()
                ));
                this.knownHost = new HubHostInfo("ScenarioHost", "ScenarioHost", HostId).With(
                    typeof(HttpClientTransport),
                    new HttpHubEndpoint(new DiscoveredHttpServer("ScenarioHost", new Uri("http://localhost/hubs"), [], 80, new Dictionary<string, string>
                    {
                        ["hubs"] = ScenarioConstants.HubName,
                        ["proto"] = UniversalHubProtocol.Version.ToString(),
                        ["hostId"] = HostId
                    })),
                    []
                );
                break;

            case Multipeer:
                this.clientTransport = typeof(MultipeerClientTransport);
                client.AddSingleton<IMultipeerLink>(multipeer);
                client.AddUniversalHubClient<IScenarioHub>(ScenarioConstants.HubName, o => o.UseMultipeer(ScenarioConstants.MultipeerServiceType, mc => mc.DisplayName = "Tester"));
                break;

            case Nearby:
                this.clientTransport = typeof(NearbyClientTransport);
                client.AddSingleton<INearbyRadio>(nearby.CreateDevice());
                client.AddUniversalHubClient<IScenarioHub>(ScenarioConstants.HubName, o => o.UseNearby(ScenarioConstants.NearbyServiceId, nb => nb.EndpointName = "Tester"));
                break;
        }
        this.clientServices = client.BuildServiceProvider();
    }


    UniversalServerBuilder Server(UniversalServerBuilder server) => server.Configure(o =>
    {
        o.LocalName = "ScenarioHost";
        o.HostId = HostId;
        o.ConfigureForScenarios(this.filesDirectory);
    });


    public async ValueTask DisposeAsync()
    {
        await this.clientServices.DisposeAsync();
        await this.app.DisposeAsync();
        foreach (var dir in new[] { this.filesDirectory, this.workDirectory }.Where(Directory.Exists))
            Directory.Delete(dir, true);
    }
}
