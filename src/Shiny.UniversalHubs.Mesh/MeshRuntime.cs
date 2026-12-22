using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs;

/// <summary>
/// A node: links (who it is connected to, both ways), the receive pipeline (dedup, signatures, trust, routes, relaying)
/// and the clock (retries, ordering waits, dialing). Sending and calls are in the other parts.
/// </summary>
internal sealed partial class MeshRuntime : IMesh, IAsyncDisposable
{
    const string PendingHelloKey = "mesh.hello";
    const string LinkKey = "mesh.link";

    readonly IServiceProvider services;
    readonly MeshSettings settings;
    readonly MeshOptions options;
    readonly ILogger? logger;
    readonly MeshKeyring keyring = new();
    readonly SeenCache<(Guid, byte)> seen;
    readonly SeenCache<Guid> handled;
    readonly MeshStore store;
    readonly MeshOrdering ordering;
    readonly MeshRoutes routes;
    readonly IMeshTrust? trust;
    readonly ConcurrentDictionary<string, (bool Trusted, DateTimeOffset At)> trusted = new();

    readonly object gate = new();
    readonly object linkStateGate = new();
    readonly Dictionary<string, MeshLink> links = new();
    readonly HashSet<string> dialing = new();
    // neighbours whose link closed while this node was dialing them: their routes go only if that dial doesn't link them
    readonly HashSet<string> forgetAfterDial = new();
    // what a link closed in favour of one still on its way held, by neighbour - sent on that one when it comes
    readonly Dictionary<string, List<MeshEnvelope>> stranded = new();
    readonly Dictionary<string, (DateTimeOffset Until, int Failures)> backoff = new();
    // by the host's key (its HostId): discovery says nothing of node ids - a link proves one at Hello
    readonly Dictionary<string, HubHostInfo> sightings = new();
    readonly Dictionary<string, string> nodeOfHost = new();

    Channel<(MeshEnvelope Envelope, MeshLink From)>? incoming;
    Channel<Func<Task>>? deliveries;
    readonly SemaphoreSlim starting = new(1, 1);
    MeshIdentity? identity;
    CancellationTokenSource? running;
    IDisposable? discovery;
    long epoch;


    /// <summary>
    /// Where the mesh's lanes are measured - the container's instruments
    /// </summary>
    internal HubMetrics Metrics => this.metrics ??= HubMetrics.From(this.services);
    HubMetrics? metrics;


    public MeshRuntime(IServiceProvider services, MeshSettings settings, HubProtocolOptions protocol, IHubSerializer serializer, ILogger<MeshRuntime>? logger = null)
    {
        this.services = services;
        this.settings = settings;
        this.options = settings.Options;
        this.identity = settings.Identity;
        this.protocol = protocol;
        this.Serializer = settings.Serializer ?? serializer;
        this.dispatcher = settings.Dispatcher;
        this.logger = logger;
        this.seen = new SeenCache<(Guid, byte)>(16384, TimeSpan.FromMinutes(10));
        this.handled = new SeenCache<Guid>(8192, this.options.DeliveryTimeout * 4);
        this.store = new MeshStore(this.options);
        this.ordering = new MeshOrdering(this.options.OrderingWindow);
        this.routes = new MeshRoutes(this.options.RouteLifetime);
        this.trust = settings.Trust?.Invoke(services);
        this.sealKeys = new MeshSealKeys(this.options.EncryptionKeyLifetime);
        this.slots = new SemaphoreSlim(this.options.MaxConcurrentCalls);
    }


    internal DateTimeOffset Now => this.options.TimeProvider.GetUtcNow();
    CancellationToken Stopping => this.running?.Token ?? CancellationToken.None;

    MeshIdentity me => this.identity ?? throw new InvalidOperationException("The mesh has no node id until it has started - call Start first");

    /// <summary>
    /// What messages are written with, on every node
    /// </summary>
    internal IHubSerializer Serializer { get; }

    public string NodeId => this.me.NodeId;
    public bool IsRunning => this.running is { IsCancellationRequested: false };

    public event EventHandler? NeighborsChanged;


    public IReadOnlyList<MeshNeighbor> Neighbors
    {
        get
        {
            lock (this.gate)
            {
                return this.links.Values
                    .Select(x => new MeshNeighbor(x.NodeId, x.Dialed, x.RemoteNeighbors, x.LinkedAt))
                    .OrderBy(x => x.NodeId, StringComparer.Ordinal)
                    .ToList();
            }
        }
    }

    public IReadOnlyList<MeshNodeInfo> Nodes => this.routes.Nodes(this.Now);

    int NeighborCount
    {
        get
        {
            lock (this.gate)
                return this.links.Count;
        }
    }


    // ---------------------------------------------------------------- lifetime

    public async Task Start(CancellationToken cancellationToken = default)
    {
        await this.starting.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (this.running == null)
                await this.StartOnce(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // not half started: Start can be called again
            await Quietly(this.Stop()).ConfigureAwait(false);
            throw;
        }
        finally
        {
            this.starting.Release();
        }
    }


    async Task StartOnce(CancellationToken cancellationToken)
    {
        this.identity ??= await MeshIdentity
            .LoadOrCreate(this.services.GetService<IHubKeyStore>() ?? new HubKeyFiles(this.DefaultFolder()), cancellationToken)
            .ConfigureAwait(false);

        CancellationTokenSource cts;
        lock (this.gate)
        {
            cts = new CancellationTokenSource();
            this.running = cts;
            // never the one before, even when started again within a millisecond
            this.epoch = Math.Max(this.epoch + 1, this.Now.ToUnixTimeMilliseconds());
            this.broadcastSequences.Clear();
            this.directSequences.Clear();
            this.incoming = Channel.CreateBounded<(MeshEnvelope, MeshLink)>(
                new BoundedChannelOptions(8192) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
            this.deliveries = Channel.CreateUnbounded<Func<Task>>(new UnboundedChannelOptions { SingleReader = true });
        }

        _ = this.ProcessLoop(this.incoming, cts.Token);
        _ = this.DeliveryLoop(this.deliveries, cts.Token);
        _ = this.TickLoop(cts.Token);

        await this.services.GetRequiredService<IUniversalHubHost>().StartHub<MeshLinkHub>(cancellationToken).ConfigureAwait(false);

        var scanner = this.services.GetRequiredService<IUniversalHubClientFactory<IMeshLink>>().Create();
        this.discovery = scanner.DiscoverAll().Subscribe(
            this.OnSighting,
            ex => this.logger?.LogWarning(ex, "Mesh discovery stopped")
        );
        this.logger?.LogInformation("Mesh node {Node} started", this.me.NodeId);
    }


    // the app's own folder on a phone; on a desktop it is every app's, so the app and the mesh are in the name
    string DefaultFolder() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create),
        AppDomain.CurrentDomain.FriendlyName,
        "mesh",
        this.settings.Name
    );


    public async Task Stop()
    {
        CancellationTokenSource? cts;
        List<MeshLink> closing;
        lock (this.gate)
        {
            cts = this.running;
            this.running = null;
            closing = this.links.Values.ToList();
            this.links.Clear();
            this.sightings.Clear();
            this.dialing.Clear();
            this.forgetAfterDial.Clear();
            this.stranded.Clear();
        }
        if (cts is null)
            return;

        cts.Cancel();
        this.discovery?.Dispose();
        this.discovery = null;
        this.incoming?.Writer.TryComplete();
        this.deliveries?.Writer.TryComplete();

        foreach (var link in closing)
            await link.Close("The node stopped").ConfigureAwait(false);

        await this.services.GetRequiredService<IUniversalHubHost>().StopHub<MeshLinkHub>("The node stopped").ConfigureAwait(false);

        this.FailPending();
        this.CloseChannels();
        this.NeighborsChanged?.Invoke(this, EventArgs.Empty);
    }


    public async ValueTask DisposeAsync()
    {
        await this.Stop().ConfigureAwait(false);
        this.sealKeys.Dispose();
    }


    void EnsureRunning()
    {
        if (!this.IsRunning)
            throw new InvalidOperationException("The mesh isn't running - call Start first");
    }


    // ---------------------------------------------------------------- dialing (this node connects)

    void OnSighting(HubHostInfo host)
    {
        // this app's own server never shows up here: discovery leaves out its HostId
        var key = host.HostId ?? host.Key;
        lock (this.gate)
        {
            if (host.Transports.Count == 0)
                this.sightings.Remove(key);
            else
                this.sightings[key] = host;
        }
        this.TryDial(key);
    }


    void TryDial(string hostKey)
    {
        HubHostInfo? host = null;
        var now = this.Now;
        lock (this.gate)
        {
            var linked = this.nodeOfHost.TryGetValue(hostKey, out var nodeId) && this.links.ContainsKey(nodeId);
            var wanted = this.IsRunning
                && !linked
                && this.sightings.ContainsKey(hostKey)
                && !this.dialing.Contains(hostKey)
                && this.links.Count < this.options.MaxNeighbors
                && (!this.backoff.TryGetValue(hostKey, out var b) || now >= b.Until);

            if (wanted && this.dialing.Add(hostKey))
                host = this.sightings[hostKey];
        }
        if (host != null)
            _ = this.Dial(hostKey, host);
    }


    async Task Dial(string hostKey, HubHostInfo host)
    {
        var client = this.services.GetRequiredService<IUniversalHubClientFactory<IMeshLink>>().Create();
        string? failure = null;
        try
        {
            var properties = new Dictionary<string, string> { [MeshProtocol.NodeIdProperty] = this.me.NodeId };
            await client.Connect(host, new HubConnectOptions(this.me.NodeId, null, properties), this.Stopping).ConfigureAwait(false);

            var nonce = RandomNumberGenerator.GetBytes(MeshProtocol.NonceSize);
            var hello = await client.Hub.Hello(new MeshHello(MeshProtocol.Version, this.Serializer.Name, this.me.NodeId, this.me.PublicKey, nonce, this.NeighborCount, null)).ConfigureAwait(false);
            failure = this.CheckHostHello(hostKey, nonce, hello);

            if (failure is null)
            {
                var nodeId = hello.NodeId;
                var link = new OutboundMeshLink(nodeId, this.me.NodeId, this.Now, client) { RemoteNeighbors = hello.Neighbors, Logger = this.logger };
                // the host may send right after it takes the join - before its answer comes back
                client.Hub.Relayed += e => this.Incoming(e, link);
                client.Disconnected += (_, _) => this.LinkClosed(link);

                var proof = this.me.Sign(MeshProtocol.ProofBytes(hello.Nonce, this.me.NodeId, nodeId));
                var joined = await client.Hub.Join(new MeshJoin(proof)).ConfigureAwait(false);
                failure = joined.Accepted ? this.Register(link) : joined.Reason ?? "Refused";
            }
        }
        catch (Exception ex)
        {
            failure = ex.Message;
        }

        string? unlinked = null;
        if (failure is null)
        {
            lock (this.gate)
            {
                this.backoff.Remove(hostKey);
                this.dialing.Remove(hostKey);
                unlinked = this.DialEnded(hostKey);
            }
        }
        else
        {
            this.logger?.LogDebug("Linking to {Host} failed: {Reason}", hostKey, failure);
            lock (this.gate)
            {
                var failures = this.backoff.TryGetValue(hostKey, out var b) ? b.Failures + 1 : 1;
                var wait = TimeSpan.FromSeconds(Math.Min(60, Math.Pow(2, failures)));
                this.backoff[hostKey] = (this.Now + wait, failures);
                this.dialing.Remove(hostKey);
                unlinked = this.DialEnded(hostKey);
            }
            await Quietly(client.Disconnect()).ConfigureAwait(false);
        }
        if (unlinked != null)
            this.routes.Forget(unlinked);
    }


    // under the gate: the neighbour whose routes waited for this dial, when it didn't link them again
    string? DialEnded(string hostKey)
    {
        if (!this.nodeOfHost.TryGetValue(hostKey, out var nodeId) || !this.forgetAfterDial.Remove(nodeId))
            return null;

        this.stranded.Remove(nodeId);
        return this.links.ContainsKey(nodeId) ? null : nodeId;
    }


    /// <summary>
    /// The host's hello: its version, and proof it holds the key of the node id it gives. Remembers which node the host is,
    /// so it isn't dialed again while linked - and a host already linked the other way round isn't joined twice.
    /// </summary>
    string? CheckHostHello(string hostKey, byte[] nonce, MeshHello hello)
    {
        if (hello.Version != MeshProtocol.Version)
            return $"The neighbour speaks mesh protocol {hello.Version}, this node {MeshProtocol.Version}";
        if (!this.IsSameSerializer(hello))
            return this.OtherSerializer(hello);
        if (hello.NodeId is null || hello.PublicKey is null || hello.Proof is null || hello.Nonce is not { Length: MeshProtocol.NonceSize })
            return "Not a mesh node";
        if (hello.NodeId == this.me.NodeId)
            return "That is this node";
        if (!this.keyring.Verify(hello.NodeId, hello.PublicKey, MeshProtocol.ProofBytes(nonce, hello.NodeId, this.me.NodeId), hello.Proof))
            return "The neighbour couldn't prove its node id";

        lock (this.gate)
        {
            this.nodeOfHost[hostKey] = hello.NodeId;
            return this.links.ContainsKey(hello.NodeId) ? "Already linked" : null;
        }
    }


    // a relay can't rewrite what its author signed, so the whole mesh writes the same way
    bool IsSameSerializer(MeshHello hello) => String.Equals(hello.Serializer, this.Serializer.Name, StringComparison.OrdinalIgnoreCase);
    string OtherSerializer(MeshHello hello) => $"The nodes don't write messages the same way: {hello.Serializer} and {this.Serializer.Name}";


    // ---------------------------------------------------------------- the link hub (a neighbour connects)

    sealed record PendingHello(MeshHello Hello, byte[] Nonce, string? Problem);


    internal MeshHello InboundHello(HubConnection connection, MeshHello hello)
    {
        var problem = hello.Version != MeshProtocol.Version
            ? $"This node speaks mesh protocol {MeshProtocol.Version}, not {hello.Version}"
            : !this.IsSameSerializer(hello)
            ? this.OtherSerializer(hello)
            : hello.NodeId == this.me.NodeId || hello.Nonce is not { Length: MeshProtocol.NonceSize } || hello.PublicKey is null || MeshIdentity.NodeIdFor(hello.PublicKey) != hello.NodeId
                ? "Not a mesh node"
                : null;

        var nonce = RandomNumberGenerator.GetBytes(MeshProtocol.NonceSize);
        connection.Properties[PendingHelloKey] = new PendingHello(hello, nonce, problem);

        var proof = problem is null ? this.me.Sign(MeshProtocol.ProofBytes(hello.Nonce!, this.me.NodeId, hello.NodeId)) : null;
        return new MeshHello(MeshProtocol.Version, this.Serializer.Name, this.me.NodeId, this.me.PublicKey, nonce, this.NeighborCount, proof);
    }


    internal MeshJoinResult InboundJoin(HubConnection connection, MeshJoin join)
    {
        var pending = connection.Properties.TryGetValue(PendingHelloKey, out var p) ? p as PendingHello : null;
        string? problem;
        if (pending is null)
            problem = "Say hello first";
        else if (pending.Problem != null)
            problem = pending.Problem;
        else if (join.Proof is null || !this.keyring.Verify(pending.Hello.NodeId, pending.Hello.PublicKey, MeshProtocol.ProofBytes(pending.Nonce, pending.Hello.NodeId, this.me.NodeId), join.Proof))
            problem = "The node couldn't prove its id";
        else
            problem = this.RegisterInbound(connection, pending.Hello);

        return problem is null ? new MeshJoinResult(true, null) : new MeshJoinResult(false, problem);
    }


    string? RegisterInbound(HubConnection connection, MeshHello hello)
    {
        var hub = this.services.GetRequiredService<IHubContext<MeshLinkHub>>();
        var link = new InboundMeshLink(hello.NodeId, hello.NodeId, this.Now, connection.Id, hub) { RemoteNeighbors = hello.Neighbors, Logger = this.logger };
        var problem = this.Register(link);
        if (problem is null)
            connection.Properties[LinkKey] = link;
        return problem;
    }


    internal void InboundForward(HubConnection connection, MeshEnvelope envelope)
    {
        if (connection.Properties.TryGetValue(LinkKey, out var l) && l is InboundMeshLink link)
            this.Incoming(envelope, link);
    }


    internal void InboundClosed(HubConnection connection)
    {
        if (connection.Properties.TryGetValue(LinkKey, out var l) && l is InboundMeshLink link)
            this.LinkClosed(link);
    }


    // ---------------------------------------------------------------- links

    /// <summary>
    /// Takes a link that has proven both ends - null when it is in, otherwise why not
    /// </summary>
    internal string? Register(MeshLink link)
    {
        MeshLink? replaced = null;
        string? problem = null;
        lock (this.gate)
        {
            if (!this.IsRunning)
            {
                problem = "The node is stopping";
            }
            else if (this.links.TryGetValue(link.NodeId, out var existing))
            {
                // two links to one neighbour (both dialed at once): the one the lower id dialed stays, on both ends
                var lower = String.CompareOrdinal(this.me.NodeId, link.NodeId) < 0 ? this.me.NodeId : link.NodeId;
                if (existing.Dialer == link.Dialer || link.Dialer == lower)
                    replaced = existing;
                else
                    problem = "Already linked";
            }
            else if (this.links.Count >= this.options.MaxNeighbors)
            {
                // full - but a node with no links at all gets in, in place of a neighbour that has others
                replaced = link.RemoteNeighbors == 0
                    ? this.links.Values
                        .Where(x => x.RemoteNeighbors >= 2)
                        .OrderByDescending(x => x.RemoteNeighbors)
                        .ThenBy(x => x.NodeId, StringComparer.Ordinal)
                        .FirstOrDefault()
                    : null;
                problem = replaced is null ? "Full" : null;
                if (replaced != null)
                    this.links.Remove(replaced.NodeId);
            }

            if (problem is null)
            {
                this.links[link.NodeId] = link;
            }
        }

        if (problem is null)
        {
            this.logger?.LogInformation("Linked with {Node} ({Direction})", link.NodeId, link.Dialed ? "dialed" : "joined");
            link.Undelivered = this.HandOver;
            link.StartPump();
            link.Enqueue(this.HopLocal(MeshKind.Summary, link.NodeId, this.SummaryPayload()));
            List<MeshEnvelope>? waited;
            lock (this.gate)
                this.stranded.Remove(link.NodeId, out waited);
            foreach (var envelope in waited ?? [])
                link.Enqueue(envelope);
            this.LinksChanged();
        }
        if (replaced != null)
        {
            if (replaced.NodeId != link.NodeId)
                this.routes.Forget(replaced.NodeId);
            _ = replaced.Close(replaced.NodeId == link.NodeId ? "Linked again" : "Making room for a node with no links");
            this.HandOver(replaced, replaced.TakeUnsent());
        }
        return problem;
    }


    void LinkClosed(MeshLink link)
    {
        bool removed;
        var superseded = false;
        lock (this.gate)
        {
            removed = this.links.TryGetValue(link.NodeId, out var current) && current == link;
            if (removed)
            {
                this.links.Remove(link.NodeId);
                // both dialed at once, and the other end kept this node's dial, which is still on its way here: the
                // neighbour isn't gone, so neither are the routes through it - unless that dial fails
                superseded = this.dialing.Any(x => this.nodeOfHost.TryGetValue(x, out var nodeId) && nodeId == link.NodeId);
                if (superseded)
                    this.forgetAfterDial.Add(link.NodeId);
            }
        }
        link.StopPump();
        this.HandOver(link, link.TakeUnsent());
        if (removed)
        {
            this.logger?.LogInformation("Link with {Node} closed", link.NodeId);
            if (!superseded)
                this.routes.Forget(link.NodeId);
            this.LinksChanged();
        }
    }


    /// <summary>
    /// What a closed link hadn't got across goes on the one that took its place: two links to one neighbour (both dialed at
    /// once) settle on one, and what was on its way on the other would be lost - a broadcast for good, until a summary
    /// shows it missing. Held for the link still on its way; dropped when there is neither.
    /// </summary>
    void HandOver(MeshLink from, List<MeshEnvelope> unsent)
    {
        if (unsent.Count == 0)
            return;

        MeshLink? to = null;
        lock (this.gate)
        {
            if (this.links.TryGetValue(from.NodeId, out var current))
            {
                to = current == from ? null : current;
            }
            else if (this.forgetAfterDial.Contains(from.NodeId))
            {
                if (!this.stranded.TryGetValue(from.NodeId, out var held))
                    this.stranded[from.NodeId] = held = new();
                held.AddRange(unsent.Take(MeshLink.QueueSize - held.Count));
            }
        }
        foreach (var envelope in to == null ? [] : unsent)
            to!.Enqueue(envelope);
    }


    void HandOver(MeshLink from, MeshEnvelope envelope) => this.HandOver(from, [envelope]);


    void LinksChanged()
    {
        // counted and queued in one go: two changes at once must not let the older count reach a neighbour last, where it
        // would stay (nothing sends another until the links change again)
        lock (this.linkStateGate)
        {
            List<MeshLink> all;
            lock (this.gate)
                all = this.links.Values.ToList();

            var count = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(count, all.Count);
            foreach (var link in all)
                link.Enqueue(this.HopLocal(MeshKind.LinkState, link.NodeId, count));
        }

        this.NeighborsChanged?.Invoke(this, EventArgs.Empty);
    }


    byte[] SummaryPayload()
    {
        var summary = this.ordering.Summary();
        summary.AddRange(this.broadcastSequences.Select(x => new MeshSummaryEntry(this.me.NodeId, this.epoch, x.Value, x.Key)));
        return JsonSerializer.SerializeToUtf8Bytes(summary, MeshJsonContext.Default.ListMeshSummaryEntry);
    }


    MeshEnvelope HopLocal(MeshKind kind, string neighbor, byte[] payload)
        => this.NewEnvelope(kind, neighbor, null, 0, payload, 1);


    /// <summary>
    /// Where an envelope goes next: straight to its node when that is a neighbour, along the learned route on a first try,
    /// to every neighbour but the one it came from otherwise
    /// </summary>
    void Transmit(MeshEnvelope envelope, MeshLink? except)
    {
        var now = this.Now;
        List<MeshLink> targets;
        lock (this.gate)
        {
            var destination = envelope.Destination;
            var via = destination != null && envelope.Attempt == 0 ? this.routes.Via(destination, now) : null;
            if (destination != null && this.links.TryGetValue(destination, out var direct))
                targets = [direct];
            else if (via != null && via != except?.NodeId && this.links.TryGetValue(via, out var routed))
                targets = [routed];
            else
                targets = this.links.Values.Where(x => x != except).ToList();
        }
        foreach (var link in targets)
            link.Enqueue(envelope);
    }


    // ---------------------------------------------------------------- receiving

    void Incoming(MeshEnvelope envelope, MeshLink from) => this.incoming?.Writer.TryWrite((envelope, from));


    async Task ProcessLoop(Channel<(MeshEnvelope Envelope, MeshLink From)> channel, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var (envelope, from) in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    await this.Process(envelope, from).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    this.logger?.LogWarning(ex, "A mesh message from {Node} couldn't be handled", from.NodeId);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // stopped
        }
    }


    static bool IsWellFormed(MeshEnvelope e)
        => Enum.IsDefined(e.Kind)
           && (e.Kind == MeshKind.Broadcast ? e is { Method: not null, Destination: null } : e.Destination != null)
           && e.Attempt <= MeshProtocol.MaxAttempts
           && e.Ttl > 0;


    bool Verify(MeshEnvelope e) => this.keyring.Verify(e.Origin, e.OriginKey, MeshProtocol.SignedBytes(e), e.Signature);


    async Task Process(MeshEnvelope envelope, MeshLink from)
    {
        var now = this.Now;
        if (!IsWellFormed(envelope) || envelope.Origin == this.me.NodeId)
            return;

        if (envelope.Kind is MeshKind.Summary or MeshKind.LinkState)
        {
            // between neighbours only: from the neighbour itself, to this node
            if (envelope.Origin == from.NodeId && envelope.Destination == this.me.NodeId && this.Verify(envelope))
                this.HopLocalArrived(envelope, from);
            return;
        }

        // only a genuine copy counts as seen, or a forged one with its id would keep the real one out
        if (this.seen.Contains(Key(envelope)) || !this.Verify(envelope))
            return;
        this.seen.Add(Key(envelope), now);
        if (!await this.IsTrusted(envelope).ConfigureAwait(false))
            return;

        this.routes.Learn(envelope.Origin, from.NodeId, envelope.Hops + 1, now);

        if (envelope.Kind == MeshKind.Broadcast)
        {
            var isStored = !envelope.Flags.HasFlag(MeshFlags.Transient);
            if (isStored)
                this.store.Add(envelope, now);
            // one this node's app doesn't know, or only takes directly, is still passed on
            if (this.dispatcher.CanBroadcast(envelope.Method!))
                this.Offer(new MeshLine(envelope.Origin, envelope.Line), envelope, () => this.StartBroadcast(envelope), now, isStored);
            if (envelope.Ttl > 1)
                this.Transmit(Relay(envelope), from);
        }
        else if (envelope.Destination == this.me.NodeId)
        {
            this.Arrived(envelope, now);
        }
        else if (envelope.Destination != null && envelope.Ttl > 1)
        {
            this.Transmit(Relay(envelope), from);
        }
    }


    static (Guid, byte) Key(MeshEnvelope e) => (e.Id, e.Attempt);

    static MeshEnvelope Relay(MeshEnvelope e) => e with { Ttl = (byte)(e.Ttl - 1), Hops = (byte)Math.Min(255, e.Hops + 1) };


    async ValueTask<bool> IsTrusted(MeshEnvelope e)
    {
        if (this.trust is null)
            return true;

        var now = this.Now;
        if (this.trusted.TryGetValue(e.Origin, out var known) && now - known.At < this.options.TrustLifetime)
            return known.Trusted;

        bool decision;
        try
        {
            decision = await this.trust.TrustOrigin(e.Origin, e.OriginKey, this.Stopping).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.logger?.LogWarning(ex, "The mesh trust check failed for {Node}", e.Origin);
            decision = false;
        }
        this.trusted[e.Origin] = (decision, now);
        return decision;
    }


    void HopLocalArrived(MeshEnvelope envelope, MeshLink from)
    {
        if (envelope.Kind == MeshKind.LinkState && envelope.Payload.Length == 4)
        {
            from.RemoteNeighbors = BinaryPrimitives.ReadInt32BigEndian(envelope.Payload);
        }
        else if (envelope.Kind == MeshKind.Summary)
        {
            // catch-up: what the neighbour hasn't had, as if it had been relayed to it then
            var has = (JsonSerializer.Deserialize(envelope.Payload, MeshJsonContext.Default.ListMeshSummaryEntry) ?? [])
                .Where(x => x is { Origin: not null, Line: not null })
                .GroupBy(x => (x.Origin, x.Line))
                .ToDictionary(x => x.Key, x => x.OrderByDescending(e => e.Epoch).ThenByDescending(e => e.Sequence).First());

            var missing = this.store.Missing(has, this.Now)
                .Where(x => x.Origin == this.me.NodeId || x.Ttl > 1)
                .Select(x => x.Origin == this.me.NodeId ? x : Relay(x));

            foreach (var e in missing)
                from.Enqueue(e);

            this.PullWhatIsMissing(has.Values, from);
        }
    }


    /// <summary>
    /// The neighbour has something newer than this node: it answers with its own summary, and the neighbour sends what it
    /// lacks. A summary is only sent when a link registers, and a message relayed meanwhile onto a link the other end had
    /// already replaced (both dialed at once) is lost - this is how it comes back.
    /// </summary>
    void PullWhatIsMissing(IEnumerable<MeshSummaryEntry> theirs, MeshLink from)
    {
        var mine = this.ordering.Summary()
            .GroupBy(x => (x.Origin, x.Line))
            .ToDictionary(x => x.Key, x => x.OrderByDescending(e => e.Epoch).ThenByDescending(e => e.Sequence).First());

        var lacking = String.Join(',', theirs
            .Where(x => x.Origin != this.me.NodeId)
            .Where(x => !mine.TryGetValue((x.Origin, x.Line), out var m) || x.Epoch > m.Epoch || (x.Epoch == m.Epoch && x.Sequence > m.Sequence))
            .Select(x => $"{x.Origin}/{x.Line}/{x.Epoch}/{x.Sequence}")
            .Order(StringComparer.Ordinal));

        if (lacking.Length == 0 || lacking == from.LastPull)
            return;

        from.LastPull = lacking;
        from.Enqueue(this.HopLocal(MeshKind.Summary, from.NodeId, this.SummaryPayload()));
    }


    /// <summary>
    /// Starts what a message asks for, in its author's order
    /// </summary>
    void Offer(MeshLine line, MeshEnvelope envelope, Func<Task> start, DateTimeOffset now, bool isStored = true)
    {
        var ready = this.ordering.Offer(line, envelope.Epoch, envelope.Sequence, start, now, isStored);
        foreach (var deliver in ready)
            this.deliveries?.Writer.TryWrite(deliver);
    }


    async Task DeliveryLoop(Channel<Func<Task>> channel, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var deliver in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    await deliver().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    this.logger?.LogWarning(ex, "A mesh message handler failed");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // stopped
        }
    }


    // ---------------------------------------------------------------- the clock

    async Task TickLoop(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(this.options.TickInterval, this.options.TimeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    this.Tick();
                }
                catch (Exception ex)
                {
                    this.logger?.LogWarning(ex, "Mesh upkeep failed");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // stopped
        }
    }


    void Tick()
    {
        var now = this.Now;
        foreach (var deliver in this.ordering.Expire(now))
            this.deliveries?.Writer.TryWrite(deliver);

        this.Retry(now);
        this.ExpireReplies(now);
        this.WatchChannels(now);
        this.peerKeys.Prune(now);
        this.sealKeys.Rotate(now);
        this.store.Prune(now);
        foreach (var old in this.trusted.Where(x => now - x.Value.At >= this.options.TrustLifetime).ToList())
            this.trusted.TryRemove(old);

        List<string> seenHosts;
        lock (this.gate)
            seenHosts = this.sightings.Keys.ToList();
        foreach (var nodeId in seenHosts)
            this.TryDial(nodeId);
    }


    static async Task Quietly(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
            // best effort
        }
    }
}
