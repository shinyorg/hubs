using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Shiny.UniversalHubs.Scenarios;
using Shiny.UniversalHubs.Tests;

namespace Shiny.UniversalHubs.AotTests;

/// <summary>
/// The whole scenario catalogue, in order on one client, over each transport
/// </summary>
static class ScenarioChecks
{
    const string HostId = "aot-host";
    public static readonly string[] Transports = ["Http", "HttpSse", "Multipeer", "Nearby", "BluetoothLE", "BluetoothGatt"];


    public static async Task<int> Run(string transport, bool paired = false)
    {
        var root = Path.Combine(Path.GetTempPath(), "universalhubs-aot", Guid.NewGuid().ToString("N"));
        ScenarioConstants.RegisterJson();

        var multipeer = new FakeMultipeerNetwork();
        var nearby = new FakeNearbyNetwork();
        var hosting = new FakeHostingManager();

        var hostServices = new ServiceCollection().AddLogging();
        hostServices.AddScenarioHost();
        var codes = new System.Collections.Concurrent.ConcurrentBag<string>();
        void Pair(HubPairingBuilder pairing) => pairing.Confirm((_, code, _) =>
        {
            codes.Add(code);
            return Task.FromResult(true);
        });
        hostServices.AddSingleton<IHubKeyStore>(new HubKeyFiles(Path.Combine(root, "host-keys")));
        hostServices.AddSingleton<IMultipeerLink>(multipeer);
        hostServices.AddSingleton<INearbyRadio>(nearby.CreateDevice());
        hostServices.AddSingleton<Shiny.BluetoothLE.Hosting.IBleHostingManager>(hosting);
        hostServices.AddUniversalServer(server =>
        {
            server
                .Configure(o =>
                {
                    o.LocalName = "ScenarioHost";
                    o.HostId = HostId;
                    o.ConfigureForScenarios(Path.Combine(root, "host"));
                })
                .AcceptForScenarios();
            if (paired)
                server.Pairing(Pair);
            AddHubs(server, transport, paired);
        });
        var host = hostServices.BuildServiceProvider();
        host.StartScenarioHost();
        await host.GetRequiredService<IUniversalHubHost>().Start();

        var clientServices = new ServiceCollection().AddLogging();
        clientServices.AddSingleton<IHubKeyStore>(new HubKeyFiles(Path.Combine(root, "client-keys")));
        clientServices.AddSingleton<IMultipeerLink>(multipeer);
        clientServices.AddSingleton<INearbyRadio>(nearby.CreateDevice());
        clientServices.AddSingleton<Shiny.BluetoothLE.IBleManager>(new FakeBleManager());
        clientServices.AddUniversalHubClient<IScenarioHub>(ScenarioConstants.HubName, o => AddTransport(paired ? o.Pairing(Pair) : o, transport, ScenarioConstants.CharacteristicUuid));
        clientServices.AddUniversalHubClient<IScenarioSideHub>(ScenarioConstants.SideHubName, o => AddTransport(paired ? o.Pairing(Pair) : o, transport, ScenarioConstants.SideCharacteristicUuid));
        var client = clientServices.BuildServiceProvider();

        var known = KnownHost(transport, host, hosting);
        ScenarioContext Context() => new(
            client.GetRequiredService<IUniversalHubClient<IScenarioHub>>(),
            ClientTransport(transport),
            new ScenarioTarget(HostId, null),
            "Tester",
            Path.Combine(root, "client"),
            knownHost: known,
            sideClient: client.GetRequiredService<IUniversalHubClient<IScenarioSideHub>>(),
            knownSideHost: known
        );

        var results = await ScenarioRunner.Run(
            Context,
            known == null ? ScenarioCatalog.All : ScenarioCatalog.All.Where(x => x.Area != "Discovery"),
            x => Report.Check($"{transport}{(paired ? " paired" : "")} {x.Name}", x.Outcome == ScenarioOutcome.Passed, x.Message, x.StackTrace)
        );

        await client.DisposeAsync();
        await host.DisposeAsync();
        if (Directory.Exists(root))
            Directory.Delete(root, true);
        var failed = results.Count(x => x.Outcome != ScenarioOutcome.Passed);
        if (paired)
            failed += Report.Check($"{transport} same code on both sides, once", codes.Count == 2 && codes.Distinct().Count() == 1);
        return failed;
    }


    static void AddHubs(UniversalServerBuilder server, string transport, bool paired)
    {
        switch (transport)
        {
            case "Http":
            case "HttpSse":
                server
                    .HttpServer(http =>
                    {
                        http.Options.Address = IPAddress.Loopback;
                        http.Options.Port = 0;
                    })
                    .Http(o => o.Advertise = false);
                break;
            case "Multipeer":
                server.Multipeer(ScenarioConstants.MultipeerServiceType);
                break;
            case "Nearby":
                server.Nearby(ScenarioConstants.NearbyServiceId);
                break;
            case "BluetoothGatt":
                server.BluetoothLE(o => o.L2CapLink = false);
                break;
        }
        server.AddHub<ScenarioHub>(ScenarioConstants.HubName, h => UseTransport(paired ? h.RequirePairing() : h, transport, ScenarioConstants.CharacteristicUuid));
        server.AddHub<ScenarioSideHub>(ScenarioConstants.SideHubName, h => UseTransport(paired ? h.RequirePairing() : h, transport, ScenarioConstants.SideCharacteristicUuid));
    }


    static void UseTransport(UniversalHubBuilder hub, string transport, string characteristic) => _ = transport switch
    {
        "Http" => hub.UseHttp(ScenarioConstants.MdnsServiceType).Compress<HttpHostTransport>(64),
        "HttpSse" => hub.UseHttpSse(ScenarioConstants.MdnsServiceType).Compress<HttpSseHostTransport>(64),
        "Multipeer" => hub.UseMultipeer().Compress<MultipeerHostTransport>(64),
        "Nearby" => hub.UseNearby().Compress<NearbyHostTransport>(64),
        _ => hub.UseBluetoothLE(ScenarioConstants.ServiceUuid, characteristic).Compress<BleHostTransport>(64)
    };


    static void AddTransport(UniversalHubClientOptions options, string transport, string characteristic) => _ = transport switch
    {
        "Http" => options.UseHttp(ScenarioConstants.MdnsServiceType),
        "HttpSse" => options.UseHttpSse(ScenarioConstants.MdnsServiceType),
        "Multipeer" => options.UseMultipeer(ScenarioConstants.MultipeerServiceType, o => o.DisplayName = "Tester"),
        "Nearby" => options.UseNearby(ScenarioConstants.NearbyServiceId, o => o.EndpointName = "Tester"),
        _ => options.UseBluetoothLE(ScenarioConstants.ServiceUuid, characteristic)
    };


    static Type ClientTransport(string transport) => transport switch
    {
        "Http" => typeof(HttpClientTransport),
        "HttpSse" => typeof(HttpSseClientTransport),
        "Multipeer" => typeof(MultipeerClientTransport),
        "Nearby" => typeof(NearbyClientTransport),
        _ => typeof(BleClientTransport)
    };


    // HTTP is reached by address (no mDNS here) and the Bluetooth fake has no scan; the others are discovered
    static HubHostInfo? KnownHost(string transport, IServiceProvider host, FakeHostingManager hosting) => transport switch
    {
        "Http" => HttpHubHost.FromUrl(new Uri(host.GetRequiredService<HttpHostTransport>().ListenUrls[0])),
        "HttpSse" => HttpHubHost.FromUrl(new Uri(host.GetRequiredService<HttpSseHostTransport>().ListenUrls[0])),
        "BluetoothLE" or "BluetoothGatt" => new HubHostInfo("ScenarioHost", "ScenarioHost", HostId).With(
            typeof(BleClientTransport),
            new BleHubEndpoint(new FakeBlePeripheral(hosting, "scenario-host-ble", "ScenarioHost"), "ScenarioHost", -50),
            []
        ),
        _ => null
    };
}


static class Report
{
    public static int Check(string name, bool passed, string? message = null, string? detail = null)
    {
        Console.WriteLine(passed ? $"  ok    {name}" : $"  FAIL  {name}: {message}\n{detail}");
        return passed ? 0 : 1;
    }
}
