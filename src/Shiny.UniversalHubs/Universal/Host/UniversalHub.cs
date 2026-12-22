using System.Collections.Concurrent;

namespace Shiny.UniversalHubs;

/// <summary>
/// A client connected to a hub, over any transport
/// </summary>
/// <param name="Id">The connection id - the central's id over BLE, <c>ws:{id}</c> over HTTP, <c>sse:{id}</c> over HTTP without WebSockets, <c>mc:{id}</c> over Multipeer, <c>nb:{id}</c> over Nearby</param>
/// <param name="Transport">
/// The transport the client is connected through right now (<c>connection.Transport is BleHostTransport</c>) - null for a
/// client connected through a channel outside the universal host
/// </param>
/// <param name="Client">The client's handshake details and per connection state</param>
public sealed record HubConnection(string Id, IHubTransport? Transport, HubConnectedClient Client)
{
    /// <summary>
    /// Your own state for this connection, kept for as long as it is connected - the same bag on every transport
    /// (<see cref="HubConnectedClient.Items"/>). Not to be confused with <see cref="HubConnectedClient.Properties"/>,
    /// the read-only values the client sent in its handshake.
    /// </summary>
    public IDictionary<string, object> Properties => this.Client.Items;

    /// <summary>
    /// The user this connection belongs to (<see cref="HubConnectedClient.UserId"/>), null when it has none
    /// </summary>
    public string? UserId => this.Client.UserId;

    /// <summary>
    /// The device the connection comes from (<see cref="HubConnectedClient.Device"/>), null when the transport can't tell
    /// </summary>
    public HubDevice? Device => this.Client.Device;

    /// <summary>
    /// Who is signed in (<see cref="HubConnectedClient.User"/>) - null for nobody. <c>hub.RequireUser()</c> refuses such clients.
    /// </summary>
    public System.Security.Claims.ClaimsPrincipal? User => this.Client.User;

    /// <summary>
    /// What the host app attached to this connection when it accepted it (<see cref="HubConnectedClient.HostProperties"/>,
    /// eg. through <c>HttpHostTransport.AcceptAsync</c>) - trusted, unlike the client's handshake Properties
    /// </summary>
    public IReadOnlyDictionary<string, string> HostProperties => this.Client.HostProperties;

    /// <summary>
    /// What the transport knows about the client's link, by type - eg. the BLE central (connection.Peripheral()), the HTTP
    /// request (connection.HttpContext()), the Multipeer or Nearby peer. Null when the transport has no such thing.
    /// </summary>
    public T? Get<T>() where T : class => this.Client.Get<T>();

    /// <summary>
    /// Prefixed to the session id to make an HTTP connection id
    /// </summary>
    internal const string HttpPrefix = "ws:";

    /// <summary>
    /// Prefixed to the line id to make the connection id of an HTTP client without a WebSocket (Server-Sent Events + POST)
    /// </summary>
    internal const string HttpSsePrefix = "sse:";

    /// <summary>
    /// Prefixed to the session id to make the connection id of a WebSocket on ASP.NET Core
    /// </summary>
    internal const string AspNetCorePrefix = "aspws:";

    /// <summary>
    /// Prefixed to the line id to make the connection id of an ASP.NET Core client without a WebSocket
    /// </summary>
    internal const string AspNetCoreSsePrefix = "aspsse:";

    /// <summary>
    /// Prefixed to the session id to make a Multipeer connection id
    /// </summary>
    internal const string MultipeerPrefix = "mc:";

    /// <summary>
    /// Prefixed to the session id to make a Nearby connection id
    /// </summary>
    internal const string NearbyPrefix = "nb:";

    /// <summary>
    /// Prefixed to the session id to make the connection id of a client on the Bluetooth L2CAP link
    /// </summary>
    internal const string BleLinkPrefix = "bl:";

    public static HubConnection From(HubConnectedClient client) => new(client.Id, client.Channel?.Transport, client);

    public override string ToString() => $"{this.Client.Name ?? "(unnamed)"} [{this.Id}] over {this.Transport?.DisplayName ?? "an external channel"}";
}


/// <summary>
/// Base class for a hub. <typeparamref name="TContract"/> is the [UniversalHubContract] interface - implement its methods as public
/// methods on the hub (a trailing CancellationToken parameter is optional). A new hub instance is created, in its own DI
/// scope, for every invocation - keep state in singletons or <see cref="HubCallerContext.Items"/>. The same hub serves
/// clients on every transport it is set up with.
/// </summary>
public abstract class UniversalHub<TContract> : IHubInternal where TContract : class
{
    HubCall? call;

    /// <summary>
    /// The call being answered. A hub answers one; one that lives longer (a game) says which it is at.
    /// </summary>
    internal virtual HubCall Call => this.call!;

    /// <summary>
    /// The client that made the call
    /// </summary>
    public HubCallerContext Context => this.Call.Context ?? throw new InvalidOperationException("No client is behind this - there is only a Context in a client's call or one of its events");

    /// <summary>
    /// Push targets - eg. Clients.All.SomethingHappened(...), Clients.Others..., Clients.Group("x")...
    /// </summary>
    public IHubCallerClients<HubPush<TContract>> Clients => (IHubCallerClients<HubPush<TContract>>)(this.Call.Clients ??= CreateClients(this.Call));

    static HubCallerClients<HubPush<TContract>> CreateClients(HubCall call)
        => new(call.Runtime, target => new HubPush<TContract>(target, call.Runtime.Serializer), call.Context?.ConnectionId ?? String.Empty, call.Scope);

    public IGroupManager Groups => this.Call.Scope ?? this.Call.Runtime.Groups;

    /// <summary>
    /// The client that made the call, and the transport it is connected over
    /// </summary>
    public HubConnection Connection => this.Call.Connection ??= HubConnection.From(this.Context.Client);

    /// <summary>
    /// Runs once a client completes its handshake, on any transport, and before it is told it is connected
    /// </summary>
    public virtual Task OnConnectedAsync(HubConnection connection) => Task.CompletedTask;

    /// <summary>
    /// Runs when a client leaves (disconnect, host disconnect or connection loss), on any transport, with why
    /// (<see cref="HubDisconnect.Reason"/>) and any message. Group membership is still intact.
    /// </summary>
    public virtual Task OnDisconnectedAsync(HubConnection connection, HubDisconnect disconnect) => Task.CompletedTask;

    /// <summary>
    /// Runs when a connected client renames itself, after ValidateClient accepted the new name and before the client is
    /// told. <see cref="HubCallerContext.Client"/> already has the new name. Throw to refuse the rename - the name is put
    /// back and the client gets the exception's message.
    /// </summary>
    public virtual Task OnRenamedAsync(string? previousName) => Task.CompletedTask;


    void IHubInternal.Initialize(HubCallerContext context, HubRuntime runtime) => this.call = new HubCall(runtime, context, null);

    Task IHubInternal.OnConnectedAsync() => this.OnConnectedAsync(this.Connection);

    Task IHubInternal.OnDisconnectedAsync(HubDisconnect disconnect) => this.OnDisconnectedAsync(this.Connection, disconnect);
}
