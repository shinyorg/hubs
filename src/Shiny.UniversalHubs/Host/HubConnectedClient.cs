using System.Collections.Concurrent;

namespace Shiny.UniversalHubs;

/// <summary>
/// A client that has completed the handshake with a hub
/// </summary>
public sealed class HubConnectedClient
{
    internal HubConnectedClient(string id, string? name, string? appVersion, IReadOnlyDictionary<string, string> properties, int mtu)
    {
        this.Id = id;
        this.Name = name;
        this.AppVersion = appVersion;
        this.Properties = properties;
        this.Mtu = mtu;
    }

    /// <summary>
    /// The connection id - over BLE, the platform's identifier for the central the client first connected through. It stays
    /// the same when the client resumes after a dropped link, on whichever central it comes back on.
    /// </summary>
    public string Id { get; }
    /// <summary>
    /// The name the client gave in its handshake, or its latest rename
    /// </summary>
    public string? Name { get; internal set; }
    public string? AppVersion { get; }

    /// <summary>
    /// The user this connection belongs to - what <c>Clients.User(id)</c> addresses. Set once, when the client connects,
    /// by <see cref="UniversalServerOptions.GetUserId"/>: by default the authenticated name of the request an HTTP client
    /// connected with, and null on transports that have no user (BLE, Multipeer, Nearby) unless the app says otherwise.
    /// </summary>
    public string? UserId { get; internal set; }

    /// <summary>
    /// Who is signed in on this connection: the user its access token gave (<c>server.Authenticate(...)</c>), else the login
    /// of the HTTP request it came in on. Null for nobody. A renewed token updates it, always for the same user.
    /// </summary>
    public System.Security.Claims.ClaimsPrincipal? User { get; internal set; }

    /// <summary>
    /// What the client sent in its handshake (<c>HubConnectOptions.Properties</c>) - the client's word, so verify anything
    /// you rely on (eg. a token, in ValidateClient). For values you can trust, see <see cref="HostProperties"/>.
    /// </summary>
    public IReadOnlyDictionary<string, string> Properties { get; }

    /// <summary>
    /// What the host app attached to the connection when it accepted it - eg. the device id it authenticated before handing
    /// the request to <c>HttpHostTransport.AcceptAsync</c>. Set before ValidateClient, GetUserId and OnConnectedAsync run,
    /// and kept when the client resumes. Empty on transports (and accepts) that attach none.
    /// </summary>
    public IReadOnlyDictionary<string, string> HostProperties { get; internal set; } = EmptyProperties;

    internal static readonly IReadOnlyDictionary<string, string> EmptyProperties = new Dictionary<string, string>();
    /// <summary>
    /// The ATT MTU of the client's BLE link when it connected (frames are this minus 3 bytes), 0 for a client on another
    /// transport
    /// </summary>
    public int Mtu { get; internal set; }

    /// <summary>
    /// What the transport knows about the client's link, by type - the BLE central, the HTTP request, the Multipeer or
    /// Nearby peer; null when its transport has no such thing. A client that resumed is on the link it came back on.
    /// </summary>
    public T? Get<T>() where T : class => this.Channel?.GetFeature(typeof(T)) as T;

    /// <summary>
    /// The device the client connects from, null when its transport can't tell (HTTP and Multipeer, unless it paired). A device
    /// with several hubs open has the same one in each: <see cref="IUniversalHubHost.ConnectionsOf"/> lists them. A client
    /// that resumed is on the device's new link.
    /// </summary>
    public HubDevice? Device => HubRuntime.DeviceOfClient(this.Channel);
    public DateTimeOffset ConnectedAt { get; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// How the hub reaches the client right now - set by the runtime, changes when the client resumes on a new link
    /// </summary>
    internal IHubPeerChannel? Channel { get; set; }

    /// <summary>
    /// The client said in its handshake that it answers client calls - an older one doesn't
    /// </summary>
    internal bool AcceptsClientCalls { get; set; }

    /// <summary>
    /// Your own per connection state
    /// </summary>
    public ConcurrentDictionary<string, object> Items { get; } = new();

    public override string ToString() => $"{this.Name ?? "(unnamed)"} [{this.Id}]";
}
