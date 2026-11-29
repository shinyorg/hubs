using System.Text.Json.Serialization;

namespace Shiny.UniversalHubs.DeviceTests;

// Wire contracts between the device-test app (every head) and the runner - linked into both. The app serves them
// through its DevFlow extension at /api/v1/ext/org.shiny.universalhubs.devicetests.

public static class DeviceTestConstants
{
    public const string ExtensionNamespace = "org.shiny.universalhubs.devicetests";
    public const string ExtensionRoot = "/api/v1/ext/" + ExtensionNamespace;

    public const string AppId = "org.shiny.universalhubs.devicetests";

    // apart from Shiny's device tests (9301-9303), so both suites can run on one machine
    public const int IosAgentPort = 9311;
    public const int MacOSAgentPort = 9312;
    public const int AndroidAgentPort = 9313;
}


/// <summary>
/// Transport names as the runner and the app say them - mapped to the transport types on each side
/// </summary>
public static class TransportNames
{
    public const string BluetoothLE = "BluetoothLE";
    public const string Http = "Http";
    public const string Multipeer = "Multipeer";
    public const string Nearby = "Nearby";

    public static readonly string[] All = [BluetoothLE, Http, Multipeer, Nearby];
}


/// <summary>
/// Whether this device can take part over a transport: as the host (is it serving the scenario hub over it?) and as
/// the client (can it scan and connect over it?). <paramref name="Problem"/> says why not, for the runner's preflight.
/// </summary>
public sealed record TransportState(string Name, bool HostRunning, bool ClientSupported, string? Problem);


/// <param name="BleName">The name this device's Bluetooth advertisement carries - LocalName on Apple platforms, the
/// phone's own Bluetooth name on Android (which can't advertise a name of the app's choosing). Bluetooth discovery
/// matches a host by it, having no HostId to go by.</param>
public sealed record DeviceInfo(
    string Platform,
    string HostId,
    string LocalName,
    List<TransportState> Transports,
    string? BleName = null
);


public sealed record ScenarioRunRequest(
    string Transport,
    string? TargetHostId,
    string? TargetName,
    string? Filter,
    double Patience
);


public sealed record ScenarioRunStarted(string RunId, int Total);


public sealed record ScenarioRunResult(
    string Name,
    bool Passed,
    double DurationMs,
    string? Message,
    string? StackTrace,
    string[] Log,
    Dictionary<string, double> Metrics
);


public sealed record ScenarioRunStatus(
    string? RunId,
    bool Running,
    int Total,
    string? Current,
    List<ScenarioRunResult> Results
);


[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
)]
[JsonSerializable(typeof(DeviceInfo))]
[JsonSerializable(typeof(ScenarioRunRequest))]
[JsonSerializable(typeof(ScenarioRunStarted))]
[JsonSerializable(typeof(ScenarioRunStatus))]
[JsonSerializable(typeof(List<string>))]
public partial class DeviceTestJsonContext : JsonSerializerContext;
