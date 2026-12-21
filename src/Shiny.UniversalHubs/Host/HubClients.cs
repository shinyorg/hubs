namespace Shiny.UniversalHubs;

public interface IHubClients<T>
{
    T All { get; }
    T AllExcept(params IEnumerable<string> excludedConnectionIds);
    T Client(string connectionId);
    T Clients(params IEnumerable<string> connectionIds);
    T Group(string groupName);
    T Groups(params IEnumerable<string> groupNames);
    T GroupExcept(string groupName, params IEnumerable<string> excludedConnectionIds);

    /// <summary>
    /// Every connection of a user (<see cref="HubConnectedClient.UserId"/>), on every transport - user ids are compared
    /// case-sensitively
    /// </summary>
    T User(string userId);

    /// <summary>
    /// Every connection of any of these users
    /// </summary>
    T Users(params IEnumerable<string> userIds);
}


public interface IHubCallerClients<T> : IHubClients<T>
{
    T Caller { get; }
    T Others { get; }
    T OthersInGroup(string groupName);
}


public interface IGroupManager
{
    Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default);
    Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Connection ids currently in a group
    /// </summary>
    IReadOnlyList<string> GetMembers(string groupName);
}


/// <summary>
/// A resolved set of recipients. The generated push extensions (eg. push.StateChanged(state)) send through this.
/// </summary>
public readonly struct HubPush<TContract> where TContract : class
{
    readonly PushTarget target;
    readonly IHubSerializer serializer;

    internal HubPush(PushTarget target, IHubSerializer serializer)
    {
        this.target = target;
        this.serializer = serializer;
    }

    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public HubArgumentWriter CreateArguments() => new(this.serializer);

    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public Task Send(string eventName, HubArgumentWriter arguments, CancellationToken cancellationToken = default)
        => this.target.Send(eventName, arguments, default, cancellationToken);

    /// <summary>
    /// Sends an event marked <see cref="HubDeliveryAttribute"/>
    /// </summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public Task Send(string eventName, HubArgumentWriter arguments, HubMessageDelivery delivery, CancellationToken cancellationToken = default)
        => this.target.Send(eventName, arguments, delivery, cancellationToken);

    /// <summary>
    /// Calls a client handler and returns its answer - used by the generated client call extensions
    /// </summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public async Task<T> Call<T>(string name, HubArgumentWriter arguments, CancellationToken cancellationToken = default)
    {
        var answer = await this.target.Call(name, arguments, cancellationToken).ConfigureAwait(false);
        return answer.Serializer.Deserialize<T>(answer.Data.Span);
    }

    internal async Task<ReadOnlyMemory<byte>> CallSerialized(string name, HubArgumentWriter arguments, CancellationToken cancellationToken)
        => (await this.target.Call(name, arguments, cancellationToken).ConfigureAwait(false)).Data;

    /// <summary>
    /// Calls a client handler that returns Task and waits for it to finish - used by the generated client call extensions
    /// </summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public Task Call(string name, HubArgumentWriter arguments, CancellationToken cancellationToken = default)
        => this.target.Call(name, arguments, cancellationToken);

    /// <summary>
    /// Calls a client handler that returns a file - used by the generated client call extensions
    /// </summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public async Task<HubFile?> CallFile(string name, HubArgumentWriter arguments, CancellationToken cancellationToken = default)
    {
        var answer = await this.target.Call(name, arguments, cancellationToken).ConfigureAwait(false);
        return HubLaneHandle.Read(answer.Data) is { } handle ? HubFile.Receive(answer.Lanes, handle) : null;
    }

    /// <summary>
    /// Calls a client handler that returns media - used by the generated client call extensions
    /// </summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public async Task<HubMedia?> CallMedia(string name, HubArgumentWriter arguments, CancellationToken cancellationToken = default)
    {
        var answer = await this.target.Call(name, arguments, cancellationToken).ConfigureAwait(false);
        return HubLaneHandle.Read(answer.Data) is { } handle ? HubMedia.Join(answer.Lanes, handle) : null;
    }
}


/// <summary>
/// A client's answer, in the format its connection uses
/// </summary>
internal readonly record struct ClientAnswer(ReadOnlyMemory<byte> Data, IHubSerializer Serializer, HubLanes Lanes);


internal sealed class PushTarget(HubRuntime runtime, Func<IEnumerable<HostPeer>> recipients)
{
    public Task Send(string eventName, HubArgumentWriter arguments, HubMessageDelivery delivery, CancellationToken cancellationToken)
        => runtime.Push(eventName, arguments, delivery, recipients(), cancellationToken);

    public Task<ClientAnswer> Call(string name, HubArgumentWriter arguments, CancellationToken cancellationToken)
        => runtime.CallClient(name, arguments, recipients(), cancellationToken);
}


internal class HubClients<T>(HubRuntime runtime, Func<PushTarget, T> factory, HubScope? scope = null) : IHubClients<T>
{
    protected HubRuntime Runtime => runtime;
    IEnumerable<HostPeer> Peers => scope?.Peers ?? runtime.ReadyPeers;
    IEnumerable<HostPeer> Here(IEnumerable<HostPeer> peers) => scope == null ? peers : peers.Where(scope.Contains);
    // a group's members joined it here
    IEnumerable<HostPeer> InGroups(IEnumerable<string> names) => runtime.PeersInGroups(scope == null ? names : names.Select(scope.NameOf));
    protected T Create(Func<IEnumerable<HostPeer>> recipients) => factory(new PushTarget(runtime, recipients));

    public T All => this.Create(() => this.Peers);

    public T AllExcept(params IEnumerable<string> excludedConnectionIds)
    {
        var excluded = ToSet(excludedConnectionIds);
        return this.Create(() => this.Peers.Where(x => !excluded.Contains(x.Id)));
    }

    public T Client(string connectionId) => this.Create(() => this.Here(runtime.ReadyPeer(connectionId)));

    public T Clients(params IEnumerable<string> connectionIds)
    {
        var ids = ToSet(connectionIds);
        return this.Create(() => this.Here(runtime.ReadyPeersById(ids)));
    }

    public T Group(string groupName) => this.Create(() => this.InGroups([groupName]));

    public T Groups(params IEnumerable<string> groupNames)
    {
        var names = groupNames.ToList();
        return this.Create(() => this.InGroups(names));
    }

    public T GroupExcept(string groupName, params IEnumerable<string> excludedConnectionIds)
    {
        var excluded = ToSet(excludedConnectionIds);
        return this.Create(() => this.InGroups([groupName]).Where(x => !excluded.Contains(x.Id)));
    }

    public T User(string userId)
    {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        return this.Users(userId);
    }

    public T Users(params IEnumerable<string> userIds)
    {
        ArgumentNullException.ThrowIfNull(userIds);
        var users = new HashSet<string>(userIds, StringComparer.Ordinal);
        return this.Create(() => this.Here(runtime.PeersOfUsers(users)));
    }

    protected static HashSet<string> ToSet(IEnumerable<string> ids) => new(ids, StringComparer.OrdinalIgnoreCase);
}


internal sealed class HubCallerClients<T>(HubRuntime runtime, Func<PushTarget, T> factory, string callerId, HubScope? scope = null)
    : HubClients<T>(runtime, factory, scope), IHubCallerClients<T>
{
    public T Caller => this.Client(callerId);
    public T Others => this.AllExcept(callerId);
    public T OthersInGroup(string groupName) => this.GroupExcept(groupName, callerId);
}
