using System.Text.Json.Serialization;

namespace Shiny.UniversalHubs.Scenarios;

/// <summary>
/// The hub every scenario runs against. Besides plain calls it lets a client ask the host what the host saw (a file's
/// size and hash, whether its FileTransferred fired, how a client left) - so a scenario checks both sides over the hub
/// itself, the same way in-process and between two devices.
/// </summary>
[UniversalHubContract]
public interface IScenarioHub
{
    Task<string> Echo(string value);
    Task<string?> WhoAmI();
    Task<string> HostId();

    /// <summary>The transport the host's acceptor accepted the caller on (its "accepted-by" host property) - null when it had no acceptor</summary>
    Task<string?> AcceptedBy();
    Task Fail(string message);

    Task PushSequence(int count);
    IAsyncEnumerable<int> Count(int to, CancellationToken cancellationToken);

    /// <summary>Writes a file of random bytes into the host's files, for a client to download</summary>
    Task<HostFileReport> CreateFile(string fileName, long size);

    /// <summary>What the host holds under that name</summary>
    Task<HostFileReport> DescribeFile(string fileName);

    /// <summary>Waits (up to timeoutMs) for the host's FileTransferred for that file and direction</summary>
    Task<bool> WaitForTransfer(string fileName, HubTransferDirection direction, int timeoutMs);

    /// <summary>How the last client by that name left, or null while it hasn't</summary>
    Task<string?> LastDisconnect(string clientName);

    Task Kick(string reason);

    /// <summary>Pushes count numbers, then asks the caller's Question handler and returns its answer - or the failure's message, prefixed "failed:"</summary>
    Task<string> AskMe(string question, int pushesFirst);

    /// <summary>A one-way call</summary>
    void Note(int number);

    /// <summary>What <see cref="Note"/> was called with, in order</summary>
    Task<int[]> Notes();

    /// <summary>The device this client calls from, as the host can tell it, and the hubs it has open there</summary>
    Task<DeviceReport> MyDevice();

    /// <summary>Pushes 1 to count as <see cref="Position"/>, as fast as it can</summary>
    Task PushPositions(int count);

    /// <summary>Reads a file the client sends as an argument</summary>
    Task<HostFileReport> TakeFile(HubFile file);

    /// <summary>A file of random bytes as a result, its hash in its properties ("sha256")</summary>
    Task<HubFile> GiveFile(int size);

    /// <summary>Adds up a stream the client sends</summary>
    Task<long> Sum(IAsyncEnumerable<int> numbers);

    /// <summary>A media pipe that sends every packet back</summary>
    Task<HubMedia> OpenEcho();

    event Action<int> Numbered;

    /// <summary>Only the newest matters, for each of two things (the first argument)</summary>
    [HubDelivery(HubDelivery.Latest, Key = 0)]
    event Action<string, int> Position;

    /// <summary>A client call: the host asks, the client answers</summary>
    Func<string, Task<string>> Question { get; set; }
}


public sealed record HostFileReport(bool Exists, long Length, string? Sha256);


/// <param name="Known">The host can tell the device apart</param>
/// <param name="Hubs">The hubs it has open on the host, by name</param>
public sealed record DeviceReport(bool Known, bool Paired, string[] Hubs);


/// <summary>
/// A second hub on the same host (and, over Bluetooth, the same GATT service) - for the scenarios where two hub clients
/// on one device share its connection and L2CAP channels
/// </summary>
[UniversalHubContract]
public interface IScenarioSideHub
{
    Task<string> Ping();
}


public class ScenarioSideHub : UniversalHub<IScenarioSideHub>
{
    public Task<string> Ping() => Task.FromResult("pong");
}


[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(int[]))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(HubTransferDirection))]
[JsonSerializable(typeof(HostFileReport))]
[JsonSerializable(typeof(DeviceReport))]
public partial class ScenarioJsonContext : JsonSerializerContext;


/// <summary>
/// The names and ids every side of the scenarios agrees on
/// </summary>
public static class ScenarioConstants
{
    public const string HubName = "scenarios";
    public const string ServiceUuid = "8f1c0001-6a3b-4c2d-9e10-0b5d2a7c4e01";
    public const string CharacteristicUuid = "8f1c0002-6a3b-4c2d-9e10-0b5d2a7c4e01";
    public const string SideHubName = "scenarios-side";
    public const string SideCharacteristicUuid = "8f1c0003-6a3b-4c2d-9e10-0b5d2a7c4e01";
    public const string MdnsServiceType = "_uhtest._tcp";
    public const string MultipeerServiceType = "uhtest-mc";
    public const string NearbyServiceId = "org.shiny.universalhubs.devicetests";

    // files up to the largest scenario (5 MB) plus headroom
    public const long MaxUploadSize = 16 * 1024 * 1024;
    public const int MaxMediaPacketSize = 64 * 1024;

    static int registered;

    /// <summary>
    /// Registers the scenario records with Shiny's JSON serializer - once per process
    /// </summary>
    public static void RegisterJson()
    {
        if (Interlocked.Exchange(ref registered, 1) == 0)
            Json.AddContext(ScenarioJsonContext.Default);
    }
}
