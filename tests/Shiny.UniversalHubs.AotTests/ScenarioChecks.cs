using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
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
    public static readonly string[] Transports = ["Http", "HttpSse", "Multipeer", "Nearby", "BluetoothLE", "BluetoothGatt", "AspNetCore", "AspNetCoreSse", "AspNetCoreHttp2"];


    public static async Task<int> Run(string transport, bool paired = false)
    {
        var root = Path.Combine(Path.GetTempPath(), "universalhubs-aot", Guid.NewGuid().ToString("N"));
        ScenarioConstants.RegisterJson();

        var multipeer = new FakeMultipeerNetwork();
        var nearby = new FakeNearbyNetwork();
        var hosting = new FakeHostingManager();

        // ASP.NET Core's hubs are on Kestrel, on a loopback port, started with the app
        var web = transport.StartsWith("AspNetCore", StringComparison.Ordinal) ? WebApplication.CreateSlimBuilder() : null;
        web?.Logging.ClearProviders();
        // WebSockets over HTTP/2 without TLS: on an endpoint that speaks nothing else
        web?.WebHost.UseKestrel(k => k.Listen(IPAddress.Loopback, 0, x =>
        {
            if (transport == "AspNetCoreHttp2")
                x.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http2;
        }));
        var hostServices = web?.Services ?? new ServiceCollection();
        hostServices.AddLogging();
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
                })
                .AcceptForScenarios();
            if (paired)
                server.Pairing(Pair);
            AddHubs(server, transport, paired);
        });
        WebApplication? app = null;
        ServiceProvider? container = null;
        IServiceProvider host;
        if (web != null)
        {
            app = web.Build();
            app.UseWebSockets();
            app.MapUniversalHubs();
            host = app.Services;
            host.StartScenarioHost();
            await app.StartAsync();
        }
        else
        {
            container = ((IServiceCollection)hostServices).BuildServiceProvider();
            host = container;
            host.StartScenarioHost();
            await host.GetRequiredService<IUniversalHubHost>().Start();
        }

        var clientServices = new ServiceCollection().AddLogging();
        clientServices.AddSingleton<IHubKeyStore>(new HubKeyFiles(Path.Combine(root, "client-keys")));
        clientServices.AddSingleton<IMultipeerLink>(multipeer);
        clientServices.AddSingleton<INearbyRadio>(nearby.CreateDevice());
        clientServices.AddSingleton<Shiny.BluetoothLE.IBleManager>(new FakeBleManager());
        clientServices.AddUniversalHubClient<IScenarioHub>(ScenarioConstants.HubName, o => AddTransport(paired ? o.Pairing(Pair) : o, transport, ScenarioConstants.CharacteristicUuid));
        clientServices.AddUniversalHubClient<IScenarioSideHub>(ScenarioConstants.SideHubName, o => AddTransport(paired ? o.Pairing(Pair) : o, transport, ScenarioConstants.SideCharacteristicUuid));
        var client = clientServices.BuildServiceProvider();

        var known = app != null ? HttpHubHost.FromUrl(new Uri(app.Urls.First())) : KnownHost(transport, host, hosting);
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
        if (container != null)
            await container.DisposeAsync();
        if (app != null)
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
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
            case "AspNetCore":
            case "AspNetCoreSse":
            case "AspNetCoreHttp2":
                server.AspNetCore(o => o.KeepAliveInterval = TimeSpan.FromSeconds(5));
                break;
        }
        server.AddHub<ScenarioHub>(ScenarioConstants.HubName, h => UseTransport(paired ? h.RequirePairing() : h, transport, ScenarioConstants.CharacteristicUuid));
        server.AddHub<ScenarioSideHub>(ScenarioConstants.SideHubName, h => UseTransport(paired ? h.RequirePairing() : h, transport, ScenarioConstants.SideCharacteristicUuid));
    }


    static void UseTransport(UniversalHubBuilder hub, string transport, string characteristic) => _ = transport switch
    {
        "Http" => hub.UseHttp(ScenarioConstants.MdnsServiceType).Compress<HttpHostTransport>(64),
        "HttpSse" => hub.UseHttpSse(ScenarioConstants.MdnsServiceType).Compress<HttpSseHostTransport>(64),
        "AspNetCore" or "AspNetCoreHttp2" => hub.UseAspNetCore().Compress<AspNetCoreHostTransport>(64),
        "AspNetCoreSse" => hub.UseAspNetCoreSse().Compress<AspNetCoreSseHostTransport>(64),
        "Multipeer" => hub.UseMultipeer().Compress<MultipeerHostTransport>(64),
        "Nearby" => hub.UseNearby().Compress<NearbyHostTransport>(64),
        _ => hub.UseBluetoothLE(ScenarioConstants.ServiceUuid, characteristic).Compress<BleHostTransport>(64)
    };


    static void AddTransport(UniversalHubClientOptions options, string transport, string characteristic) => _ = transport switch
    {
        "Http" => options.UseHttp(ScenarioConstants.MdnsServiceType),
        "HttpSse" or "AspNetCoreSse" => options.UseHttpSse(ScenarioConstants.MdnsServiceType),
        "AspNetCore" => options.UseHttp(ScenarioConstants.MdnsServiceType),
        "AspNetCoreHttp2" => options.UseHttp(ScenarioConstants.MdnsServiceType, h => h.Http2 = true),
        "Multipeer" => options.UseMultipeer(ScenarioConstants.MultipeerServiceType, o => o.DisplayName = "Tester"),
        "Nearby" => options.UseNearby(ScenarioConstants.NearbyServiceId, o => o.EndpointName = "Tester"),
        _ => options.UseBluetoothLE(ScenarioConstants.ServiceUuid, characteristic)
    };


    static Type ClientTransport(string transport) => transport switch
    {
        "Http" => typeof(HttpClientTransport),
        "HttpSse" or "AspNetCoreSse" => typeof(HttpSseClientTransport),
        "AspNetCore" or "AspNetCoreHttp2" => typeof(HttpClientTransport),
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
