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
    public const string HttpSse = "HttpSse";
    public const string Multipeer = "Multipeer";
    public const string Nearby = "Nearby";

    public static readonly string[] All = [BluetoothLE, Http, HttpSse, Multipeer, Nearby];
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


/// <param name="Current">The scenario running now</param>
/// <param name="Step">What it is doing ("connecting", "uploading 37%"), when it has said</param>
/// <param name="CurrentStarted">When it started - for an elapsed time while a long one runs</param>
public sealed record ScenarioRunStatus(
    string? RunId,
    bool Running,
    int Total,
    string? Current,
    List<ScenarioRunResult> Results,
    string? Step = null,
    DateTimeOffset? CurrentStarted = null
);


/// <summary>
/// A slice of an app's own log (/log?since=n)
/// </summary>
/// <param name="Next">The sequence number to ask from next time</param>
/// <param name="Lines">The lines from the requested one on</param>
/// <param name="Dropped">Lines the app no longer held when asked - the reader fell behind its buffer</param>
public sealed record DeviceLog(long Next, List<string> Lines, long Dropped);


[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
)]
[JsonSerializable(typeof(DeviceInfo))]
[JsonSerializable(typeof(ScenarioRunRequest))]
[JsonSerializable(typeof(ScenarioRunStarted))]
[JsonSerializable(typeof(ScenarioRunStatus))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(DeviceLog))]
public partial class DeviceTestJsonContext : JsonSerializerContext;
