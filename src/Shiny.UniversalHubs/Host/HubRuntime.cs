using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shiny.UniversalHubs.Protocol;

namespace Shiny.UniversalHubs;

/// <summary>
/// Transport independent runtime for one hub - admits clients, runs hub methods, delivers pushes, holds dropped clients
/// for resume and tracks groups. Every transport reaches it as an <see cref="IHubEndpoint"/> - BLE through
/// <see cref="FrameHostSession"/>.
/// </summary>
internal sealed partial class HubRuntime : IGroupManager, IHubEndpoint
{
    // by connection id: clients with a live link - the ones a transport can reach right now
    readonly ConcurrentDictionary<string, HostPeer> peers = new(StringComparer.OrdinalIgnoreCase);

    // connections the host let go on purpose, by a hash of their resume token, until their resume window is up: a client
    // that missed the hang-up (its link was down) is told so when it comes back, rather than refused as if the host had
    // restarted - which it would take as a reason to connect again
    readonly ConcurrentDictionary<string, (long Until, HubDisconnectReason Reason)> endedOnPurpose = new(StringComparer.Ordinal);
    const int MaxEndedOnPurpose = 10_000;
    // by connection id: every admitted client, including one held for resume (it has no link until it comes back)
    readonly ConcurrentDictionary<string, HostPeer> connections = new(StringComparer.OrdinalIgnoreCase);
    // group name -> connection id -> the peer that joined: a client leaving takes out only its own entries, never a later
    // connection's that reuses its id (BLE's central UUID)
    readonly ConcurrentDictionary<string, ConcurrentDictionary<string, HostPeer>> groups = new(StringComparer.Ordinal);
    // makes the MaxClients check and the add one step
    readonly object admitGate = new();
    readonly HubDefinition registration;
    readonly IHubDispatcher dispatcher;
    readonly IServiceProvider services;
    readonly HubProtocolOptions options;
    readonly ILogger? logger;
    readonly Func<object>? createHub;
    readonly HubSerializers serializers;
    CancellationTokenSource lifetime = new();


    public HubRuntime(
        HubDefinition registration,
        IHubDispatcher dispatcher,
        IServiceProvider services,
        HubProtocolOptions options,
        IHubSerializer serializer,
        ILogger? logger,
        string? name = null,
        Func<object>? createHub = null,
        HubSerializers? serializers = null
    )
    {
        this.registration = registration;
        this.Name = name ?? registration.HubType.Name;
        this.createHub = createHub;
        this.dispatcher = dispatcher;
        this.services = services;
        this.options = options;
        this.Serializer = serializer;
        this.serializers = serializers ?? new HubSerializers([serializer]);
        this.logger = logger;
        this.Numbers = dispatcher.Names.Select((x, i) => (Name: x, Number: i + 1)).ToFrozenDictionary(x => x.Name, x => x.Number, StringComparer.Ordinal);
        this.Metrics = HubMetrics.From(services);
        this.Metrics.Track(this);
    }


    /// <summary>
    /// Where this hub is measured - the container's instruments
    /// </summary>
    internal HubMetrics Metrics { get; }

    /// <summary>
    /// From how long a call is logged as slow - null for never (<see cref="UniversalServerOptions.SlowCallThreshold"/>)
    /// </summary>
    public TimeSpan? SlowCalls { get; set; }


    public HubDefinition Registration => this.registration;

    /// <summary>
    /// The hub's name in logs and errors - its class name, or the name a handler hub was added under
    /// </summary>
    public string Name { get; }
    public Type ContractType => this.dispatcher.ContractType;
    public IHubSerializer Serializer { get; }
    public IGroupManager Groups => this;

    /// <summary>
    /// A stopped hub refuses handshakes - its characteristic may still exist when it shares a service with a running hub
    /// </summary>
    public bool IsRunning { get; set; }

    /// <summary>
    /// What runs around each call - null for nothing
    /// </summary>
    public HubFilters? Filters { get; init; }

    /// <summary>
    /// Hubs that outlive a call - null when each call gets its own
    /// </summary>
    public IHubInstances? Instances { get; set; }

    public string? HostName { get; set; }

    /// <summary>
    /// How long a client whose link dropped is held for it to resume, zero for never (<see cref="UniversalServerOptions.ResumeWindow"/>)
    /// </summary>
    public TimeSpan ResumeWindow { get; set; }

    /// <summary>
    /// Pushes kept for a held client (<see cref="UniversalServerOptions.ResumeBufferSize"/>)
    /// </summary>
    public int ResumeBufferSize { get; set; } = 128;

    /// <summary>
    /// Which user a connection belongs to (<see cref="UniversalServerOptions.GetUserId"/>) - null for the default, the
    /// authenticated name of the connection's ClaimsPrincipal
    /// </summary>
    public Func<HubConnection, string?>? GetUserId { get; set; }

    /// <summary>
    /// How long a client call waits for the answer (<see cref="UniversalServerOptions.ClientCallTimeout"/>)
    /// </summary>
    public TimeSpan ClientCallTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Peers with a live link - the ones a transport can reach right now
    /// </summary>
    public IEnumerable<HostPeer> Peers => this.peers.Values;

    /// <summary>
    /// Admitted clients, held ones included - pushes to a held client are kept for its resume
    /// </summary>
    // the dictionary's own enumerator: lock-free and no snapshot copy, unlike Values, which matters once per push
    public IEnumerable<HostPeer> ReadyPeers => this.connections.Select(x => x.Value).Where(x => x.Client != null);


    /// <summary>
    /// The admitted client with this connection id, held ones included - a lookup, not a scan
    /// </summary>
    public IEnumerable<HostPeer> ReadyPeer(string connectionId)
        => this.connections.TryGetValue(connectionId, out var peer) && peer.Client != null ? [peer] : [];


    /// <summary>
    /// The admitted clients with these connection ids, held ones included
    /// </summary>
    public IEnumerable<HostPeer> ReadyPeersById(IEnumerable<string> connectionIds)
        => connectionIds.SelectMany(this.ReadyPeer);


    /// <summary>
    /// The admitted clients - held ones included - that belong to one of these users
    /// </summary>
    public IEnumerable<HostPeer> PeersOfUsers(IReadOnlySet<string> userIds)
        => this.ReadyPeers.Where(x => x.Client!.UserId is { } user && userIds.Contains(user));
    public IReadOnlyList<HubConnectedClient> Clients => this.ReadyPeers.Select(x => x.Client!).ToList();

    public event EventHandler<HubConnectedClient>? ClientConnected;
    public event EventHandler<HubClientDisconnectedEventArgs>? ClientDisconnected;
    public event EventHandler<HubClientRenamedEventArgs>? ClientRenamed;


    /// <summary>
    /// The admitted clients - held ones too - whose last channel <paramref name="channel"/> recognizes: one transport's own
    /// </summary>
    public IReadOnlyList<string> ConnectionIds(Func<IHubPeerChannel?, bool> channel)
        => this.connections.Values.Where(x => x.Client != null && channel(x.Channel)).Select(x => x.Id).ToList();


    public HubConnectedClient? FindClient(string connectionId)
        => this.connections.TryGetValue(connectionId, out var peer) ? peer.Client : null;


    /// <summary>
    /// A peer by connection id - admitted, or still being admitted
    /// </summary>
    HostPeer? Find(string connectionId)
        => this.connections.TryGetValue(connectionId, out var peer) ? peer : this.peers.TryGetValue(connectionId, out peer) ? peer : null;


    /// <summary>
    /// A link is gone - the peer unsubscribed, disconnected or was removed. A client whose link dropped (rather than one
    /// that left or was disconnected) is held for <see cref="ResumeWindow"/> when it can resume.
    /// </summary>
    public void OnPeerGone(string connectionId, HubDisconnect disconnect)
    {
        if (!this.peers.TryRemove(connectionId, out var peer))
            return;

        if (this.CanHold(peer, disconnect))
            this.Hold(peer, disconnect);
        else
            this.End(peer, disconnect);
    }


    bool CanHold(HostPeer peer, HubDisconnect disconnect)
        => peer.Client != null
           && peer.ResumeToken != null
           && this.ResumeWindow > TimeSpan.Zero
           && disconnect.Reason is HubDisconnectReason.ClientTimeout or HubDisconnectReason.ConnectionFailed;


    /// <summary>
    /// Keeps a client whose link dropped - in ConnectedClients, its groups and MaxClients - and keeps what is pushed to it,
    /// until it resumes or the window runs out
    /// </summary>
    void Hold(HostPeer peer, HubDisconnect disconnect)
    {
        if (peer.BeginHold(disconnect) is not { } generation)
            return;

        // what was under way on the old link can't be answered on it - the transport cancels it, and the client has
        // failed those calls itself
        peer.Lanes?.Detach();
        this.Instances?.Dropped(peer);
        this.logger?.LogInformation("Holding {Client} on {Hub} for {Window} to resume: {Reason}", peer.Client, this.Name, this.ResumeWindow, disconnect);
        this.Metrics.Resume(this.Name, peer.Channel, "held");
        this.ExpireLater(peer, generation);
    }


    /// <summary>
    /// Lets the client go when this hold is still on once the window is up - a later hold has its own timer
    /// </summary>
    void ExpireLater(HostPeer peer, int generation)
    {
        var window = this.ResumeWindow;
        _ = Task.Run(async () =>
        {
            await Task.Delay(window).ConfigureAwait(false);
            if (peer.TryExpireHold(generation) is { } reason)
            {
                this.logger?.LogInformation("{Client} did not resume on {Hub} in time", peer.Client, this.Name);
                this.Metrics.Resume(this.Name, peer.Channel, "expired");
                this.End(peer, reason);
            }
        });
    }


    /// <summary>
    /// The client is gone for good: OnDisconnectedAsync runs and it leaves its groups
    /// </summary>
    void End(HostPeer peer, HubDisconnect disconnect)
    {
        var announced = peer.MarkGone();
        this.peers.TryRemove(new KeyValuePair<string, HostPeer>(peer.Id, peer));
        peer.Abort();
        peer.Lanes?.Close(new HubDisconnectedException("The client has disconnected", disconnect));
        if (peer.Client == null || !this.RemoveConnection(peer))
            return;

        var client = peer.Client;
        this.logger?.LogInformation("Client {Client} left {Hub}: {Reason}", client, this.Name, disconnect);
        this.Metrics.ConnectionEnded(this.Name, peer.Channel, client.ConnectedAt, disconnect);
        this.Forget(peer, client, disconnect, announced);
    }


    /// <summary>
    /// OnDisconnectedAsync, then the client leaves its groups - and ClientDisconnected when ClientConnected was raised for it
    /// </summary>
    void Forget(HostPeer peer, HubConnectedClient client, HubDisconnect disconnect, bool announced)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await this.RunLifecycle(peer, client, hub => hub.OnDisconnectedAsync(disconnect), (hubs, context) => hubs.Disconnected(peer, context, disconnect)).ConfigureAwait(false);
            }
            finally
            {
                this.LeaveGroups(peer);
                if (announced)
                    this.ClientDisconnected?.Invoke(this, new HubClientDisconnectedEventArgs(client, disconnect));
            }
        });
    }


    /// <summary>
    /// Takes out this peer's group entries - not those of a later connection with the same id
    /// </summary>
    void LeaveGroups(HostPeer peer)
    {
        var mine = new KeyValuePair<string, HostPeer>(peer.Id, peer);
        foreach (var group in this.groups)
            group.Value.TryRemove(mine);
    }


    public Task Push(string eventName, HubArgumentWriter arguments, HubMessageDelivery delivery, IEnumerable<HostPeer> recipients, CancellationToken cancellationToken)
    {
        // Encoded here, before anything waits, so a value changed after the push doesn't change it - and once for each format
        // the recipients use, normally one. Immutable, so every recipient (and every held buffer) can share it. A game pushes
        // many times a second to everyone, so there is nothing here that allocates for each client.
        QueuedSend? item = null;
        IHubSerializer? format = null;
        Dictionary<IHubSerializer, QueuedSend>? others = null;
        List<Task>? waiting = null;
        foreach (var peer in recipients)
        {
            if (peer.Client != null && !(delivery.IsReplaceable && peer.IsHeld))
            {
                var wanted = peer.Serializer ?? this.Serializer;
                if (!ReferenceEquals(wanted, format))
                {
                    others ??= new(ReferenceEqualityComparer.Instance);
                    if (!others.TryGetValue(wanted, out item))
                    {
                        item = new QueuedSend(FrameKind.Push, eventName, arguments.ToArray(wanted), delivery);
                        others.Add(wanted, item);
                    }
                    format = wanted;
                }

                var sending = delivery.IsReplaceable ? this.DeliverState(peer, item!, cancellationToken) : this.Deliver(peer, item!, cancellationToken);
                if (!sending.IsCompletedSuccessfully)
                    (waiting ??= new()).Add(sending);
            }
        }
        return waiting == null ? Task.CompletedTask : Task.WhenAll(waiting);
    }


    /// <summary>
    /// Sends a push that a newer one may replace. While the client's earlier sends are still going out (a radio that takes its
    /// time), only the newest of each state waits for its turn. One that can't be sent is gone: a newer one follows.
    /// </summary>
    Task DeliverState(HostPeer peer, QueuedSend item, CancellationToken cancellationToken)
    {
        if (peer.ReplaceWaiting(item))
        {
            this.Metrics.Replaced();
            return Task.CompletedTask;
        }

        if (!peer.SendLock.Wait(0, CancellationToken.None))
            return peer.StartWaiting(item) ? this.DeliverStateLater(peer, item, cancellationToken) : Task.CompletedTask;

        Task sending;
        try
        {
            sending = this.DeliverLocked(peer, item, cancellationToken);
        }
        catch (Exception ex)
        {
            peer.SendLock.Release();
            this.logger?.LogDebug(ex, "Failed to send {Event} to {Client}", item.Name, peer.Client);
            return Task.CompletedTask;
        }
        if (!sending.IsCompletedSuccessfully)
            return this.FinishState(peer, item, sending);

        peer.SendLock.Release();
        return Task.CompletedTask;
    }


    async Task DeliverStateLater(HostPeer peer, QueuedSend item, CancellationToken cancellationToken)
    {
        try
        {
            await peer.SendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // a newer push may have left its value with this one and returned: it still goes out
            if (peer.CancelWaiting(item) is { } newer)
                _ = this.DeliverNewer(peer, newer);
            throw;
        }

        // whatever is newest by now
        var newest = peer.TakeWaiting(item);
        await this.FinishState(peer, newest, peer.IsHeld ? Task.CompletedTask : null, cancellationToken).ConfigureAwait(false);
    }


    async Task DeliverNewer(HostPeer peer, QueuedSend item)
    {
        try
        {
            await this.DeliverStateLater(peer, item, this.lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // the hub is stopping
        }
    }


    // under the peer's send lock, which it lets go
    async Task FinishState(HostPeer peer, QueuedSend item, Task? sending, CancellationToken cancellationToken = default)
    {
        try
        {
            await (sending ?? this.DeliverLocked(peer, item, cancellationToken)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.logger?.LogDebug(ex, "Failed to send {Event} to {Client}", item.Name, peer.Client);
        }
        finally
        {
            peer.SendLock.Release();
        }
    }


    /// <summary>
    /// Calls a client handler on the one client <paramref name="recipients"/> names and waits for its answer. The call goes
    /// out under the client's send lock, so it arrives after the pushes made before it.
    /// </summary>
    public async Task<ClientAnswer> CallClient(string name, HubArgumentWriter arguments, IEnumerable<HostPeer> recipients, CancellationToken cancellationToken)
    {
        var targets = recipients.Where(x => x.Client != null).Distinct().Take(2).ToList();
        if (targets.Count != 1)
        {
            throw new InvalidOperationException(targets.Count == 0
                ? $"No client to call {name} on - the connection or user isn't connected to {this.Name}"
                : $"{name} is a client call with an answer, so it needs exactly one client (Caller, Client(id), or a user with one connection) - these recipients are more than one");
        }

        var peer = targets[0];
        var client = peer.Client!;
        if (!client.AcceptsClientCalls)
            throw new HubException($"{client} can't answer client calls - its UniversalHubs library is older than client calls");

        // it reads nothing before the reply that names its format, and that waits for OnConnectedAsync
        if (peer.AwaitsFormat && !peer.IsAnnounced)
            throw new InvalidOperationException($"{name} can't be called before {client} has connected - it offered several serializers and learns which one this hub picked once OnConnectedAsync is done");

        var serializer = peer.Serializer ?? this.Serializer;
        var lanes = peer.Lanes!;
        var payload = arguments.ToArray(serializer, lanes);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, peer.Aborted, this.lifetime.Token);
        if (this.ClientCallTimeout > TimeSpan.Zero)
            LaneTimeout.Start(cts, this.ClientCallTimeout, arguments.Lanes);

        Task<ReadOnlyMemory<byte>> answer;
        var answered = false;
        var measure = this.Metrics.StartClientCall(this.Name, name, peer.Channel);
        Exception? failure = null;
        try
        {
            await peer.SendLock.WaitAsync(cts.Token).ConfigureAwait(false);
            try
            {
                // a held client has no link - it couldn't answer, and a call is never replayed
                if (peer.IsHeld || peer.Channel is not { } channel)
                    throw new HubDisconnectedException($"{client}'s link dropped - it can't take {name} until it is back");

                answer = await channel.Call(name, payload, cts.Token).ConfigureAwait(false);
            }
            finally
            {
                peer.SendLock.Release();
            }
            var data = await answer.ConfigureAwait(false);
            answered = true;
            await arguments.FileSettled().ConfigureAwait(false);
            return new ClientAnswer(data, serializer, lanes);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && cts.IsCancellationRequested)
        {
            failure = peer.Aborted.IsCancellationRequested || this.lifetime.IsCancellationRequested
                ? new HubDisconnectedException($"{client} disconnected before it answered {name}")
                : new TimeoutException($"{client} did not answer {name} within {this.ClientCallTimeout}");
            throw failure;
        }
        catch (Exception ex)
        {
            failure = ex;
            throw;
        }
        finally
        {
            if (!answered)
                arguments.StopLanes(new HubException($"{name} was not answered"));
            this.Metrics.EndClientCall(measure, failure);
        }
    }


    /// <summary>
    /// Sends a push or host rename to one client - or keeps it for the resume when the client is held. Under the peer's
    /// send lock, so a client gets them in the order they were made, replays first.
    /// </summary>
    async Task Deliver(HostPeer peer, QueuedSend item, CancellationToken cancellationToken)
    {
        var overflowed = false;
        try
        {
            await peer.SendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var buffered = peer.TryBuffer(item, this.ResumeBufferSize);
                if (buffered == HoldBuffer.NotHeld)
                {
                    try
                    {
                        await this.DeliverLocked(peer, item, cancellationToken).ConfigureAwait(false);
                        peer.Delivered();
                    }
                    catch when (peer.TryBuffer(item, this.ResumeBufferSize) is var late && late != HoldBuffer.NotHeld)
                    {
                        // the link died under this send and the client is held now - it gets this on resume
                        overflowed = late == HoldBuffer.Overflow;
                    }
                    catch (Exception ex) when (this.ResumeWindow > TimeSpan.Zero && peer.ResumeToken != null && peer.KeepLost(item, this.ResumeBufferSize))
                    {
                        // the link is dying and nothing has said so yet (the client can notice first): kept for the hold
                        // that follows, and replayed on the resume
                        this.logger?.LogDebug(ex, "{Event} to {Client} is kept for a resume: its link failed", item.Name ?? item.Kind.ToString(), peer.Client);
                    }
                }
                else
                {
                    overflowed = buffered == HoldBuffer.Overflow;
                }
            }
            finally
            {
                peer.SendLock.Release();
            }
        }
        catch (Exception ex)
        {
            this.logger?.LogWarning(ex, "Failed to send {Event} to {Client}", item.Name ?? item.Kind.ToString(), peer.Client);
        }

        if (overflowed && peer.TryExpireHold() is { } reason)
        {
            this.logger?.LogInformation("{Client} missed more than {Size} pushes while away - letting it go", peer.Client, this.ResumeBufferSize);
            this.End(peer, reason);
        }
    }


    // under the peer's send lock
    Task DeliverLocked(HostPeer peer, QueuedSend item, CancellationToken cancellationToken)
    {
        if (peer.Channel == null)
            throw new HubException("The client has no link");

        if (item.Kind == FrameKind.Push)
            this.Metrics.Pushed(this.Name, item.Name, peer.Channel);

        return item.Kind == FrameKind.HostRenamed
            ? peer.Channel.HostRenamed(ProtocolSerializer.ReadRename(item.Payload).Name, cancellationToken)
            : peer.Channel.Push(item.Name ?? String.Empty, item.Payload, item.Delivery, cancellationToken);
    }


    public async Task Disconnect(string connectionId, HubDisconnect disconnect)
    {
        if (this.Find(connectionId) is not { } peer)
            return;

        this.RememberEnded(peer, disconnect);

        // a held client has no link to be told on
        if (peer.IsHeld)
        {
            this.End(peer, disconnect);
            return;
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            if (peer.Channel != null)
                await peer.Channel.Disconnect(disconnect, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.logger?.LogInformation(ex, "Could not deliver disconnect to {Peer}", connectionId);
        }
        // a host-side disconnect is never held
        this.End(peer, disconnect);
    }


    /// <summary>
    /// Ends every connection of a user, on every transport - returns how many
    /// </summary>
    public async Task<int> DisconnectUser(string userId, HubDisconnect disconnect)
    {
        var ids = this.PeersOfUsers(new HashSet<string>([userId], StringComparer.Ordinal)).Select(x => x.Id).ToList();
        await Task.WhenAll(ids.Select(x => this.Disconnect(x, disconnect))).ConfigureAwait(false);
        return ids.Count;
    }


    /// <summary>
    /// Ends every connected client - held ones too - that <paramref name="predicate"/> picks, and returns how many
    /// </summary>
    public async Task<int> DisconnectWhere(Func<HubConnectedClient, bool> predicate, HubDisconnect disconnect)
    {
        var ids = this.ReadyPeers.Where(x => predicate(x.Client!)).Select(x => x.Id).ToList();
        await Task.WhenAll(ids.Select(x => this.Disconnect(x, disconnect))).ConfigureAwait(false);
        return ids.Count;
    }


    public async Task DisconnectAll(HubDisconnect disconnect)
    {
        var ids = this.connections.Keys
            .Concat(this.peers.Values.Where(x => x.Client == null).Select(x => x.Id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        await Task.WhenAll(ids.Select(x => this.Disconnect(x, disconnect))).ConfigureAwait(false);
        this.lifetime.Cancel();
        this.lifetime = new CancellationTokenSource();
    }


    public IEnumerable<HostPeer> PeersInGroups(IEnumerable<string> groupNames)
    {
        // the groups' members looked up, rather than every client scanned
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in groupNames)
        {
            if (this.groups.TryGetValue(name, out var members))
                ids.UnionWith(members.Select(x => x.Key));
        }
        return this.ReadyPeersById(ids);
    }


    public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
    {
        // a connection that isn't here (any more) joins nothing, as in SignalR - nothing would ever take it out again
        if (this.Find(connectionId) is { } owner && !owner.IsGone)
        {
            var members = this.groups.GetOrAdd(groupName, _ => new(StringComparer.OrdinalIgnoreCase));
            members[connectionId] = owner;

            // the client left meanwhile (an OnConnectedAsync still running when it went) - its cleanup may have run already
            if (owner.IsGone)
                members.TryRemove(new KeyValuePair<string, HostPeer>(connectionId, owner));
        }
        return Task.CompletedTask;
    }


    public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
    {
        if (this.groups.TryGetValue(groupName, out var members))
            members.TryRemove(connectionId, out _);

        return Task.CompletedTask;
    }


    public IReadOnlyList<string> GetMembers(string groupName)
        => this.groups.TryGetValue(groupName, out var members) ? members.Select(x => x.Key).ToList() : [];


    const string NotResumable = "The connection can't be resumed - connect again";

    /// <summary>
    /// A resume refused because the host ended the connection on purpose while the client was away
    /// </summary>
    internal const string EndedByHost = "The host ended this connection";


    void RememberEnded(HostPeer peer, HubDisconnect disconnect)
    {
        if (peer.ResumeToken is not { } token || this.ResumeWindow <= TimeSpan.Zero || disconnect.Reason is not (HubDisconnectReason.ServerDisconnect or HubDisconnectReason.SignInExpired))
            return;

        var now = Environment.TickCount64;
        foreach (var stale in this.endedOnPurpose.Where(x => x.Value.Until <= now).ToList())
            this.endedOnPurpose.TryRemove(stale);

        // bounded: past the limit a client that missed its hang-up is refused as any unknown one is
        if (this.endedOnPurpose.Count < MaxEndedOnPurpose)
            this.endedOnPurpose[TokenKey(token)] = (now + (long)this.ResumeWindow.TotalMilliseconds, disconnect.Reason);
    }


    // what a resume for a connection that isn't here is told
    string RefusedResume(string? token)
    {
        if (String.IsNullOrEmpty(token) || !this.endedOnPurpose.TryGetValue(TokenKey(token), out var ended) || ended.Until <= Environment.TickCount64)
            return NotResumable;

        return ended.Reason == HubDisconnectReason.SignInExpired ? NotSignedIn : EndedByHost;
    }


    // the token itself is never kept once its connection is gone
    static string TokenKey(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));


    HostPeer? FindResumable(string? token, Func<HostPeer, bool> transport)
    {
        if (String.IsNullOrEmpty(token))
            return null;

        var bytes = Encoding.UTF8.GetBytes(token);
        foreach (var peer in this.connections.Values)
        {
            if (peer.ResumeToken is { } issued && transport(peer) && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(issued), bytes))
                return peer;
        }
        return null;
    }


    /// <summary>
    /// Moves a held client - or one whose drop the host hasn't noticed yet - onto a new link. <paramref name="relink"/>
    /// swaps the link, <paramref name="acknowledge"/> tells the client it is back, then everything kept for it is sent, all
    /// under the send lock so nothing overtakes the replay. False when it can't be resumed (gone, or resuming already).
    /// </summary>
    async Task<bool> Reattach(HostPeer peer, Action relink, Func<Task> acknowledge)
    {
        var (claim, generation) = peer.ClaimForResume();
        if (claim == ResumeClaim.Refused)
            return false;

        if (claim == ResumeClaim.WasAttached)
        {
            // the client saw the drop first - its old link is dead even though nothing reported it yet
            this.peers.TryRemove(new KeyValuePair<string, HostPeer>(peer.Id, peer));
                peer.Lanes?.Detach();
            // what outlives calls (a game's seat) hears the drop it would have heard had the host noticed first, so the
            // return that follows means something
            this.Instances?.Dropped(peer);
        }

        List<QueuedSend> replay = [];
        var delivered = 0;
        await peer.SendLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (peer.Overflowed)
            {
                peer.MarkGone();
                _ = Task.Run(() => this.End(peer, new HubDisconnect(HubDisconnectReason.ClientTimeout, "Missed too many messages while away")));
                return false;
            }

            relink();
            await acknowledge().ConfigureAwait(false);
            peer.AttachLanes();

            replay = peer.TakeBuffered();
            foreach (var item in replay)
            {
                await this.DeliverLocked(peer, item, this.lifetime.Token).ConfigureAwait(false);
                delivered++;
            }

            peer.FinishResume();
            this.Instances?.Returned(peer);
            this.logger?.LogInformation("{Client} resumed on {Hub} ({Count} missed pushes replayed)", peer.Client, this.Name, replay.Count);
            this.Metrics.Resume(this.Name, peer.Channel, "resumed");
            return true;
        }
        catch (Exception ex)
        {
            // the new link failed already - hold again so it can try once more
            this.logger?.LogInformation(ex, "Resume of {Client} on {Hub} failed", peer.Client, this.Name);
            this.Metrics.Resume(this.Name, peer.Channel, "failed");

            // off the link that just failed, with what it didn't get kept for the next try
            this.peers.TryRemove(new KeyValuePair<string, HostPeer>(peer.Id, peer));
            peer.Lanes?.Detach();
            var expired = peer.FailResume(replay.Skip(delivered));
            this.Instances?.Dropped(peer);

            if (expired != null)
            {
                // its window ran out while it was trying, and nothing would end it now
                this.logger?.LogInformation("{Client} did not resume on {Hub} in time", peer.Client, this.Name);
                _ = Task.Run(() => this.End(peer, expired));
            }
            else if (claim == ResumeClaim.WasAttached)
            {
                // a hold that started with this resume has no timer yet
                this.ExpireLater(peer, generation);
            }
            return true;
        }
        finally
        {
            peer.SendLock.Release();
        }
    }


    static string NewToken() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));


    // one that can't be read stays a key nobody can answer for, rather than none
    static byte[]? ReadResumeKey(string? key)
    {
        if (key == null)
            return null;

        var bytes = new byte[256];
        return Convert.TryFromBase64String(key, bytes, out var size) ? bytes[..size] : [];
    }


    /// <summary>
    /// The handshake rules every transport shares. Returns null when the client is in.
    /// </summary>
    async Task<string?> Admit(HostPeer peer, HandshakeInfo info, Action<HubConnectedClient>? configure)
    {
        var hubOptions = this.registration.Options;
        string? rejection;
        HubSignIn? signIn = null;
        System.Security.Claims.ClaimsPrincipal? user = null;

        // a client without a list has one, and one without a name is from before they had any - JSON was all there was
        var available = this.serializers.For(peer.Channel?.Transport?.GetType());
        IReadOnlyList<string> offered = info.Serializers is { Count: > 0 } list ? list : [info.Serializer ?? JsonHubSerializer.FormatName];
        var serializer = offered.Select(x => HubSerializers.Find(available, x)).FirstOrDefault(x => x != null);
        if (serializer == null)
            rejection = $"Serializer mismatch - this hub uses {String.Join(", ", available.Select(x => x.Name))}, the client {String.Join(", ", offered)}";
        else if (peer.Client == null && hubOptions.MaxClients is { } max && this.ReadyPeers.Count() >= max)
            rejection = "Host is full";
        else if (peer.Client == null && hubOptions.RequirePairing && DeviceOf(peer.Channel) == null)
            rejection = PairFirst;
        else
        {
            rejection = null;
            if (peer.Client == null)
            {
                (signIn, rejection) = await this.Authenticate(info.AccessToken, CancellationToken.None).ConfigureAwait(false);
                user = UserOf(signIn, peer.Channel);
                if (rejection == null && user == null && hubOptions.RequireUser)
                    rejection = SignInFirst;
            }
            rejection ??= this.Validate(info with { User = user, AccessToken = null });
        }

        if (rejection == null && peer.Client == null)
        {
            // registered and OnConnectedAsync completed before the ack goes out, so the client is never told it is in
            // before the hub knows about it (and has had a chance to put it in groups)
            var client = new HubConnectedClient(peer.Id, info.Name, info.AppVersion, info.Properties ?? new(), 0);
            client.AcceptsClientCalls = info.ClientCalls;
            peer.Serializer = serializer;
            peer.ResumeKey = ReadResumeKey(info.ResumeKey);
            peer.DeviceId = DeviceOf(peer.Channel)?.Id;
            peer.Compresses = info.Compression == HubCompression.Deflate;
            peer.AwaitsFormat = offered.Count > 1;
            peer.Lanes = new HubLanes(true, new HubLaneLimits(hubOptions.MaxFileSize, hubOptions.MaxMediaPacketSize, hubOptions.MaxOpenMedia), this.logger, this.Metrics)
            {
                CallReceived = call => this.RunLaneCall(peer, call)
            };
            if (info.HostProperties is { Count: > 0 } hostProperties)
                client.HostProperties = new Dictionary<string, string>(hostProperties);
            configure?.Invoke(client);
            client.User = user;
            rejection = this.AssignUser(peer, client);
            if (rejection == null)
                rejection = this.Register(peer, client, hubOptions.MaxClients);
            if (rejection == null && signIn != null)
            {
                // it gets in, but nothing can show a later token is the same user's: say so now, not when it is dropped
                if (UserIdOf(signIn.User) == null)
                    this.logger?.LogWarning("{Client} signed in as a user with no name identifier, sub or name claim: it can't resume, and is let go when its token expires", client);
                this.UseSignIn(peer, signIn);
            }
            if (rejection == null)
                rejection = await this.Connected(peer, client).ConfigureAwait(false);
            if (rejection == null)
                peer.AttachLanes();
            else
                peer.Lanes.Close(new HubDisconnectedException(rejection));
        }
        return rejection;
    }


    string? Validate(HandshakeInfo info)
    {
        try
        {
            return this.registration.Options.ValidateClient?.Invoke(info);
        }
        catch (Exception ex)
        {
            return this.Relayable(ex, nameof(HubOptions.ValidateClient)).Message;
        }
    }


    /// <summary>
    /// What a client may be told about <paramref name="ex"/>. A <see cref="HubException"/> was written for it; anything else
    /// can hold paths or database details, so it stays in the host's log under an id the client is given.
    /// </summary>
    Exception Relayable(Exception ex, string member)
    {
        if (ex is HubException || this.registration.Options.DetailedErrors)
            return ex;

        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        this.logger?.LogError(ex, "{Hub}.{Member} failed - the client was told error {ErrorId}", this.Name, member, id);
        return new HubRemoteException(HubRemoteException.CallFailed, $"The call failed (error {id})");
    }


    /// <summary>
    /// Works out which user the client belongs to (<see cref="GetUserId"/>) - returns why it can't connect when that throws
    /// </summary>
    string? AssignUser(HostPeer peer, HubConnectedClient client)
    {
        // the transport's channel answers HubConnection.Get<T>() while the provider runs
        client.Channel = peer.Channel;
        try
        {
            var connection = HubConnection.From(client);
            client.UserId = this.GetUserId is { } custom ? custom(connection) : UserIdOf(client.User);
            return null;
        }
        catch (Exception ex)
        {
            return this.Relayable(ex, "GetUserId").Message;
        }
    }


    /// <summary>
    /// Takes a MaxClients slot and registers the client in one step, so two handshakes can't both take the last slot
    /// </summary>
    string? Register(HostPeer peer, HubConnectedClient client, int? maxClients)
    {
        lock (this.admitGate)
        {
            if (peer.IsGone)
                return ClientLeft;

            if (maxClients is { } max && this.ReadyPeers.Count() >= max)
                return "Host is full";

            peer.Client = client;
            this.connections[peer.Id] = peer;
            return null;
        }
    }


    /// <summary>
    /// Runs OnConnectedAsync and raises ClientConnected - unless the client left while it ran, which counts as a rejection
    /// </summary>
    async Task<string?> Connected(HostPeer peer, HubConnectedClient client)
    {
        try
        {
            await this.RunLifecycle(peer, client, hub => hub.OnConnectedAsync(), (hubs, context) => hubs.Connected(peer, context)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.connections.TryRemove(new KeyValuePair<string, HostPeer>(peer.Id, peer));
            peer.Client = null;
            return this.Relayable(ex, nameof(IHubInternal.OnConnectedAsync)).Message;
        }

        if (!peer.TryAnnounce())
        {
            // the link closed during OnConnectedAsync. End usually did the cleanup (with no ClientDisconnected, as there
            // was no ClientConnected); when it ran before the client was registered, it's done here.
            if (this.RemoveConnection(peer))
                this.Forget(peer, client, new HubDisconnect(HubDisconnectReason.ClientTimeout, ClientLeft), false);

            return ClientLeft;
        }

        this.logger?.LogInformation("Client {Client} connected to {Hub}", client, this.Name);
        this.ClientConnected?.Invoke(this, client);
        return null;
    }


    const string ClientLeft = "The client left while connecting";


    /// <summary>
    /// The rename rules every transport shares: ValidateClient sees the new name, then OnRenamedAsync runs. Returns null
    /// when the client has its new name.
    /// </summary>
    async Task<string?> Rename(HostPeer peer, HubConnectedClient client, string? name)
    {
        // one rename at a time per client, so the previous name each hook sees is the one it replaced
        await peer.RenameLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var previous = client.Name;
            if (String.Equals(previous, name, StringComparison.Ordinal))
                return null;

            var info = new HandshakeInfo(FrameCodec.ProtocolVersion, name, client.AppVersion, new Dictionary<string, string>(client.Properties))
            {
                HostProperties = client.HostProperties,
                User = client.User
            };
            if (this.Validate(info) is { } rejection)
                return rejection;

            client.Name = name;
            try
            {
                await this.RunLifecycle(peer, client, hub => hub.OnRenamedAsync(previous), (hubs, context) => hubs.Renamed(peer, context, previous)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                client.Name = previous;
                return this.Relayable(ex, nameof(IHubInternal.OnRenamedAsync)).Message;
            }

            this.logger?.LogInformation("Client {Client} on {Hub} renamed from '{Previous}'", client, this.Name, previous);
            this.ClientRenamed?.Invoke(this, new HubClientRenamedEventArgs(client, previous));
            return null;
        }
        finally
        {
            peer.RenameLock.Release();
        }
    }


    /// <summary>
    /// The host has a new name - tell every connected client, over whichever transport it is on
    /// </summary>
    public async Task SetHostName(string? hostName, CancellationToken cancellationToken)
    {
        this.HostName = hostName;
        var payload = ProtocolSerializer.Serialize(new RenameInfo(hostName));

        // in order with pushes, and kept for a held client like one
        var item = new QueuedSend(FrameKind.HostRenamed, null, payload);
        await Task.WhenAll(this.ReadyPeers.ToList().Select(peer => this.Deliver(peer, item, cancellationToken))).ConfigureAwait(false);
    }


    // ---- IHubEndpoint: clients connected through another transport ----

    public string? GetSerializer(string connectionId)
        => this.connections.TryGetValue(connectionId, out var peer) ? peer.Serializer?.Name : null;


    /// <summary>
    /// The smallest message to compress, by transport - none for a transport that isn't here
    /// </summary>
    public IReadOnlyDictionary<Type, int> Compression { get; init; } = new Dictionary<Type, int>();

    public int? GetCompression(string connectionId)
        => this.connections.TryGetValue(connectionId, out var peer)
            && peer.Compresses
            && peer.Channel?.Transport?.GetType() is { } transport
            && this.Compression.TryGetValue(transport, out var minSize) ? minSize : null;


    public HubMethodKind GetMethodKind(string method)
        => this.dispatcher.GetMethodKind(method) is var kind && kind == HubMethodKind.NotFound && this.Instances != null && method.StartsWith('$') ? HubMethodKind.Invoke : kind;
    public IReadOnlyList<string> Names => this.dispatcher.Names;
    public IReadOnlyDictionary<string, int> Numbers { get; }


    public Task<string?> Connect(string connectionId, HandshakeInfo info, IHubPeerChannel channel, CancellationToken cancellationToken)
        => this.Connect(connectionId, info, channel, null);


    /// <summary>
    /// <paramref name="configure"/> fills in what the transport knows about the client (its link) before the hub hears of it
    /// </summary>
    public async Task<string?> Connect(string connectionId, HandshakeInfo info, IHubPeerChannel channel, Action<HubConnectedClient>? configure)
    {
        if (this.connections.ContainsKey(connectionId))
            return "Connection id is already in use";

        var peer = this.peers.GetOrAdd(connectionId, id => new HostPeer(id, this.registration.Options));
        if (peer.Channel != null && !ReferenceEquals(peer.Channel, channel))
            return "Connection id is already in use";

        peer.Channel = channel;

        var measure = this.Metrics.StartHandshake(this.Name, channel);
        string? rejection;
        try
        {
            rejection = await this.Admit(peer, info, configure).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.Metrics.EndHandshake(measure, ex.GetType().Name);
            throw;
        }
        this.Metrics.EndHandshake(measure, rejection);
        if (rejection != null)
        {
            this.logger?.LogInformation("Rejected client {Peer}: {Reason}", peer.Id, rejection);
            // only this attempt's peer - a newer link may already use the id
            this.peers.TryRemove(new KeyValuePair<string, HostPeer>(peer.Id, peer));
        }
        return rejection;
    }


    /// <summary>
    /// A place in line for a call that just arrived - null when the client isn't connected (running it says so). For a
    /// transport that runs calls in the background: take it first, in arrival order.
    /// </summary>
    public CallSlot? QueueCall(string connectionId, HubMethodKind kind, string method)
    {
        if (!this.peers.TryGetValue(connectionId, out var peer))
            return null;

        return this.QueueCall(peer, kind, method);
    }


    CallSlot QueueCall(HostPeer peer, HubMethodKind kind, string method)
    {
        // a call that takes a stream runs as long as one
        var gate = kind == HubMethodKind.Stream || this.dispatcher.TakesStream(method) ? peer.Streams : peer.Calls;
        return peer.Rate.TryTake() ? gate.Queue() : gate.Refuse($"Too many calls - {this.registration.Options.MaxMessagesPerSecond} a second is the limit for each client");
    }


    // takes its place before anything asynchronous, so calls made one after the other keep their order
    public Task<HubInvocationResult> Invoke(string connectionId, string method, ReadOnlyMemory<byte> arguments, CancellationToken cancellationToken)
        => this.Invoke(connectionId, method, arguments, this.QueueCall(connectionId, HubMethodKind.Invoke, method), cancellationToken);


    public async Task<HubInvocationResult> Invoke(string connectionId, string method, ReadOnlyMemory<byte> arguments, CallSlot? slot, CancellationToken cancellationToken)
    {
        using var turn = slot;
        var (peer, client) = this.GetExternal(connectionId);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(this.lifetime.Token, peer.Aborted, cancellationToken);
        return await this.Run(peer, client, method, arguments, slot, cts.Token).ConfigureAwait(false);
    }


    public async Task<HubInvocationResult> Send(string connectionId, string method, ReadOnlyMemory<byte> arguments, CancellationToken cancellationToken)
    {
        using var slot = this.QueueCall(connectionId, HubMethodKind.Invoke, method);
        var (peer, client) = this.GetExternal(connectionId);
        // nobody can cancel it, so it runs until it is done or its client is gone - which spares a token source for each one
        return await this.Run(peer, client, method, arguments, slot, peer.Aborted).ConfigureAwait(false);
    }


    /// <summary>
    /// A call that ran longer than <see cref="SlowCalls"/> - logged, and counted
    /// </summary>
    void CheckSlow(in HubCallMeasure measure, TimeSpan? took)
    {
        if (this.SlowCalls is not { } threshold || took is not { } elapsed || elapsed <= threshold)
            return;

        this.logger?.LogWarning("{Hub}.{Method} took {Elapsed} ms over {Transport} - slower than {Threshold} ms", this.Name, measure.Method, (long)elapsed.TotalMilliseconds, measure.Transport, (long)threshold.TotalMilliseconds);
        this.Metrics.Slow(this.Name, measure.Method, measure.Transport);
    }


    async Task<HubInvocationResult> Run(HostPeer peer, HubConnectedClient client, string method, ReadOnlyMemory<byte> arguments, CallSlot? slot, CancellationToken cancellationToken)
    {
        await this.WaitForTurn(slot, peer, method, cancellationToken).ConfigureAwait(false);

        string? abortReason = null;
        var abortRequested = false;
        var measure = this.Metrics.StartCall(this.Name, method, peer.Channel, false, this.SlowCalls != null);
        Exception? error = null;
        var serializer = peer.Serializer ?? this.Serializer;
        var reader = new HubArgumentReader(serializer, arguments, peer.Lanes);
        HubCallerContext? instanceContext = null;
        try
        {
            if (this.Instances?.Answer(peer, method) is { } answer)
                return new HubInvocationResult(answer, false, null);

            await using var scope = this.Instances == null ? this.services.CreateAsyncScope() : (AsyncServiceScope?)null;
            var callServices = scope?.ServiceProvider ?? this.Instances!.GetServices(peer);
            Task<byte[]?> Call()
            {
                void Abort(string? reason)
                {
                    // the transport sends the reply first, then disconnects
                    abortRequested = true;
                    abortReason = reason;
                }

                return this.Instances is { } instances
                    ? instances.Invoke(peer, instanceContext = this.CreateContext(peer, client, Abort), hub => this.dispatcher.Invoke(hub, method, reader, serializer, cancellationToken))
                    : this.dispatcher.Invoke(this.CreateHub(callServices, peer, client, Abort), method, reader, serializer, cancellationToken);
            }

            byte[]? result = null;
            if (this.Filters == null)
                result = await Call().ConfigureAwait(false);
            else
                await this.Filters
                    .Run(new HubFilterContext(this.registration.Name, method, false, client, callServices, cancellationToken), async () => result = await Call().ConfigureAwait(false))
                    .ConfigureAwait(false);

            // taken: an abort from here on is too late to wait for the reply
            instanceContext?.Answering?.Answered();
            return new HubInvocationResult(result, abortRequested, abortReason);
        }
        catch (Exception ex)
        {
            error = ex;
            if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
                throw;

            var relayed = this.Relayable(ex, method);
            if (ReferenceEquals(relayed, ex))
                throw;
            throw relayed;
        }
        finally
        {
            instanceContext?.Answering?.Answered();
            reader.Release(error);
            this.CheckSlow(measure, measure.End(error));
        }
    }


    /// <summary>
    /// A call that isn't tied to the link it came on: it runs on while the client is held, and its answer waits for it
    /// </summary>
    void RunLaneCall(HostPeer peer, LaneCall call)
    {
        // in arrival order: nothing before this waits
        var kind = this.dispatcher.GetMethodKind(call.Method);
        var slot = kind == HubMethodKind.Invoke ? this.QueueCall(peer, kind, call.Method) : null;
        _ = Task.Run(() => this.RunLaneCall(peer, call, slot));
    }


    async Task RunLaneCall(HostPeer peer, LaneCall call, CallSlot? slot)
    {
        using var turn = slot;
        var lanes = peer.Lanes!;
        HubInvocationResult? result = null;
        try
        {
            if (slot == null || peer.Client is not { } client)
                throw new HubRemoteException("HubMethodNotFound", $"{this.Name} has no method '{call.Method}' to call with a file");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(this.lifetime.Token, peer.Aborted, call.Cancelled);
            result = await this.Run(peer, client, call.Method, call.Arguments, slot, cts.Token).ConfigureAwait(false);
            await lanes.Answer(call, result.Result, null).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (call.Cancelled.IsCancellationRequested || peer.Aborted.IsCancellationRequested)
        {
            // the caller gave up or is gone
        }
        catch (Exception ex)
        {
            this.logger?.LogWarning(ex, "{Hub} call failed", this.Name);
            await lanes.Answer(call, null, ex is HubException || this.registration.Options.DetailedErrors ? ex : this.Relayable(ex, call.Method)).ConfigureAwait(false);
        }

        if (result?.AbortRequested == true)
            await this.Disconnect(peer.Id, new HubDisconnect(HubDisconnectReason.ServerDisconnect, result.AbortReason)).ConfigureAwait(false);
    }


    public void LaneReceived(string connectionId, IHubPeerChannel channel, HubLaneMessage message)
    {
        // one the client moved off has nothing to say any more
        if (this.peers.TryGetValue(connectionId, out var peer) && ReferenceEquals(peer.Channel, channel))
            peer.Lanes?.Received(message);
    }


    async Task WaitForTurn(CallSlot? slot, HostPeer peer, string method, CancellationToken cancellationToken)
    {
        if (slot == null || slot.Ready.IsCompletedSuccessfully)
            return;

        try
        {
            await slot.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (HubRemoteException)
        {
            this.Metrics.Refused(this.Name, method, peer.Channel);
            throw;
        }
    }


    /// <summary>
    /// For a transport that doesn't use <see cref="StartStream"/>: the abort takes effect once the stream is over, however
    /// it ended - before the transport's StreamEnd, which only <see cref="StartStream"/> can avoid
    /// </summary>
    public async IAsyncEnumerable<byte[]> Stream(string connectionId, string method, ReadOnlyMemory<byte> arguments, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var stream = this.StartStream(connectionId, method, arguments, cancellationToken);
        try
        {
            await foreach (var item in stream.Items.WithCancellation(cancellationToken).ConfigureAwait(false))
                yield return item;
        }
        finally
        {
            if (stream.AbortRequested)
                await this.Disconnect(connectionId, new HubDisconnect(HubDisconnectReason.ServerDisconnect, stream.AbortReason)).ConfigureAwait(false);
        }
    }


    public HubStreamInvocation StartStream(string connectionId, string method, ReadOnlyMemory<byte> arguments, CancellationToken cancellationToken)
        => this.StartStream(connectionId, method, arguments, this.QueueCall(connectionId, HubMethodKind.Stream, method), cancellationToken);


    public HubStreamInvocation StartStream(string connectionId, string method, ReadOnlyMemory<byte> arguments, CallSlot? slot, CancellationToken cancellationToken)
        => new(stream => this.RunStream(stream, connectionId, method, arguments, slot, cancellationToken));


    async IAsyncEnumerable<byte[]> RunStream(HubStreamInvocation stream, string connectionId, string method, ReadOnlyMemory<byte> arguments, CallSlot? slot, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var turn = slot;
        var (peer, client) = this.GetExternal(connectionId);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(this.lifetime.Token, peer.Aborted, cancellationToken);
        await this.WaitForTurn(slot, peer, method, cts.Token).ConfigureAwait(false);

        var measure = this.Metrics.StartCall(this.Name, method, peer.Channel, true);
        Exception? error = null;
        var serializer = peer.Serializer ?? this.Serializer;
        var reader = new HubArgumentReader(serializer, arguments, peer.Lanes);
        try
        {
            await using var scope = this.Instances == null ? this.services.CreateAsyncScope() : (AsyncServiceScope?)null;
            var callServices = scope?.ServiceProvider ?? this.Instances!.GetServices(peer);
            // the transport sends StreamEnd (or the error) first, then disconnects
            IAsyncEnumerable<byte[]> Start() => this.Instances is { } instances
                ? instances.Stream(peer, this.CreateContext(peer, client, stream.RequestAbort), hub => this.dispatcher.Stream(hub, method, reader, serializer, cts.Token), cts.Token)
                : this.dispatcher.Stream(this.CreateHub(callServices, peer, client, stream.RequestAbort), method, reader, serializer, cts.Token);
            IAsyncEnumerable<byte[]> Filtered() => this.Filters!.Stream(
                new HubFilterContext(this.registration.Name, method, true, client, callServices, cts.Token), Start, cts.Token
            );
            await using var items = this
                .Items(this.Filters == null ? Start : Filtered, method, ex => error = ex, cts.Token)
                .GetAsyncEnumerator(cts.Token);
            while (await items.MoveNextAsync().ConfigureAwait(false))
                yield return items.Current;
        }
        finally
        {
            reader.Release(error);
            measure.End(error);
        }
    }


    /// <summary>
    /// The method's own items, with a failure turned into what the client may be told
    /// </summary>
    async IAsyncEnumerable<byte[]> Items(Func<IAsyncEnumerable<byte[]>> start, string method, Action<Exception> failed, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        IAsyncEnumerator<byte[]>? items = null;
        try
        {
            var more = true;
            while (more)
            {
                try
                {
                    items ??= start().GetAsyncEnumerator(cancellationToken);
                    more = await items.MoveNextAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    failed(ex);
                    if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
                        throw;

                    var relayed = this.Relayable(ex, method);
                    if (ReferenceEquals(relayed, ex))
                        throw;
                    throw relayed;
                }

                if (more)
                    yield return items.Current;
            }
        }
        finally
        {
            if (items != null)
                await items.DisposeAsync().ConfigureAwait(false);
        }
    }


    /// <summary>
    /// Takes this peer out of the connections - only when it is still the one there, never a newer connection on its id
    /// </summary>
    bool RemoveConnection(HostPeer peer)
    {
        var entry = new KeyValuePair<string, HostPeer>(peer.Id, peer);
        return this.connections.TryRemove(entry);
    }


    public void Disconnected(string connectionId, HubDisconnect disconnect) => this.OnPeerGone(connectionId, disconnect);


    public void Disconnected(string connectionId, IHubPeerChannel channel, HubDisconnect disconnect)
    {
        // a link the client already replaced by resuming somewhere else
        if (this.peers.TryGetValue(connectionId, out var peer) && ReferenceEquals(peer.Channel, channel))
            this.OnPeerGone(connectionId, disconnect);
    }


    public string? EnableResume(string connectionId)
    {
        if (this.ResumeWindow <= TimeSpan.Zero || !this.connections.TryGetValue(connectionId, out var peer) || peer.Client == null)
            return null;

        return peer.ResumeToken ??= NewToken();
    }


    public Task<string?> Resume(string resumeToken, string connectionIdPrefix, IHubPeerChannel channel, Func<string, Task> accepted, CancellationToken cancellationToken)
        // like Connect, the transport checks whether it is running - IsRunning is BLE's
        => this.Resume(new HubResumeRequest(resumeToken), connectionIdPrefix, null, channel, accepted, cancellationToken);

    public Task<string?> Resume(HubResumeRequest request, string connectionIdPrefix, IHubPeerChannel channel, Func<string, Task> accepted, CancellationToken cancellationToken)
        => this.Resume(request, connectionIdPrefix, null, channel, accepted, cancellationToken);


    public HubResumeChallenge? ChallengeResume(string resumeToken)
        => this.FindResumable(resumeToken, _ => true)?.ResumeKey != null ? new HubResumeChallenge(resumeToken) : null;


    /// <summary>
    /// Resumes a connection made through the calling transport: its id starts with <paramref name="connectionIdPrefix"/>
    /// and, when given, <paramref name="ownChannel"/> recognizes its last channel
    /// </summary>
    public async Task<string?> Resume(HubResumeRequest request, string connectionIdPrefix, Func<IHubPeerChannel, bool>? ownChannel, IHubPeerChannel channel, Func<string, Task> accepted, CancellationToken cancellationToken)
    {
        var peer = this.FindResumable(request.Token, x =>
            x.Channel != null
            && x.Id.StartsWith(connectionIdPrefix, StringComparison.Ordinal)
            && (ownChannel == null || ownChannel(x.Channel)));
        if (peer == null)
            return this.RefusedResume(request.Token);

        // before anything about the connection changes: its own client may still be on it
        if (peer.ResumeKey is { } key && request.Proof?.IsBy(key, request.Token) != true)
        {
            this.logger?.LogWarning("Refused to resume {Connection}: the client has its token but not its key", peer.Id);
            this.Metrics.Resume(this.Name, peer.Channel, "refused");
            return NotResumable;
        }

        // a paired device's connection stays its own, and stays secure
        if (peer.DeviceId != DeviceOf(channel)?.Id)
        {
            this.logger?.LogWarning("Refused to resume {Connection}: not from the device it belongs to", peer.Id);
            this.Metrics.Resume(this.Name, peer.Channel, "refused");
            return NotResumable;
        }

        var (signIn, refused) = await this.CheckSignIn(peer, request.AccessToken, cancellationToken).ConfigureAwait(false);
        if (refused != null)
            return refused;

        var resumed = await this.Reattach(
            peer,
            () =>
            {
                peer.Channel = channel;
                this.peers[peer.Id] = peer;
            },
            () => accepted(peer.Id)
        ).ConfigureAwait(false);

        if (resumed && signIn != null)
            this.UseSignIn(peer, signIn);
        return resumed ? null : NotResumable;
    }


    public Task<string?> Rename(string connectionId, string? name, CancellationToken cancellationToken)
    {
        var (peer, client) = this.GetExternal(connectionId);
        return this.Rename(peer, client, name);
    }


    (HostPeer Peer, HubConnectedClient Client) GetExternal(string connectionId)
    {
        if (!this.peers.TryGetValue(connectionId, out var peer) || peer.Channel == null || peer.Client is not { } client)
            throw new HubProtocolException("Handshake required");

        return (peer, client);
    }


    object CreateHub(IServiceProvider scope, HostPeer peer, HubConnectedClient client, Action<string?>? abort = null)
    {
        // a handler hub has no class to resolve - it stands in for one
        var hub = this.createHub?.Invoke() ?? scope.GetRequiredService(this.registration.HubType);
        ((IHubInternal)hub).Initialize(this.CreateContext(peer, client, abort), this);
        return hub;
    }


    HubCallerContext CreateContext(HostPeer peer, HubConnectedClient client, Action<string?>? abort = null) => new(
        client,
        abort ?? (reason => _ = this.Disconnect(peer.Id, new HubDisconnect(HubDisconnectReason.ServerDisconnect, reason))),
        peer.Aborted
    );


    /// <summary>
    /// Forgets the groups whose name starts with <paramref name="prefix"/> - their owner is gone
    /// </summary>
    public void RemoveGroups(string prefix)
    {
        foreach (var name in this.groups.Keys.Where(x => x.StartsWith(prefix, StringComparison.Ordinal)))
            this.groups.TryRemove(name, out _);
    }


    async Task RunLifecycle(HostPeer peer, HubConnectedClient client, Func<IHubInternal, Task> action, Func<IHubInstances, HubCallerContext, Task> inInstance)
    {
        try
        {
            if (this.Instances is { } instances)
            {
                await inInstance(instances, this.CreateContext(peer, client)).ConfigureAwait(false);
            }
            else
            {
                await using var scope = this.services.CreateAsyncScope();
                await action((IHubInternal)this.CreateHub(scope.ServiceProvider, peer, client)).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // a client turned away on purpose isn't an error
            this.logger?.Log(ex is HubException ? LogLevel.Information : LogLevel.Error, ex, "{Hub} lifecycle hook failed for {Client}", this.Name, client);
            throw;
        }
    }
}


/// <summary>
/// A push or host rename on its way to a client - kept while the client is held for resume
/// </summary>
internal sealed record QueuedSend(FrameKind Kind, string? Name, byte[] Payload, HubMessageDelivery Delivery = default);


internal enum HoldBuffer
{
    NotHeld,
    Buffered,
    Overflow
}


internal enum ResumeClaim
{
    Refused,
    WasHeld,
    WasAttached
}


internal sealed class HostPeer(string id, HubOptions options)
{
    /// <summary>
    /// This client's running calls - they stay counted while its link is down
    /// </summary>
    public CallGate Calls { get; } = new(options.MaxConcurrentCalls, options.MaxWaitingCalls);

    public CallGate Streams { get; } = new(options.MaxConcurrentStreams, options.MaxWaitingCalls);

    /// <summary>
    /// The connection's files, media and streams - set once it is admitted, and kept through a resume
    /// </summary>
    public HubLanes? Lanes { get; set; }

    /// <summary>
    /// Puts the lanes on the client's current link, when it carries them
    /// </summary>
    public void AttachLanes()
    {
        if (this.Channel is { Lanes: { } settings } link)
            this.Lanes?.Attach(settings, link.SendLane);
    }

    public RateLimit Rate { get; } = new(options.MaxMessagesPerSecond);

    readonly CancellationTokenSource aborted = new();
    readonly object holdGate = new();
    // the newest of each state waiting for the send lock, by event and key
    readonly Dictionary<(string? Name, object? Key), QueuedSend> waiting = new();
    List<QueuedSend>? held;
    HubDisconnect? holdReason;
    HoldState state = HoldState.Attached;
    int generation;
    bool announced;

    /// <summary>
    /// The connection id - stays the same when the client resumes on a new link
    /// </summary>
    public string Id { get; } = id;

    /// <summary>
    /// The hub it belongs to, when hubs outlive a call (<see cref="IHubInstances"/>)
    /// </summary>
    public object? Home { get; set; }

    /// <summary>
    /// Issued when the host holds dropped clients - the client proves who it is with it when it comes back
    /// </summary>
    public string? ResumeToken { get; set; }

    /// <summary>
    /// What the client proves itself with to resume - null when the token is enough
    /// </summary>
    public byte[]? ResumeKey { get; set; }

    /// <summary>
    /// The sign-in its token gave it - null when it has no token
    /// </summary>
    public HubSignIn? SignIn { get; set; }

    /// <summary>
    /// The paired device it is on - null when it isn't paired
    /// </summary>
    public string? DeviceId { get; set; }

    /// <summary>
    /// The format picked for this connection at its handshake - a resume keeps it
    /// </summary>
    public IHubSerializer? Serializer { get; set; }

    /// <summary>
    /// The client offered several formats, so it reads nothing until the reply names one
    /// </summary>
    public bool AwaitsFormat { get; set; }

    /// <summary>
    /// The client can take compressed messages
    /// </summary>
    public bool Compresses { get; set; }

    /// <summary>
    /// The client is in: OnConnectedAsync has run
    /// </summary>
    public bool IsAnnounced
    {
        get
        {
            lock (this.holdGate)
                return this.announced;
        }
    }

    /// <summary>
    /// The link dropped and the client hasn't resumed (or been let go) yet
    /// </summary>
    public bool IsHeld
    {
        get
        {
            lock (this.holdGate)
                return this.state is HoldState.Held or HoldState.Resuming;
        }
    }

    /// <summary>
    /// More was pushed while held than the buffer keeps
    /// </summary>
    public bool Overflowed { get; private set; }


    /// <summary>
    /// Takes the place of an older one still waiting for its turn - false when none is
    /// </summary>
    public bool ReplaceWaiting(QueuedSend item)
    {
        lock (this.waiting)
        {
            var key = (item.Name, item.Delivery.Key);
            if (!this.waiting.ContainsKey(key))
                return false;

            this.waiting[key] = item;
            return true;
        }
    }


    /// <summary>
    /// Waits for its turn - false when another got there first, and this one replaced it
    /// </summary>
    public bool StartWaiting(QueuedSend item)
    {
        lock (this.waiting)
        {
            var key = (item.Name, item.Delivery.Key);
            var isFirst = !this.waiting.ContainsKey(key);
            this.waiting[key] = item;
            return isFirst;
        }
    }


    /// <summary>
    /// <paramref name="item"/> stopped waiting - returns a newer value of its state that a push left with it, which still has
    /// to be sent: it stays waiting, so a push meanwhile replaces it rather than start waiting too
    /// </summary>
    public QueuedSend? CancelWaiting(QueuedSend item)
    {
        lock (this.waiting)
        {
            var key = (item.Name, item.Delivery.Key);
            if (!this.waiting.TryGetValue(key, out var newest))
                return null;
            if (!ReferenceEquals(newest, item))
                return newest;

            this.waiting.Remove(key);
            return null;
        }
    }


    /// <summary>
    /// Its turn came - returns the newest value of the state <paramref name="item"/> belongs to
    /// </summary>
    public QueuedSend TakeWaiting(QueuedSend item)
    {
        lock (this.waiting)
            return this.waiting.Remove((item.Name, item.Delivery.Key), out var newest) ? newest : item;
    }


    /// <summary>
    /// Starts holding - returns this hold's generation, or null when the peer isn't attached
    /// </summary>
    public int? BeginHold(HubDisconnect reason)
    {
        lock (this.holdGate)
        {
            if (this.state != HoldState.Attached)
                return null;

            this.state = HoldState.Held;
            this.TakeLost();
            this.holdReason = reason;
            return ++this.generation;
        }
    }


    // sends the link didn't take while it was still thought attached - the first of what a hold keeps
    List<QueuedSend>? lost;
    bool lostOverflowed;


    /// <summary>
    /// Keeps a send its link failed while the peer is still attached, for the hold that follows. False once it isn't
    /// attached. Call under the send lock.
    /// </summary>
    public bool KeepLost(QueuedSend item, int max)
    {
        lock (this.holdGate)
        {
            if (this.state != HoldState.Attached)
                return false;

            this.lost ??= new();
            if (this.lost.Count < max)
                this.lost.Add(item);
            else
                this.lostOverflowed = true;
            return true;
        }
    }


    /// <summary>
    /// A send went: the link wasn't dying after all, and what it failed before isn't replayed out of order later
    /// </summary>
    public void Delivered()
    {
        if (Volatile.Read(ref this.lost) == null)
            return;

        lock (this.holdGate)
        {
            this.lost = null;
            this.lostOverflowed = false;
        }
    }


    // under the hold gate: a hold starts with what the dying link didn't take
    void TakeLost()
    {
        this.held = this.lost ?? new();
        this.Overflowed = this.lostOverflowed;
        this.lost = null;
        this.lostOverflowed = false;
    }


    /// <summary>
    /// Keeps <paramref name="item"/> for the resume when held. Call under the send lock.
    /// </summary>
    public HoldBuffer TryBuffer(QueuedSend item, int max)
    {
        lock (this.holdGate)
        {
            if (this.held == null || this.state is HoldState.Attached or HoldState.Gone)
                return HoldBuffer.NotHeld;

            if (this.held.Count >= max)
            {
                this.Overflowed = true;
                return HoldBuffer.Overflow;
            }
            this.held.Add(item);
            return HoldBuffer.Buffered;
        }
    }


    /// <summary>
    /// The hold ends without a resume - returns why the link dropped, or null when it isn't held (resumed, resuming or
    /// gone). With <paramref name="generation"/>, only that hold - a timer from an earlier hold leaves a later one alone.
    /// </summary>
    public HubDisconnect? TryExpireHold(int? generation = null)
    {
        lock (this.holdGate)
        {
            if (generation != null && generation != this.generation)
                return null;
            if (this.state == HoldState.Resuming && generation != null)
            {
                // the resume decides: if it fails, the client is gone
                this.windowEnded = true;
                return null;
            }
            if (this.state != HoldState.Held)
                return null;

            this.state = HoldState.Gone;
            this.held = null;
            return this.holdReason ?? new HubDisconnect(HubDisconnectReason.ClientTimeout);
        }
    }


    public (ResumeClaim Claim, int Generation) ClaimForResume()
    {
        lock (this.holdGate)
        {
            switch (this.state)
            {
                case HoldState.Held:
                    this.state = HoldState.Resuming;
                    this.windowEnded = false;
                    return (ResumeClaim.WasHeld, this.generation);

                case HoldState.Attached:
                    this.state = HoldState.Resuming;
                    this.windowEnded = false;
                    this.TakeLost();
                    this.holdReason = new HubDisconnect(HubDisconnectReason.ClientTimeout);
                    return (ResumeClaim.WasAttached, ++this.generation);

                default:
                    return (ResumeClaim.Refused, this.generation);
            }
        }
    }


    public List<QueuedSend> TakeBuffered()
    {
        lock (this.holdGate)
        {
            var items = this.held ?? new();
            this.held = new();
            return items;
        }
    }


    public void FinishResume()
    {
        lock (this.holdGate)
        {
            if (this.state == HoldState.Resuming)
                this.state = HoldState.Attached;
            this.held = null;
        }
    }


    /// <summary>
    /// The new link failed during the resume - back to held, so the client can try again inside the window. Returns why it
    /// is gone instead when the window ended during the resume.
    /// </summary>
    public HubDisconnect? FailResume(IEnumerable<QueuedSend> undelivered)
    {
        lock (this.holdGate)
        {
            if (this.state == HoldState.Resuming && this.windowEnded)
            {
                this.state = HoldState.Gone;
                this.held = null;
                return this.holdReason ?? new HubDisconnect(HubDisconnectReason.ClientTimeout);
            }
            if (this.state == HoldState.Resuming)
            {
                this.state = HoldState.Held;
                var kept = undelivered.ToList();
                kept.AddRange(this.held ?? []);
                this.held = kept;
            }
            return null;
        }
    }


    /// <summary>
    /// The client is gone for good - returns whether ClientConnected was raised for it
    /// </summary>
    public bool MarkGone()
    {
        lock (this.holdGate)
        {
            this.state = HoldState.Gone;
            this.held = null;
            return this.announced;
        }
    }


    public bool IsGone
    {
        get
        {
            lock (this.holdGate)
                return this.state == HoldState.Gone;
        }
    }


    /// <summary>
    /// Marks the client as one ClientConnected is raised for - false when it is gone already
    /// </summary>
    public bool TryAnnounce()
    {
        lock (this.holdGate)
        {
            if (this.state == HoldState.Gone)
                return false;

            this.announced = true;
            return true;
        }
    }


    // the hold's window ended while a resume was under way
    bool windowEnded;


    enum HoldState
    {
        Attached,
        Held,
        Resuming,
        Gone
    }
    public SemaphoreSlim SendLock { get; } = new(1, 1);
    public SemaphoreSlim RenameLock { get; } = new(1, 1);
    public HubConnectedClient? Client
    {
        get => this.client;
        set
        {
            this.client = value;
            if (value != null)
                value.Channel = this.channel;
        }
    }
    HubConnectedClient? client;

    /// <summary>
    /// How the hub reaches the client - set by the transport it is connected through
    /// </summary>
    public IHubPeerChannel? Channel
    {
        get => this.channel;
        set
        {
            this.channel = value;
            // a client that resumes on another transport's channel reports that transport from then on
            if (this.client != null && value != null)
                this.client.Channel = value;
        }
    }
    IHubPeerChannel? channel;
    public CancellationToken Aborted => this.aborted.Token;


    public void Abort() => TryCancel(this.aborted);

    static void TryCancel(CancellationTokenSource cts)
    {
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }
}


/// <summary>
/// A client left a hub
/// </summary>
/// <param name="Client">Who left</param>
/// <param name="Disconnect">Why</param>
public sealed record HubClientDisconnectedEventArgs(HubConnectedClient Client, HubDisconnect Disconnect)
{
    /// <summary>
    /// <see cref="HubDisconnect.Description"/>
    /// </summary>
    public string Reason => this.Disconnect.Description;
}


/// <summary>
/// A connected client changed its name
/// </summary>
/// <param name="Client">Who renamed - <see cref="HubConnectedClient.Name"/> is the new name</param>
/// <param name="PreviousName">The name it had before</param>
public sealed record HubClientRenamedEventArgs(HubConnectedClient Client, string? PreviousName);
