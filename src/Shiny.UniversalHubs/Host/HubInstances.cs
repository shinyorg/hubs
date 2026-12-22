namespace Shiny.UniversalHubs;

/// <summary>
/// What a hub knows about the call it is answering
/// </summary>
/// <param name="context">Who called - null when nobody did (a game's tick)</param>
/// <param name="scope">The clients the hub sees - null for all of them</param>
internal sealed class HubCall(HubRuntime runtime, HubCallerContext? context, HubScope? scope)
{
    public HubRuntime Runtime => runtime;
    public HubCallerContext? Context => context;
    public HubScope? Scope => scope;

    /// <summary>
    /// A call whose result the runtime hasn't taken yet: ending its client's connection waits for the reply, through the
    /// context's Abort
    /// </summary>
    public bool IsAnswering { get => Volatile.Read(ref this.answering); init => this.answering = value; }
    bool answering;


    /// <summary>
    /// Ends the caller's connection once its reply has gone, if the runtime is still to take the result (it reads the abort
    /// as it does): false when it has, and the reply is on its way
    /// </summary>
    public bool AbortAfterReply(string? reason)
    {
        lock (this)
        {
            if (!this.answering)
                return false;

            context!.Abort(reason);
            return true;
        }
    }


    /// <summary>
    /// The runtime has the result: an abort from now on comes too late for the reply
    /// </summary>
    public void Answered()
    {
        lock (this)
            this.answering = false;
    }

    // made when they are asked for
    public object? Clients { get; set; }
    public HubConnection? Connection { get; set; }
}


/// <summary>
/// Hubs that live longer than a call, each with clients of its own (a game's matches). A runtime with one of these asks it to
/// run what a client does, instead of creating a hub.
/// </summary>
internal interface IHubInstances
{
    /// <summary>
    /// A client is connecting: finds the hub it belongs to and runs its OnConnectedAsync. Throw to refuse the client, leaving
    /// nothing of it behind. Otherwise <see cref="Disconnected"/> follows one day.
    /// </summary>
    Task Connected(HostPeer peer, HubCallerContext context);
    Task Disconnected(HostPeer peer, HubCallerContext context, HubDisconnect disconnect);
    Task Renamed(HostPeer peer, HubCallerContext context, string? previousName);

    /// <summary>
    /// The client's link dropped, and it is held for it to come back - and then it did
    /// </summary>
    void Dropped(HostPeer peer);
    void Returned(HostPeer peer);

    Task<byte[]?> Invoke(HostPeer peer, HubCallerContext context, Func<object, Task<byte[]?>> call);
    IAsyncEnumerable<byte[]> Stream(HostPeer peer, HubCallerContext context, Func<object, IAsyncEnumerable<byte[]>> call, CancellationToken cancellationToken);

    /// <summary>
    /// The services of the client's hub
    /// </summary>
    IServiceProvider GetServices(HostPeer peer);

    /// <summary>
    /// The library's own calls, which the app's hub and filters never see - null for the app's
    /// </summary>
    byte[]? Answer(HostPeer peer, string method);
}


/// <summary>
/// A hub class that only works with <see cref="IHubInstances"/>
/// </summary>
internal interface IHubWithInstances;


/// <summary>
/// Some of a hub's clients, with groups of their own
/// </summary>
internal abstract class HubScope(HubRuntime runtime) : IGroupManager
{
    public abstract IEnumerable<HostPeer> Peers { get; }
    public abstract bool Contains(HostPeer peer);

    /// <summary>
    /// A group's name among everybody's
    /// </summary>
    public abstract string NameOf(string group);

    public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        => runtime.ReadyPeer(connectionId).Any(this.Contains) ? runtime.AddToGroupAsync(connectionId, this.NameOf(groupName), cancellationToken) : Task.CompletedTask;

    public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        => runtime.RemoveFromGroupAsync(connectionId, this.NameOf(groupName), cancellationToken);

    public IReadOnlyList<string> GetMembers(string groupName) => runtime.GetMembers(this.NameOf(groupName));
}


/// <summary>
/// A call that came before its client may make it. Nobody waits for a one-way call, so there it is only worth a debug line.
/// </summary>
internal sealed class HubTooEarlyException(string message) : HubException(message);


/// <summary>
/// A link that can wait with what it sends, so messages made one after the other go out in one frame
/// </summary>
internal interface IHoldsSends
{
    /// <summary>
    /// Nothing but answers to the link itself goes out until <see cref="ReleaseSends"/> - for as long as a tick takes, never longer
    /// </summary>
    void HoldSends();
    void ReleaseSends();
}
