using Shiny.UniversalHubs.Protocol;

namespace Shiny.UniversalHubs;

/// <summary>
/// Per hub settings
/// </summary>
public class HubOptions
{
    /// <summary>
    /// Maximum number of connected clients for this hub, null for no limit
    /// </summary>
    public int? MaxClients { get; set; } = 8;

    /// <summary>
    /// Optional gate for incoming clients - return a rejection reason to refuse, or null to accept. It runs before the hub
    /// knows the client (before GetUserId and OnConnectedAsync), and sees what the client sent
    /// (<see cref="HandshakeInfo.Properties"/>, eg. a token - a browser's WebSocket can't set headers, so credentials travel
    /// there) and what the host app attached when it accepted the connection (<see cref="HandshakeInfo.HostProperties"/>).
    /// Runs again with the new name when a client renames itself.
    /// </summary>
    public Func<HandshakeInfo, string?>? ValidateClient { get; set; }

    /// <summary>
    /// How many calls one client may have running at once, null for no limit. The next <see cref="MaxWaitingCalls"/> wait
    /// their turn, in order; past that a call fails with <see cref="HubRemoteException.TooManyCalls"/>. Streams are counted
    /// on their own (<see cref="MaxConcurrentStreams"/>), so long-running ones can't use this up.
    /// </summary>
    public int? MaxConcurrentCalls { get; set; } = 16;

    /// <summary>
    /// How many of a client's calls may wait for one of its running calls to finish
    /// </summary>
    public int MaxWaitingCalls { get; set; } = 64;

    /// <summary>
    /// How many streams one client may have running at once, null for no limit. Past it a stream waits like a call does.
    /// </summary>
    public int? MaxConcurrentStreams { get; set; } = 16;

    /// <summary>
    /// How many messages (calls, one-way calls and streams) one client may send each second, null (the default) for no
    /// limit. It may send a second's worth at once. Past it a call or stream fails with
    /// <see cref="HubRemoteException.TooManyCalls"/>, and a one-way call is dropped.
    /// </summary>
    public int? MaxMessagesPerSecond { get; set; }

    /// <summary>
    /// The largest <see cref="HubFile"/> a client may send, null for no limit. A bigger one is refused before the method
    /// runs, and one that turns out bigger is stopped.
    /// </summary>
    public long? MaxFileSize { get; set; } = HubLaneLimits.DefaultMaxFileSize;

    /// <summary>
    /// The largest packet of <see cref="HubMedia"/>, both ways
    /// </summary>
    public int MaxMediaPacketSize { get; set; } = HubLaneLimits.DefaultMaxPacketSize;

    /// <summary>
    /// How many <see cref="HubMedia"/> one client may have open at once
    /// </summary>
    public int MaxOpenMedia { get; set; } = HubLaneLimits.DefaultMaxMedia;

    /// <summary>
    /// Sends clients the type and message of every exception, not only a <see cref="HubException"/>'s - for development:
    /// they can hold file paths, database details and other things a client shouldn't see
    /// </summary>
    public bool DetailedErrors { get; set; }

    internal List<HubFilterRegistration> Filters { get; } = new();

    /// <summary>
    /// A part of the library that happens to be a hub (the mesh's links) - none of the app's filters' business
    /// </summary>
    internal bool IsInternal { get; set; }

    /// <summary>
    /// Creates the hubs that outlive a call - null when each call gets its own
    /// </summary>
    internal Func<HubRuntime, IServiceProvider, IHubInstances>? CreateInstances { get; set; }

    /// <summary>
    /// The settings of a hub that is a game
    /// </summary>
    internal object? Game { get; set; }

    /// <summary>
    /// How long this hub holds a client whose link dropped, instead of the server's ResumeWindow
    /// </summary>
    internal TimeSpan? ResumeWindow { get; set; }

    /// <summary>
    /// What a dynamic hub's methods require, by name - null for every method
    /// </summary>
    internal IReadOnlyList<(string? Method, HubRequirement Requirement)> Requirements { get; set; } = [];

    /// <summary>
    /// Refuses clients nobody is signed in on (<see cref="HubConnectedClient.User"/>)
    /// </summary>
    public bool RequireUser { get; set; }

    /// <summary>
    /// Refuses clients on a device that isn't paired with this one
    /// </summary>
    public bool RequirePairing { get; set; }

    /// <summary>
    /// The hub is meant to be open to anyone who can reach it - silences the warning about a hub nothing guards
    /// </summary>
    public bool AllowAnyone { get; set; }
}


/// <summary>
/// Settings shared by every hub and every transport on this host
/// </summary>
public class UniversalServerOptions
{
    /// <summary>
    /// The host's name: sent to clients in every handshake, and advertised by the transports that advertise (keep it short
    /// over BLE - a 31 byte advertisement has little room). Null for none.
    /// </summary>
    public string? LocalName { get; set; }

    internal List<HubFilterRegistration> Filters { get; } = new();

    /// <summary>
    /// Identifies this host across transports, so a client that sees it over several shows it once. Defaults to a new id
    /// each time the app starts - persist one for a stable id.
    /// </summary>
    public string HostId { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>
    /// How long a client whose link dropped (out of range, its app went to the background) is held for it to come back
    /// as the same connection - same id, groups and Items, with the pushes it missed replayed. While it is held the hub
    /// still counts it in ConnectedClients and MaxClients, and OnDisconnectedAsync only runs if the window runs out.
    /// Covers every first-party transport (BLE, HTTP, Multipeer, Nearby). Zero turns it off.
    /// </summary>
    public TimeSpan ResumeWindow { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Pushes kept for a held client. One that misses more than this can't be given everything, so it is let go
    /// (OnDisconnectedAsync runs) rather than resumed with a gap.
    /// </summary>
    public int ResumeBufferSize { get; set; } = 128;

    /// <summary>
    /// Which user a connection belongs to - what <c>Clients.User(id)</c>, <c>Clients.Users(...)</c> and
    /// <c>IHubContext.DisconnectUser</c> address. Runs once per connection, when the client connects (before
    /// OnConnectedAsync), on every transport; null means no user. The default is the id of whoever signed in
    /// (<see cref="HubConnectedClient.User"/>): the name identifier or <c>sub</c> claim, else the name.
    /// </summary>
    public Func<HubConnection, string?>? GetUserId { get; set; }

    /// <summary>
    /// How long the host waits for a client to answer a client call (a contract delegate property, eg.
    /// <c>await Clients.Caller.ConfirmMove(...)</c>) before it gives up with a TimeoutException. A link that drops fails the
    /// call at once. Zero or less waits for as long as the client stays connected.
    /// </summary>
    public TimeSpan ClientCallTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long the app's acceptor (<see cref="IHubAcceptor"/>, <c>server.Accept(...)</c>) gets to answer before the peer is
    /// refused - long enough for a person to compare Nearby's digits, short enough that a peer isn't left hanging. The
    /// client's own connect timeout has to cover it too. Zero or less waits for as long as the peer does.
    /// </summary>
    public TimeSpan AcceptTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a peer that connected has to send its handshake before it is dropped. The time the acceptor takes doesn't
    /// count (that is <see cref="AcceptTimeout"/>). Zero or less waits forever.
    /// </summary>
    public TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How many peers may be connected without having finished their handshake - for each hub over HTTP and in
    /// Bluetooth's GATT frames, for each transport otherwise. One more drops the oldest of them, so idle connections can't keep real clients out.
    /// </summary>
    public int MaxPendingHandshakes { get; set; } = 32;

    /// <summary>
    /// How much may wait to be sent to one client before it is disconnected as <see cref="HubDisconnectReason.TooSlow"/>.
    /// Only reliable messages count: a <see cref="HubDelivery.Latest"/> push replaces the one before it, so it never piles
    /// up. Over HTTP and the Bluetooth L2CAP link; Multipeer and Nearby hand messages to the operating system at once.
    /// </summary>
    public long MaxQueuedBytes { get; set; } = PeerSendQueue.DefaultMaxQueuedBytes;

    /// <summary>
    /// Gate for file transfers, on every transport - return false to refuse. The rest of the rules are the
    /// <see cref="EnableFileTransfers"/> settings: directory, uploads/downloads allowed, overwrite and MaxUploadSize.
    /// </summary>
    [Obsolete("Take or return a HubFile in a hub method, and check there instead. Goes in the next major version.")]
    public Func<Shiny.UniversalHubs.UniversalHubFileRequest, bool>? AuthorizeFile { get; set; }

    /// <summary>
    /// File transfer settings, null when disabled
    /// </summary>
    public HubFileTransferOptions? FileTransfers { get; private set; }

    /// <summary>
    /// Serves file uploads and downloads on every transport that can carry them (L2CAP over BLE, in-band over HTTP,
    /// Multipeer and Nearby).
    /// </summary>
    [Obsolete("Take or return a HubFile in a hub method instead. Goes in the next major version.")]
    public UniversalServerOptions EnableFileTransfers(string rootDirectory, Action<HubFileTransferOptions>? configure = null)
    {
        var options = new HubFileTransferOptions(rootDirectory);
        configure?.Invoke(options);
        this.FileTransfers = options;
        return this;
    }

    /// <summary>
    /// Media channel settings, null when disabled
    /// </summary>
    public HubMediaChannelOptions? MediaChannels { get; private set; }

    /// <summary>
    /// Serves media channels (<see cref="IHubMediaChannel"/>) on every transport that can carry them - a second L2CAP
    /// PSM over BLE, a WebSocket over HTTP, the peer link itself over Multipeer and Nearby. Each connected client may open
    /// one, beside its hub connection, for live audio and video. Hubs see them through
    /// <see cref="IHubContext{THub}.MediaChannelOpened"/>.
    /// </summary>
    /// <param name="maxPacketSize">The largest packet either side may send</param>
    [Obsolete("Return a HubMedia from a hub method instead. Goes in the next major version.")]
    public UniversalServerOptions EnableMediaChannels(int maxPacketSize = 128 * 1024)
    {
        if (maxPacketSize < 1)
            throw new ArgumentOutOfRangeException(nameof(maxPacketSize), "Max packet size must be at least 1");

        this.MediaChannels = new HubMediaChannelOptions(maxPacketSize);
        return this;
    }
}


/// <summary>
/// Media channel settings - see <see cref="UniversalServerOptions.EnableMediaChannels"/>
/// </summary>
/// <param name="MaxPacketSize">The largest packet either side may send</param>
public sealed record HubMediaChannelOptions(int MaxPacketSize);


/// <summary>
/// A client opened its media channel
/// </summary>
/// <param name="Client">Whose channel it is</param>
/// <param name="Channel">The channel - its ConnectionId is the client's</param>
public sealed record HubMediaChannelEventArgs(HubConnectedClient Client, IHubMediaChannel Channel);


/// <summary>
/// File transfer settings, the same on every transport - see <see cref="UniversalServerOptions.EnableFileTransfers"/>
/// </summary>
public class HubFileTransferOptions(string rootDirectory)
{
    /// <summary>
    /// Uploads land here and downloads are served from here. Peer supplied names can never escape it.
    /// </summary>
    public string RootDirectory { get; } = rootDirectory;

    public bool AllowUploads { get; set; } = true;
    public bool AllowDownloads { get; set; } = true;
    public bool OverwriteExistingUploads { get; set; } = true;
    public long? MaxUploadSize { get; set; }
}


public sealed record HubFileTransferredEventArgs(
    HubConnectedClient? Client,
    string PeerIdentifier,
    HubTransferDirection Direction,
    string FileName,
    string LocalFilePath,
    long BytesTransferred,
    TimeSpan Elapsed
);

public sealed record HubFileProgressEventArgs(
    HubConnectedClient? Client,
    string PeerIdentifier,
    HubTransferDirection Direction,
    string FileName,
    HubTransferProgress Progress
);


/// <summary>
/// A filter as it was added - created once, however many hubs it runs on
/// </summary>
internal sealed class HubFilterRegistration(Func<IServiceProvider, IHubFilter> create)
{
    readonly object gate = new();
    IHubFilter? instance;
    IServiceProvider? owner;

    public IHubFilter Get(IServiceProvider services)
    {
        lock (this.gate)
        {
            // the same registrations may build more than one container
            if (this.instance == null || !ReferenceEquals(this.owner, services))
            {
                this.instance = create(services);
                this.owner = services;
            }
            return this.instance;
        }
    }
}


/// <summary>
/// A hub as its runtime knows it
/// </summary>
/// <param name="HubType">The hub's class - a stand-in for a hub added while the app runs</param>
/// <param name="Name">The hub's name - how clients ask for it on every transport</param>
/// <param name="Options">Its rules</param>
public sealed record HubDefinition(Type HubType, string Name, HubOptions Options);
