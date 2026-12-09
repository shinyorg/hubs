using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.DevFlow.Agent;
using Shiny.UniversalHubs.Scenarios;

namespace Shiny.UniversalHubs.DeviceTests;

/// <summary>
/// Everything every head shares: the scenario host over all four transports, a client that can use any of them, and
/// the DevFlow agent with this app's extension. Each head's MauiProgram adds its platform's own setup first.
/// </summary>
public static class DeviceTestSetup
{
    public static MauiAppBuilder AddDeviceTests(this MauiAppBuilder builder, int agentPort)
    {
        // a new host per launch: the runner reads it back from /info
        var hostId = Guid.NewGuid().ToString("N");
        // short enough that flags + the 128-bit service UUID + the name fit one 31-byte advertisement (3 + 18 + 2 + 8): the
        // Mac advertises the name in the packet itself rather than the scan response, and a longer one pushed our UUID out
        var localName = $"u{DeviceTestPlatform.Name[0]}{hostId[..4]}";
        var filesDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "uht-files");

        builder.Logging.SetMinimumLevel(LogLevel.Debug);
        builder.Logging.AddSimpleConsole(o => o.TimestampFormat = "HH:mm:ss.fff ");
        // the runner fetches this one - it is the only log it gets from the iPhone
        var logBuffer = new DeviceLogBuffer();
        builder.Logging.AddProvider(logBuffer);
        builder.Services.AddSingleton(logBuffer);

        builder.Services.AddScenarioHost();
        builder.Services.AddUniversalServer(server => server
            .Configure(o =>
            {
                o.LocalName = localName;
                o.HostId = hostId;
                o.ConfigureForScenarios(filesDirectory);
            })
            // every transport's accept point, on real radios (Accept.HostProperties)
            .AcceptForScenarios()
            .Multipeer(ScenarioConstants.MultipeerServiceType)
            // Nearby is off here. The sample keeps it on Android (Android to Android, offline, at Wi-Fi Direct speed), but in
            // the device tests a Nearby cell needs two Android phones, and Nearby collides with the Bluetooth hub on both
            // platforms: on Apple its 20-23 character encoded local name leaves no room in the 31-byte advertisement, and
            // on Android it renames the phone's Bluetooth adapter to its endpoint info (80+ characters) while advertising.
            // Bring it back with per-cell isolation (the host advertising only the transport under test) - see the plan.
            // .Nearby(ScenarioConstants.NearbyServiceId)
            .AddHub<ScenarioHub>(ScenarioConstants.HubName, hub => hub
                .UseHttp(ScenarioConstants.MdnsServiceType, serverSentEvents: true)
                .UseMultipeer()
                // .UseNearby()   // off - see the server above
                .UseBluetoothLE(ScenarioConstants.ServiceUuid, ScenarioConstants.CharacteristicUuid))
            // a second hub on the same Bluetooth service: two hub clients on one device share its connection and L2CAP channels
            .AddHub<ScenarioSideHub>(ScenarioConstants.SideHubName, hub => hub
                .UseHttp(ScenarioConstants.MdnsServiceType, serverSentEvents: true)
                .UseMultipeer()
                .UseBluetoothLE(ScenarioConstants.ServiceUuid, ScenarioConstants.SideCharacteristicUuid))
        );

        // each run allows exactly one of these (HubConnectOptions.Allow) - registering all of them is what lets it pick
        builder.Services.AddUniversalHubClient<IScenarioHub>(ScenarioConstants.HubName, o =>
        {
            o.UseHttp(ScenarioConstants.MdnsServiceType)
                .UseHttpSse(ScenarioConstants.MdnsServiceType)
                .UseMultipeer(ScenarioConstants.MultipeerServiceType)
                // .UseNearby(ScenarioConstants.NearbyServiceId)   // off - see the server above
                .UseBluetoothLE(ScenarioConstants.ServiceUuid, ScenarioConstants.CharacteristicUuid);
            o.AutomaticReconnect = false;   // a scenario decides when to connect
        });

        builder.Services.AddUniversalHubClient<IScenarioSideHub>(ScenarioConstants.SideHubName, o =>
        {
            o.UseHttp(ScenarioConstants.MdnsServiceType)
                .UseHttpSse(ScenarioConstants.MdnsServiceType)
                .UseMultipeer(ScenarioConstants.MultipeerServiceType)
                .UseBluetoothLE(ScenarioConstants.ServiceUuid, ScenarioConstants.SideCharacteristicUuid);
            o.AutomaticReconnect = false;
        });

        builder.Services.AddSingleton<DeviceTestState>();
        builder.Services.AddSingleton<ScenarioDriver>();
        builder.Services.AddSingleton<MainPage>();

        builder.AddMauiDevFlowAgent(opts =>
        {
            opts.Port = agentPort;
            // the runner is this app's only driver - newer agents refuse its POSTs without a lease otherwise
            opts.RequireMutationLease = false;
            DevFlowScenarioExtension.Register(opts);
        });

        return builder;
    }
}
