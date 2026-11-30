using Microsoft.Extensions.Logging;
using Shiny.UniversalHubs.Scenarios;

namespace Shiny.UniversalHubs.DeviceTests;

/// <summary>
/// This device's side of the matrix: it hosts the scenario hub over every transport it has, all the time, and reports
/// which ones are actually running (Bluetooth off, a permission refused, a transport this platform lacks) so the runner's
/// preflight can fail with the reason instead of a scenario timing out.
/// </summary>
public sealed class DeviceTestState(
    IUniversalHubHost host,
    IUniversalHubClient<IScenarioHub> client,
    UniversalServerOptions server,
    ILogger<DeviceTestState> logger
)
{
    readonly SemaphoreSlim gate = new(1);
    Task? started;


    public Task EnsureStarted() => this.started ??= this.StartHosting();


    // each transport on its own, side by side and with a time limit: one that hangs (a permission prompt nobody answers,
    // a radio that never powers on) must not hold up the others - preflight reports it instead
    async Task StartHosting()
    {
        var supported = host.Transports.Where(x => x.IsSupported).Select(x => x.GetType()).ToList();
        await Task.WhenAll(supported.Select(this.StartTransport)).ConfigureAwait(false);
        logger.LogInformation(
            "Hosting {Hub} as {Name} ({HostId}) over {Transports}",
            ScenarioConstants.HubName,
            server.LocalName,
            server.HostId,
            String.Join(", ", host.RunningTransports.Select(x => x.GetType().Name))
        );
    }


    async Task StartTransport(Type transport)
    {
        try
        {
            await host.Start([transport]).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            logger.LogInformation("{Transport} started", transport.Name);
        }
        catch (TimeoutException)
        {
            logger.LogWarning("{Transport} didn't start within 30s", transport.Name);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "{Transport} failed to start", transport.Name);
        }
    }


    public async Task<DeviceInfo> GetInfo()
    {
        await this.gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await this.EnsureStarted().ConfigureAwait(false);
            var transports = TransportNames.All.Select(this.Describe).ToList();
            return new DeviceInfo(DeviceTestPlatform.Name, server.HostId, server.LocalName ?? "", transports, BleName());
        }
        finally
        {
            this.gate.Release();
        }
    }


    // Android advertises the phone's own Bluetooth name (it can't advertise one of the app's choosing); Apple the LocalName
    string? BleName()
    {
#if ANDROID
        var manager = (Android.Bluetooth.BluetoothManager?)Android.App.Application.Context.GetSystemService(Android.Content.Context.BluetoothService);
        return manager?.Adapter?.Name;
#else
        return server.LocalName;
#endif
    }


    TransportState Describe(string name)
    {
        var hostType = DeviceTransports.HostType(name);
        var clientType = DeviceTransports.ClientType(name);
        var hostRunning = host.RunningTransports.Any(x => x.GetType() == hostType);
        var clientSupported = client.Transports.Any(x => x.GetType() == clientType && x.IsSupported);

        string? problem = null;
        if (!clientSupported)
            problem = $"{name} isn't available to clients on {DeviceTestPlatform.Name}";
        else if (!hostRunning)
            problem = $"{name} hosting didn't start on {DeviceTestPlatform.Name} - is it on, and is the app allowed to use it?";

        return new TransportState(name, hostRunning, clientSupported, problem);
    }
}


/// <summary>
/// Transport names to types, on the host and the client
/// </summary>
public static class DeviceTransports
{
    public static Type HostType(string name) => name switch
    {
        TransportNames.BluetoothLE => typeof(BleHostTransport),
        TransportNames.Http => typeof(HttpHostTransport),
        TransportNames.HttpSse => typeof(HttpSseHostTransport),
        TransportNames.Multipeer => typeof(MultipeerHostTransport),
        TransportNames.Nearby => typeof(NearbyHostTransport),
        _ => throw new ArgumentException($"Unknown transport '{name}'")
    };

    public static Type ClientType(string name) => name switch
    {
        TransportNames.BluetoothLE => typeof(BleClientTransport),
        TransportNames.Http => typeof(HttpClientTransport),
        TransportNames.HttpSse => typeof(HttpSseClientTransport),
        TransportNames.Multipeer => typeof(MultipeerClientTransport),
        TransportNames.Nearby => typeof(NearbyClientTransport),
        _ => throw new ArgumentException($"Unknown transport '{name}'")
    };

    // Bluetooth and Multipeer are slower to find and move bytes than Wi-Fi - the runner can raise it further
    public static double DefaultPatience(string name) => name == TransportNames.BluetoothLE ? 4 : 1;
}


public static class DeviceTestPlatform
{
#if ANDROID
    public const string Name = "android";
#elif IOS
    public const string Name = "ios";
#else
    public const string Name = "macos";
#endif
}
