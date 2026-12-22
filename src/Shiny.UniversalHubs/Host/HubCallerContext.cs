namespace Shiny.UniversalHubs;

internal interface IHubInternal
{
    void Initialize(HubCallerContext context, HubRuntime runtime);
    Task OnConnectedAsync();
    Task OnDisconnectedAsync(HubDisconnect disconnect);
    Task OnRenamedAsync(string? previousName);
}


public sealed class HubCallerContext
{
    readonly Action<string?> abort;

    /// <summary>
    /// The call of a hub that outlives calls (a game's), while the runtime is still to take its result
    /// </summary>
    internal HubCall? Answering { get; set; }


    internal HubCallerContext(HubConnectedClient client, Action<string?> abort, CancellationToken connectionAborted)
    {
        this.Client = client;
        this.abort = abort;
        this.ConnectionAborted = connectionAborted;
    }

    public string ConnectionId => this.Client.Id;
    public HubConnectedClient Client { get; }

    /// <summary>
    /// The user the calling connection belongs to (<see cref="HubConnectedClient.UserId"/>), null when it has none
    /// </summary>
    public string? UserId => this.Client.UserId;

    /// <summary>
    /// The device the calling connection comes from (<see cref="HubConnectedClient.Device"/>), null when the transport can't tell
    /// </summary>
    public HubDevice? Device => this.Client.Device;

    /// <summary>
    /// Who is signed in (<see cref="HubConnectedClient.User"/>) - null for nobody. <c>hub.RequireUser()</c> refuses such clients.
    /// </summary>
    public System.Security.Claims.ClaimsPrincipal? User => this.Client.User;

    /// <summary>
    /// Per connection state, kept for as long as the client is connected
    /// </summary>
    public IDictionary<string, object> Items => this.Client.Items;

    /// <summary>
    /// Cancelled when the client goes away
    /// </summary>
    public CancellationToken ConnectionAborted { get; }

    /// <summary>
    /// Ends this client's session (cooperative - the client library disconnects itself).
    /// Called from a hub method, it takes effect once that method's reply has been sent.
    /// </summary>
    public void Abort(string? reason = null) => this.abort(reason);
}
