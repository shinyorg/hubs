using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Shiny.UniversalHubs.Protocol;

namespace Shiny.UniversalHubs;

/// <summary>
/// What a peer-link session needs from the add-on transport that accepted it (Shiny.UniversalHubs.Multipeer,
/// Shiny.UniversalHubs.Nearby). Everything past advertising is the same for every peer-to-peer radio.
/// </summary>
internal interface IPeerHostTransport
{
    /// <summary>
    /// The transport hubs see their clients on (HubConnection.Transport)
    /// </summary>
    IHubTransport HubTransport { get; }

    /// <summary>
    /// Prefixed to the session id to make the connection id: <c>mc:</c>, <c>nb:</c>
    /// </summary>
    string ConnectionPrefix { get; }

    /// <summary>
    /// What a session that hasn't finished its handshake counts against - the hub an HTTP request named, null for the
    /// whole transport
    /// </summary>
    object? PendingScope => null;

    UniversalHubHost Host { get; }
    UniversalServerOptions ServerOptions { get; }
    ILogger? Logger { get; }

    /// <summary>
    /// The running hub a handshake asks for, by name
    /// </summary>
    IHubBinding? FindRunning(string? key);

    /// <summary>
    /// What the transport tells hubs about a session's peer - HubConnection.Get&lt;T&gt;() finds it by type (MultipeerPeer,
    /// NearbyPeer, the HTTP request)
    /// </summary>
    object CreatePeer(IPeerConnection connection);

    /// <summary>
    /// A feature of the session's peer that isn't the peer object itself (eg. the HTTP request's ClaimsPrincipal) - null
    /// when the transport has no such thing
    /// </summary>
    object? GetFeature(object peer, Type type) => null;

    /// <summary>
    /// What the host app attached to this session when it accepted it (HubConnectedClient.HostProperties) - null for none
    /// </summary>
    IReadOnlyDictionary<string, string>? HostProperties => null;

    void Remove(PeerHostSession session);

    /// <summary>
    /// Every session the transport has open
    /// </summary>
    IEnumerable<PeerHostSession> Sessions { get; }
}


/// <summary>
/// Runs the app's acceptor at a session's handshake, for a transport that has nowhere earlier to ask (the Bluetooth L2CAP
/// link): the hub asked for and the client's handshake properties, or null properties for a resume
/// </summary>
internal delegate Task<HubAcceptResult> PeerSessionAccept(IHubBinding hub, IReadOnlyDictionary<string, string>? properties, CancellationToken cancellationToken);


/// <summary>
/// One client's peer-link session on the host (Multipeer, Nearby): runs its calls through the hub and carries the hub's pushes back
/// </summary>
/// <param name="hostProperties">What the app's acceptor attached when the transport accepted this peer - over the transport's own</param>
/// <param name="accept">Asks the app's acceptor at the handshake - null when the transport asked before the session existed</param>
internal sealed class PeerHostSession(
    IPeerHostTransport transport,
    IPeerConnection connection,
    IReadOnlyDictionary<string, string>? hostProperties = null,
    PeerSessionAccept? accept = null
) : IPeerConnectionHandler, IHubPeerChannel, IHoldsSends
{
    // a client with a hub is past any pairing, so both are on the same connection
    public void HoldSends() => (connection as IHoldsSends)?.HoldSends();
    public void ReleaseSends() => (connection as IHoldsSends)?.ReleaseSends();

    // a client that pairs: the link everything of its session goes through, and the one it opened
    readonly IPeerConnection outer = connection;
    SecureLink? secure;
    volatile bool pairing;
    readonly object sendLock = new();
    readonly ConcurrentDictionary<uint, CancellationTokenSource> calls = new();
    readonly ConcurrentDictionary<uint, PendingUpload> uploads = new();
    readonly CancellationTokenSource lifetime = new();
    readonly PendingClientCalls clientCalls = new();
    PeerMediaChannel? media;
    HubDisconnect? ending;
    int handshaking;
    int closed;
    int behind;
    // the hub's names by number, once the reply that lists them is on its way
    // what the two sides agreed to compress from - null when they don't
    int? compressFrom;
    // a resume waiting for the client's signature
    ChallengedResume? challenged;
    sealed record ChallengedResume(PeerMessage Resume, HubResumeChallenge Challenge);
    IReadOnlyDictionary<string, int>? numbers;


    /// <summary>
    /// The hub connection this session carries - a fresh id, or the held connection's when the session resumed one
    /// </summary>
    public string ConnectionId { get; private set; } = transport.ConnectionPrefix + Guid.NewGuid().ToString("N");

    /// <summary>
    /// The hub this session hand-shook with, null before then
    /// </summary>
    public IHubBinding? Binding { get; private set; }

    ILogger? Logger => transport.Logger;

    /// <summary>
    /// Connected, and not (yet) in a hub
    /// </summary>
    internal bool IsPending => this.Binding == null && Volatile.Read(ref this.closed) == 0;

    internal long Opened { get; } = Stopwatch.GetTimestamp();


    /// <summary>
    /// Starts the connection. A peer that never hand-shakes is dropped, and so is the oldest of too many that haven't yet.
    /// Call it once the transport lists the session.
    /// </summary>
    public void Start()
    {
        connection.Start(this);
        _ = this.EnforceHandshake();

        var pending = transport.Sessions.Where(x => x.IsPending && ReferenceEquals(x.PeerTransport.PendingScope, transport.PendingScope)).ToList();
        // every one past the limit: two arriving together would otherwise both pick the same oldest
        foreach (var oldest in pending.OrderBy(x => x.Opened).Take(pending.Count - transport.ServerOptions.MaxPendingHandshakes))
        {
            oldest.Logger?.LogWarning("More than {Max} connections haven't finished their handshake - dropping the oldest", transport.ServerOptions.MaxPendingHandshakes);
            oldest.Close();
        }
    }


    async Task EnforceHandshake()
    {
        var timeout = transport.ServerOptions.HandshakeTimeout;
        if (timeout <= TimeSpan.Zero)
            return;

        try
        {
            await Task.Delay(timeout, this.lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        // sent and still being decided (by a person, perhaps) is the acceptor's time, not the peer's
        if (Volatile.Read(ref this.handshaking) == 0 && !this.pairing)
        {
            this.Logger?.LogInformation("Dropping {Peer}: no handshake within {Timeout}", connection.RemoteName, timeout);
            this.Close();
        }
    }


    /// <summary>
    /// What a peer may be told about a failure outside the hub's own code
    /// </summary>
    static string Relayable(Exception ex) => ex is HubException ? ex.Message : "The host could not do that";


    // ---- from the client ----

    public void Received(ReadOnlyMemory<byte> data) => this.Received(data, false);


    /// <param name="isInside">It came through the secure link</param>
    void Received(ReadOnlyMemory<byte> data, bool isInside)
    {
        // whoever calls this is the radio or the socket: nothing the client sent may throw into it
        try
        {
            this.Take(data, isInside);
        }
        catch (Exception ex)
        {
            this.Logger?.LogWarning(ex, "Dropping {Peer}: a message couldn't be taken", connection.RemoteName);
            this.Close();
        }
    }


    void Take(ReadOnlyMemory<byte> data, bool isInside)
    {
        PeerMessage message;
        try
        {
            message = PeerProtocol.Decode(data, this.Binding?.Endpoint.Names, this.compressFrom == null ? 0 : connection.MaxMessageSize);
        }
        catch (Exception ex)
        {
            this.Logger?.LogWarning(ex, "Dropping {Peer}: unreadable message", connection.RemoteName);
            this.Close();
            return;
        }

        if (!isInside && (message.Kind == PeerMessageKind.Secure || this.secure != null))
        {
            this.ReceivedSecure(message);
            return;
        }

        // not the sealed message it came in, or a paired client's would count twice
        HubDiagnostics.Moved(data.Length, true, this.Binding?.Name, transport.HubTransport);

        if (PeerProtocol.TryReadLane(message, out var lane))
        {
            this.Binding?.Endpoint.LaneReceived(this.ConnectionId, this, lane);
            return;
        }

        switch (message.Kind)
        {
            case PeerMessageKind.Handshake:
                _ = this.Handshake(message);
                break;

            case PeerMessageKind.Resume:
                _ = this.Resume(message);
                break;

            case PeerMessageKind.ResumeProof:
                if (Interlocked.Exchange(ref this.challenged, null) is { } asked)
                    _ = this.Resume(asked.Resume, asked.Challenge.Answer(message.Payload));
                break;

            case PeerMessageKind.Invoke:
                _ = this.Invoke(message);
                break;

            case PeerMessageKind.Send:
                _ = this.OneWay(message);
                break;

            case PeerMessageKind.Stream:
                _ = this.Stream(message);
                break;

            case PeerMessageKind.Cancel:
                if (this.calls.TryRemove(message.Id, out var cts))
                    TryCancel(cts);
                break;

            case PeerMessageKind.Rename:
                _ = this.Rename(message);
                break;

            // answered straight away, with no hub code - the round trip is the link's latency
            case PeerMessageKind.Ping:
                this.TrySendPong(message.Id);
                break;

            case PeerMessageKind.Disconnect:
                this.ending ??= new HubDisconnect(HubDisconnectReason.ClientDisconnect, this.ReadHangUp(message));
                this.Close();
                break;

            case PeerMessageKind.FileRequest:
                _ = this.FileRequest(message);
                break;

            case PeerMessageKind.MediaOpen:
                this.OpenMedia(message);
                break;

            case PeerMessageKind.ClientCallResult:
                this.clientCalls.Complete(message.Id, message.Payload);
                break;

            case PeerMessageKind.ClientCallError:
                this.clientCalls.Fail(message.Id, this.ReadClientError(message));
                break;

            case PeerMessageKind.MediaPacket:
                Volatile.Read(ref this.media)?.Deliver(message.Payload);
                break;

            case PeerMessageKind.MediaClose:
                Interlocked.Exchange(ref this.media, null)?.Closed();
                break;

            default:
                this.Logger?.LogDebug("Ignoring {Kind} from {Peer}", message.Kind, connection.RemoteName);
                break;
        }
    }


    // ---- a client that pairs ----

    void ReceivedSecure(PeerMessage message)
    {
        if (OperatingSystem.IsBrowser())
            return;

        // a session is secure from its first message or not at all, and then nothing else is taken outside of it
        if (message.Kind != PeerMessageKind.Secure || (this.secure == null && Volatile.Read(ref this.handshaking) == 1))
        {
            this.Logger?.LogWarning("Dropping {Peer}: a message that doesn't belong on its link", connection.RemoteName);
            this.outer.Dispose();
        }
        else if (transport.Host.Pairing is { } side)
        {
            if (this.secure == null)
            {
                this.pairing = true;
                this.secure = new SecureLink(this.outer, side, this.Logger) { Forgotten = this.Forgotten };
                _ = this.Secure(this.secure);
            }
            this.secure.ReceivedSecure(message.Payload.Span);
        }
        else
        {
            this.Logger?.LogInformation("Refused {Peer}: it wants to pair, and this host doesn't (server.Pairing)", connection.RemoteName);
            SecureLink.Refuse(this.outer, "This host doesn't pair");
        }
    }


    [System.Runtime.Versioning.UnsupportedOSPlatform("browser")]
    async Task Secure(SecureLink link)
    {
        try
        {
            var name = transport.ServerOptions.LocalName ?? Environment.MachineName;
            var secured = await link.Accept(name, this.CreateFileLimits(), this.lifetime.Token).ConfigureAwait(false);
            connection = secured;
            this.pairing = false;
            // paired or recognized: now the hub's handshake has its time to arrive
            _ = this.EnforceHandshake();
            secured.Start(new Inside(this));
        }
        catch (Exception ex)
        {
            // it closed the link, which ends this session
            this.Logger?.LogDebug(ex, "No secure link with {Peer}", this.outer.RemoteName);
        }
    }


    // uploads arrive inside: only to a hub's session, named as one it asked for, within the host's size limit
    WebSocketFileLimits CreateFileLimits()
    {
        var files = transport.ServerOptions.FileTransfers;
        return new WebSocketFileLimits(
            files?.MaxUploadSize,
            WebSocketFileLimits.DefaultMaxOpenFiles,
            (name, _) => files is { AllowUploads: true } && this.Binding != null && PeerProtocol.ReadFileResourceId(name) != null
        );
    }


    void Forgotten()
    {
        if (this.Binding is { } hub)
            _ = hub.Endpoint.Disconnect(this.ConnectionId, new HubDisconnect(HubDisconnectReason.ServerDisconnect, "This device is no longer paired"));
        else
            this.Close();
    }


    /// <summary>
    /// What the secure link reports. Its end is the outer link's too, which is how the session hears of it.
    /// </summary>
    sealed class Inside(PeerHostSession session) : IPeerConnectionHandler
    {
        public void Received(ReadOnlyMemory<byte> message) => session.Received(message, true);
        public void FileProgress(string name, double fraction) => session.FileProgress(name, fraction);
        public void FileReceived(string name, string? path, Exception? error) => session.FileReceived(name, path, error);
        public void Closed() => session.outer.Dispose();
    }


    /// <summary>
    /// The client's goodbye message - none when the payload can't be read (it is leaving either way)
    /// </summary>
    string? ReadHangUp(PeerMessage message)
    {
        try
        {
            return message.Read(PeerJsonContext.Default.HubHangUp).Message;
        }
        catch (Exception ex)
        {
            this.Logger?.LogDebug(ex, "Unreadable disconnect from {Peer}", connection.RemoteName);
            return null;
        }
    }


    Exception ReadClientError(PeerMessage message)
    {
        try
        {
            var error = message.Read(PeerJsonContext.Default.PeerError);
            return new HubRemoteException(error.Type, error.Message);
        }
        catch (Exception ex)
        {
            return new HubProtocolException($"Unreadable client call error: {ex.Message}");
        }
    }


    /// <summary>
    /// A finishing call disposes its token source - a cancel racing it has nothing left to cancel
    /// </summary>
    static void TryCancel(CancellationTokenSource cts)
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }


    public void FileProgress(string name, double fraction)
    {
        // the client reports its own upload progress
    }


    public void FileReceived(string name, string? path, Exception? error)
    {
        var id = PeerProtocol.ReadFileResourceId(name);
        if (id == null || !this.uploads.TryRemove(id.Value, out var upload))
        {
            DeleteQuietly(path);
            return;
        }
        _ = Task.Run(() => this.Store(id.Value, upload, path, error));
    }


    public void Closed()
    {
        if (Interlocked.Exchange(ref this.closed, 1) == 1)
            return;

        if (!OperatingSystem.IsBrowser())
            this.secure?.Closed();

        // lifetime is never disposed, and cancels every call linked to it - the per-call ones may be disposed already
        TryCancel(this.lifetime);
        foreach (var call in this.calls.Values)
            TryCancel(call);
        Interlocked.Exchange(ref this.media, null)?.Closed();
        this.uploads.Clear();
        this.clientCalls.Close(new HubDisconnectedException("The client's link closed before it answered"));

        // the hub forgets clients it disconnected itself - this only matters when the client left or the link dropped.
        // A connected client's peer is forgotten once the hub has run OnDisconnectedAsync (HubBinding).
        // a session that drops without a goodbye leaves a resumable client held; one that was resumed elsewhere is ignored
        if (this.Binding is { } hub)
            hub.Endpoint.Disconnected(this.ConnectionId, this, this.ending ?? new HubDisconnect(HubDisconnectReason.ClientTimeout));
        transport.Remove(this);
        this.Logger?.LogDebug("{Transport} session {Id} closed", transport.HubTransport.DisplayName, this.ConnectionId);
    }


    public void Close() => connection.Dispose();


    // ---- to the client (IHubPeerChannel) ----

    public IHubTransport Transport => transport.HubTransport;

    internal IPeerHostTransport PeerTransport => transport;

    public object? GetFeature(Type type) => type == typeof(PairedDevice) ? connection.Device : this.peer is { } p ? (type.IsInstanceOfType(p) ? p : transport.GetFeature(p, type)) : null;
    object? peer;

    public Task Push(string eventName, byte[] arguments, CancellationToken cancellationToken)
        => this.Push(eventName, arguments, default, cancellationToken);


    public Task Push(string eventName, byte[] arguments, HubMessageDelivery delivery, CancellationToken cancellationToken)
    {
        this.Send(new PeerSend(PeerMessageKind.Push, 0, eventName, arguments) { Number = this.NumberOf(eventName), Delivery = delivery });
        return Task.CompletedTask;
    }


    int NumberOf(string name) => Volatile.Read(ref this.numbers) is { } known && known.TryGetValue(name, out var number) ? number : 0;


    public Task Disconnect(HubDisconnect disconnect, CancellationToken cancellationToken)
    {
        this.ending ??= disconnect;
        try
        {
            this.Send(PeerProtocol.Encode(
                PeerMessageKind.Disconnect, 0, null,
                new HubHangUp((int)disconnect.Reason, disconnect.Message),
                PeerJsonContext.Default.HubHangUp
            ));
        }
        catch (Exception ex)
        {
            this.Logger?.LogDebug(ex, "Could not tell {Peer} why it was disconnected", connection.RemoteName);
        }

        // the client hangs up when it reads that - this is for one that doesn't
        _ = Task.Delay(TimeSpan.FromSeconds(2)).ContinueWith(_ => this.Close(), TaskScheduler.Default);
        return Task.CompletedTask;
    }


    public Task<Task<ReadOnlyMemory<byte>>> Call(string name, byte[] arguments, CancellationToken cancellationToken)
    {
        var (id, answer) = this.clientCalls.Start(
            id => this.TrySend(PeerProtocol.Encode(PeerMessageKind.ClientCallCancel, id, null, [])),
            cancellationToken
        );
        try
        {
            this.Send(new PeerSend(PeerMessageKind.ClientCall, id, name, arguments) { Number = this.NumberOf(name) });
        }
        catch (Exception ex)
        {
            this.clientCalls.Abandon(id);
            throw new HubDisconnectedException($"Could not send {name} to the client: {ex.Message}");
        }
        return Task.FromResult(answer);
    }


    public HubLaneSettings? Lanes => connection.Lanes;


    public ValueTask SendLane(HubLaneMessage message)
    {
        var send = PeerProtocol.ToSend(message);
        ValueTask sending;
        lock (this.sendLock)
            sending = connection.SendLane(send);
        if (HubDiagnostics.MeasuresBytes)
            HubDiagnostics.Moved(send.Size, false, this.Binding?.Name, transport.HubTransport);
        return sending;
    }


    void TrySend(byte[] message)
    {
        try
        {
            this.Send(message);
        }
        catch (Exception ex)
        {
            this.Logger?.LogDebug(ex, "Could not send to {Peer}", connection.RemoteName);
        }
    }


    public Task HostRenamed(string? hostName, CancellationToken cancellationToken)
    {
        this.Send(PeerProtocol.Encode(PeerMessageKind.HostRenamed, 0, null, new PeerRename(hostName), PeerJsonContext.Default.PeerRename));
        return Task.CompletedTask;
    }


    // ---- calls ----

    async Task Handshake(PeerMessage message)
    {
        if (Interlocked.Exchange(ref this.handshaking, 1) == 1)
        {
            this.SendError(message.Id, nameof(HubProtocolException), "Already connected");
            return;
        }

        string? rejection;
        HubHandshake? handshake = null;
        try
        {
            handshake = message.Read(PeerJsonContext.Default.HubHandshake);
        }
        catch (Exception ex)
        {
            this.Logger?.LogDebug(ex, "Malformed handshake from {Peer}", connection.RemoteName);
        }

        var hub = transport.FindRunning(message.Name);
        if (handshake == null)
            rejection = "Malformed handshake";
        else if (hub == null)
            rejection = "Hub is not running";
        else if (handshake.Protocol != PeerProtocol.Version)
            rejection = $"Unsupported protocol version {handshake.Protocol}";
        else
        {
            this.peer = transport.CreatePeer(this.outer);   // its own link, not the secure one inside: the one it knows the device by
            this.Binding = hub;
            try
            {
                var accepted = await this.Accept(hub, handshake.Properties).ConfigureAwait(false);
                rejection = accepted.IsAccepted ? null : accepted.Reason;
                if (accepted.IsAccepted)
                    rejection = await this.Connect(hub, handshake, accepted).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                this.Logger?.LogWarning(ex, "Handshake from {Peer} failed", connection.RemoteName);
                rejection = Relayable(ex);
            }
            if (rejection != null)
            {
                this.Binding = null;
            }
        }

        // only a client that can come back is held
        var token = rejection == null && handshake!.Resumable ? hub!.Endpoint.EnableResume(this.ConnectionId) : null;
        this.Reply(message.Id, rejection, token, hub);
        if (rejection != null)
        {
            this.Logger?.LogInformation("Refused {Peer}: {Reason}", connection.RemoteName, rejection);
            _ = Task.Delay(TimeSpan.FromSeconds(2)).ContinueWith(_ => this.Close(), TaskScheduler.Default);
        }
    }


    /// <summary>
    /// The app's acceptor, when this transport asks it at the handshake - accepted when it asked earlier (or has none)
    /// </summary>
    Task<HubAcceptResult> Accept(IHubBinding hub, IReadOnlyDictionary<string, string>? properties)
        => accept == null ? Task.FromResult(HubAcceptResult.Accepted) : accept(hub, properties, this.lifetime.Token);


    Task<string?> Connect(IHubBinding hub, HubHandshake handshake, HubAcceptResult accepted) => hub.Endpoint.Connect(
        this.ConnectionId,
        new HandshakeInfo(FrameCodec.ProtocolVersion, handshake.Name, handshake.AppVersion, handshake.Properties, Serializer: handshake.Serializer)
        {
            ClientCalls = handshake.ClientCalls,
            Compression = handshake.Compression,
            ResumeKey = handshake.ResumeKey,
            AccessToken = handshake.AccessToken,
            Serializers = handshake.Serializers,
            // what the acceptor said, then what the transport itself was handed (eg. AcceptAsync's properties) over it
            HostProperties = HubAcceptResult.Merge(accepted.HostProperties, hostProperties ?? transport.HostProperties)
        },
        this,
        this.lifetime.Token
    );


    /// <summary>
    /// A client whose session dropped, back on this new one with its resume token. Accepted, this session takes over the
    /// held connection - its id, groups and Items - the reply goes out, then the pushes it missed.
    /// </summary>
    async Task Resume(PeerMessage message, HubResumeProof? proof = null)
    {
        if (Interlocked.Exchange(ref this.handshaking, 1) == 1)
        {
            this.SendError(message.Id, nameof(HubProtocolException), "Already connected");
            return;
        }

        PeerResume? resume = null;
        try
        {
            resume = message.Read(PeerJsonContext.Default.PeerResume);
        }
        catch (Exception ex)
        {
            this.Logger?.LogDebug(ex, "Malformed resume from {Peer}", connection.RemoteName);
        }

        var hub = transport.FindRunning(message.Name);
        if (proof == null && resume != null && hub?.Endpoint.ChallengeResume(resume.Token) is { } challenge)
        {
            // back here with the answer - until then it is still a session that hasn't finished its handshake
            Volatile.Write(ref this.challenged, new ChallengedResume(message, challenge));
            Volatile.Write(ref this.handshaking, 0);
            this.Send(PeerMessageKind.ResumeChallenge, message.Id, null, challenge.Nonce);
            return;
        }

        string? rejection;
        if (resume == null)
            rejection = "Malformed resume";
        else if (hub == null)
            rejection = "Hub is not running";
        else
        {
            try
            {
                // asked again on a resume, so a peer refused since can't come back - the connection keeps the host
                // properties it was first accepted with
                var accepted = await this.Accept(hub, null).ConfigureAwait(false);
                rejection = accepted.IsAccepted ? null : accepted.Reason;
                if (accepted.IsAccepted)
                {
                    Func<string, Task> resumed = connectionId =>
                    {
                        // under the hub's send lock: this session is the connection now, and its reply goes ahead of the replay
                        this.ConnectionId = connectionId;
                        this.Binding = hub;
                        this.peer = transport.CreatePeer(this.outer);   // its own link, not the secure one inside: the one it knows the device by
                        this.Reply(message.Id, null, resume.Token, hub);
                        return Task.CompletedTask;
                    };
                    rejection = await hub.Endpoint.Resume(
                        new HubResumeRequest(resume.Token) { Proof = proof, AccessToken = resume.AccessToken },
                        transport.ConnectionPrefix,
                        this,
                        resumed,
                        this.lifetime.Token
                    ).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                this.Logger?.LogWarning(ex, "Resume from {Peer} failed", connection.RemoteName);
                rejection = Relayable(ex);
            }
        }

        if (rejection == null && Volatile.Read(ref this.closed) == 1)
        {
            // this session closed before the resume reached it, so Closed() had no hub to tell - the hub would keep the
            // client on a dead session forever. Told now; a no-op when Closed() did see the binding.
            hub!.Endpoint.Disconnected(this.ConnectionId, this, this.ending ?? new HubDisconnect(HubDisconnectReason.ClientTimeout));
            return;
        }

        if (rejection == null)
        {
            // the session the client dropped from, if the host hasn't seen it end yet - it no longer speaks for anyone
            foreach (var old in transport.Sessions.Where(x => !ReferenceEquals(x, this) && x.ConnectionId == this.ConnectionId).ToList())
                old.Close();

            this.Logger?.LogInformation("{Peer} resumed {Connection}", connection.RemoteName, this.ConnectionId);
            return;
        }

        this.Logger?.LogInformation("Could not resume {Peer}: {Reason}", connection.RemoteName, rejection);
        this.Reply(message.Id, rejection, null, hub);
        _ = Task.Delay(TimeSpan.FromSeconds(2)).ContinueWith(_ => this.Close(), TaskScheduler.Default);
    }


    void TrySendPong(uint id)
    {
        try
        {
            this.Send(new PeerSend(PeerMessageKind.Pong, id, null, DeviceClock.Now()));
        }
        catch (Exception ex)
        {
            this.Logger?.LogDebug(ex, "Could not answer {Peer}'s ping", connection.RemoteName);
        }
    }


    void Reply(uint id, string? rejection, string? resumeToken, IHubBinding? hub)
    {
        var host = transport.Host;
        var window = resumeToken != null && hub != null ? (int)Math.Ceiling(hub.Endpoint.ResumeWindow.TotalSeconds) : 0;
        var compressFrom = rejection == null ? hub?.Endpoint.GetCompression(this.ConnectionId) : null;
        this.compressFrom = compressFrom;
        try
        {
            var reply = JsonSerializer.SerializeToUtf8Bytes(
                new PeerHandshakeReply(
                    rejection == null,
                    rejection,
                    host.HostName,
                    host.HostId,
                    rejection == null && host.FilesEnabled,
                    rejection == null ? host.MediaMaxPacketSize : null,
                    window > 0 ? resumeToken : null,
                    window > 0 ? window : null
                )
                {
                    Ping = rejection == null ? true : null,
                    Serializer = rejection == null ? hub?.Endpoint.GetSerializer(this.ConnectionId) : null,
                    Names = rejection == null && hub?.Endpoint.Names is { Count: > 0 } names ? names : null,
                    CompressFrom = compressFrom
                },
                PeerJsonContext.Default.PeerHandshakeReply
            );
            this.Send(new PeerSend(PeerMessageKind.HandshakeReply, id, null, reply));
            // the reply is ahead of anything sent from here on, so the client knows the numbers by then
            if (rejection == null)
                Volatile.Write(ref this.numbers, hub?.Endpoint.Numbers);
        }
        catch (Exception ex)
        {
            this.Logger?.LogDebug(ex, "Could not answer {Peer}'s handshake", connection.RemoteName);
        }
    }


    async Task Invoke(PeerMessage message)
    {
        if (this.Check(message, HubMethodKind.Invoke) is not { } endpoint)
            return;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(this.lifetime.Token);
        this.calls[message.Id] = cts;
        HubInvocationResult? result = null;
        try
        {
            result = await endpoint.Invoke(this.ConnectionId, message.Name!, message.Payload, cts.Token).ConfigureAwait(false);
            this.Send(PeerMessageKind.Completion, message.Id, null, result.Result ?? ReadOnlyMemory<byte>.Empty);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // the caller gave up or is gone - nobody is waiting for a reply
        }
        catch (Exception ex)
        {
            this.Logger?.LogWarning(ex, "{Hub} call failed", this.Binding?.Name);
            this.SendError(message.Id, HubRemoteException.TypeOf(ex), ex.Message);
        }
        finally
        {
            this.calls.TryRemove(message.Id, out _);
        }

        // Context.Abort() takes effect once the reply is out, as it does over BLE and HTTP
        if (result?.AbortRequested == true)
            await endpoint.Disconnect(this.ConnectionId, new HubDisconnect(HubDisconnectReason.ServerDisconnect, result.AbortReason)).ConfigureAwait(false);
    }


    /// <summary>
    /// A one-way call: the caller isn't waiting, so a failure is only logged (by the hub, once)
    /// </summary>
    async Task OneWay(PeerMessage message)
    {
        if (this.Binding is not { } hub)
            return;

        var method = message.Name ?? String.Empty;
        if (hub.Endpoint.GetMethodKind(method) != HubMethodKind.Invoke)
        {
            this.Logger?.LogWarning("{Hub} has no method '{Method}' that {Peer} can call one-way", hub.Name, method, connection.RemoteName);
            return;
        }

        HubInvocationResult? result = null;
        try
        {
            result = await hub.Endpoint.Send(this.ConnectionId, method, message.Payload, this.lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (this.lifetime.IsCancellationRequested)
        {
        }
        catch (HubTooEarlyException ex)
        {
            this.Logger?.LogDebug("{Hub} ignored {Method}: {Reason}", hub.Name, method, ex.Message);
        }
        catch (Exception ex)
        {
            this.Logger?.LogWarning(ex, "{Hub} one-way call {Method} failed", hub.Name, method);
        }

        if (result?.AbortRequested == true)
            await hub.Endpoint.Disconnect(this.ConnectionId, new HubDisconnect(HubDisconnectReason.ServerDisconnect, result.AbortReason)).ConfigureAwait(false);
    }


    async Task Stream(PeerMessage message)
    {
        if (this.Check(message, HubMethodKind.Stream) is not { } endpoint)
            return;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(this.lifetime.Token);
        this.calls[message.Id] = cts;
        HubStreamInvocation? stream = null;
        try
        {
            stream = endpoint.StartStream(this.ConnectionId, message.Name!, message.Payload, cts.Token);
            await foreach (var item in stream.Items.WithCancellation(cts.Token).ConfigureAwait(false))
            {
                // never far ahead of the link: a cancel then takes effect within a little of what was sent
                await connection.WaitForRoom(cts.Token).ConfigureAwait(false);
                this.Send(PeerMessageKind.StreamItem, message.Id, null, item);
            }

            this.Send(PeerMessageKind.StreamEnd, message.Id, null, default);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            this.Logger?.LogWarning(ex, "{Hub} stream failed", this.Binding?.Name);
            this.SendError(message.Id, HubRemoteException.TypeOf(ex), ex.Message);
        }
        finally
        {
            this.calls.TryRemove(message.Id, out _);
        }

        // Context.Abort() takes effect once StreamEnd (or the error) is out, however the stream ended
        if (stream?.AbortRequested == true)
            await endpoint.Disconnect(this.ConnectionId, new HubDisconnect(HubDisconnectReason.ServerDisconnect, stream.AbortReason)).ConfigureAwait(false);
    }


    async Task Rename(PeerMessage message)
    {
        if (this.Binding is not { } hub)
        {
            this.SendError(message.Id, nameof(HubProtocolException), "Handshake required");
            return;
        }
        try
        {
            var rename = message.Read(PeerJsonContext.Default.PeerRename);
            var refusal = await hub.Endpoint.Rename(this.ConnectionId, rename.Name, this.lifetime.Token).ConfigureAwait(false);
            if (refusal == null)
                this.Send(PeerMessageKind.Completion, message.Id, null, default);
            else
                this.SendError(message.Id, HubRemoteException.RenameRefused, refusal);
        }
        catch (Exception ex) when (!this.lifetime.IsCancellationRequested)
        {
            this.Logger?.LogWarning(ex, "Renaming {Peer} failed", connection.RemoteName);
            this.SendError(message.Id, HubRemoteException.TypeOf(ex), Relayable(ex));
        }
    }


    /// <summary>
    /// The hub's endpoint when the call may go ahead; otherwise answers with the error and returns null
    /// </summary>
    IHubEndpoint? Check(PeerMessage message, HubMethodKind expected)
    {
        if (this.Binding is not { } hub)
        {
            this.SendError(message.Id, nameof(HubProtocolException), "Handshake required");
            return null;
        }

        var method = message.Name ?? String.Empty;
        var kind = hub.Endpoint.GetMethodKind(method);
        if (kind == expected)
            return hub.Endpoint;

        // the same wording and error type as BLE and HTTP
        this.SendError(message.Id, "HubMethodNotFound", kind == HubMethodKind.NotFound
            ? $"{hub.Name} has no method '{method}'"
            : $"'{method}' is {(kind == HubMethodKind.Stream ? "a stream" : "not a stream")}");
        return null;
    }


    // ---- files ----

    async Task FileRequest(PeerMessage message)
    {
        PeerFileRequest request;
        try
        {
            request = message.Read(PeerJsonContext.Default.PeerFileRequest);
        }
        catch (Exception ex)
        {
            this.Logger?.LogDebug(ex, "Malformed file request from {Peer}", connection.RemoteName);
            this.ReplyFile(message.Id, 400, "Malformed file request", null);
            return;
        }

        var ft = transport.ServerOptions.FileTransfers;
        var client = this.Binding is { } hub ? hub.Endpoint.FindClient(this.ConnectionId) : null;
        if (client == null)
        {
            this.ReplyFile(message.Id, 401, "Handshake required", null);
            return;
        }
        if (ft == null || !transport.Host.FilesEnabled)
        {
            this.ReplyFile(message.Id, 404, "This host does not serve files", null);
            return;
        }

        var path = HubFilePaths.Resolve(ft, request.Name);
        var refusal = path == null ? (400, "Invalid file name") : request.Upload ? this.CheckUpload(ft, request, path, client) : this.CheckDownload(ft, request, path, client);
        if (refusal is { } r)
        {
            this.ReplyFile(message.Id, r.Status, r.Message, null);
            return;
        }

        if (request.Upload)
        {
            // the resource follows the reply
            this.uploads[message.Id] = new PendingUpload(request.Name, path!, request.Size!.Value, client, ft, Stopwatch.StartNew());
            this.ReplyFile(message.Id, 200, null, request.Size);
            return;
        }

        var sw = Stopwatch.StartNew();
        var length = new FileInfo(path!).Length;
        this.ReplyFile(message.Id, 200, null, length);
        try
        {
            await connection.SendFile(path!, PeerProtocol.FileResourceName(message.Id), null, this.lifetime.Token).ConfigureAwait(false);
            this.Raise(client, HubTransferDirection.Download, request.Name, path!, length, sw.Elapsed);
        }
        catch (Exception ex)
        {
            this.Logger?.LogInformation(ex, "Sending {File} to {Peer} failed", request.Name, connection.RemoteName);
        }
    }


    (int Status, string Message)? CheckUpload(HubFileTransferOptions ft, PeerFileRequest request, string path, HubConnectedClient client)
    {
        if (!ft.AllowUploads)
            return (403, "Uploads are not allowed");
        if (request.Size == null)
            return (411, "A size is required");
        if (ft.MaxUploadSize is { } max && request.Size > max)
            return (413, $"Uploads are limited to {max} bytes");
        if (!ft.OverwriteExistingUploads && File.Exists(path))
            return (409, "The file already exists");
        var upload = new UniversalHubFileRequest(HubTransferDirection.Upload, request.Name, request.Size, client);
#pragma warning disable CS0618   // served until it goes
        if (transport.ServerOptions.AuthorizeFile?.Invoke(upload) == false)
#pragma warning restore CS0618
            return (403, "The host refused the transfer");

        return null;
    }


    (int Status, string Message)? CheckDownload(HubFileTransferOptions ft, PeerFileRequest request, string path, HubConnectedClient client)
    {
        if (!ft.AllowDownloads)
            return (403, "Downloads are not allowed");
        if (!File.Exists(path))
            return (404, "No such file");
        var download = new UniversalHubFileRequest(HubTransferDirection.Download, request.Name, null, client);
#pragma warning disable CS0618   // served until it goes
        if (transport.ServerOptions.AuthorizeFile?.Invoke(download) == false)
#pragma warning restore CS0618
            return (403, "The host refused the transfer");

        return null;
    }


    void Store(uint id, PendingUpload upload, string? received, Exception? error)
    {
        PeerFileDone done;
        try
        {
            if (error != null || received == null)
            {
                done = new PeerFileDone(false, error?.Message ?? "The file did not arrive", 0);
            }
            else
            {
                var bytes = new FileInfo(received).Length;
                if (bytes != upload.Size)
                {
                    done = new PeerFileDone(false, $"Expected {upload.Size} bytes but received {bytes}", bytes);
                }
                else if (!upload.Options.OverwriteExistingUploads && File.Exists(upload.Path))
                {
                    done = new PeerFileDone(false, "The file already exists", bytes);
                }
                else
                {
                    Directory.CreateDirectory(upload.Options.RootDirectory);
                    File.Move(received, upload.Path, true);
                    received = null;
                    done = new PeerFileDone(true, null, bytes);
                    this.Raise(upload.Client, HubTransferDirection.Upload, upload.Name, upload.Path, bytes, upload.Elapsed.Elapsed);
                }
            }
        }
        catch (Exception ex)
        {
            this.Logger?.LogWarning(ex, "Storing {File} from {Peer} failed", upload.Name, connection.RemoteName);
            done = new PeerFileDone(false, Relayable(ex), 0);
        }
        finally
        {
            DeleteQuietly(received);
        }

        try
        {
            this.Send(PeerProtocol.Encode(PeerMessageKind.FileDone, id, null, done, PeerJsonContext.Default.PeerFileDone));
        }
        catch (Exception ex)
        {
            this.Logger?.LogDebug(ex, "Could not tell {Peer} how its upload went", connection.RemoteName);
        }
    }


    void Raise(HubConnectedClient client, HubTransferDirection type, string name, string path, long bytes, TimeSpan elapsed)
    {
        try
        {
            transport.Host.OnFileTransferred(new HubFileTransferredEventArgs(client, client.Id, type, name, path, bytes, elapsed));
        }
        catch (Exception ex)
        {
            this.Logger?.LogWarning(ex, "FileTransferred handler failed");
        }
    }


    void ReplyFile(uint id, int status, string? message, long? length)
    {
        try
        {
            this.Send(PeerProtocol.Encode(PeerMessageKind.FileReply, id, null, new PeerFileReply(status, message, length), PeerJsonContext.Default.PeerFileReply));
        }
        catch (Exception ex)
        {
            this.Logger?.LogDebug(ex, "Could not answer {Peer}'s file request", connection.RemoteName);
        }
    }


    // ---- media ----

    void OpenMedia(PeerMessage message)
    {
        if (this.Binding is not { } hub)
        {
            this.SendError(message.Id, nameof(HubProtocolException), "Handshake required");
            return;
        }
        if (transport.Host.MediaMaxPacketSize is not { } max)
        {
            this.SendError(message.Id, nameof(HubException), "This host has no media channels");
            return;
        }

        var channel = new PeerMediaChannel((kind, packet) => this.Send(kind, 0, null, packet.ToArray()), this.ConnectionId, max);
        Interlocked.Exchange(ref this.media, channel)?.Closed();
        if (!hub.Endpoint.MediaChannelOpened(this.ConnectionId, channel))
        {
            Interlocked.CompareExchange(ref this.media, null, channel);
            channel.Closed();
            this.SendError(message.Id, nameof(HubException), "Not connected");
            return;
        }
        this.Send(PeerMessageKind.MediaOpened, message.Id, null, default);
    }


    // ---- sending ----

    void Send(PeerMessageKind kind, uint id, string? name, ReadOnlyMemory<byte> payload)
        => this.Send(new PeerSend(kind, id, name, payload));


    void Send(byte[] message)
    {
        try
        {
            // one message at a time, so a session's messages leave in the order they were made
            lock (this.sendLock)
                connection.Send(message);
        }
        catch (PeerQueueFullException ex)
        {
            this.FellBehind(ex);
            throw;
        }
        HubDiagnostics.Moved(message.Length, false, this.Binding?.Name, transport.HubTransport);
    }


    void Send(in PeerSend unpacked)
    {
        var message = PeerProtocol.Pack(unpacked, this.compressFrom);
        try
        {
            lock (this.sendLock)
                connection.Send(message);
        }
        catch (PeerQueueFullException ex)
        {
            this.FellBehind(ex);
            throw;
        }
        if (HubDiagnostics.MeasuresBytes)
            HubDiagnostics.Moved(message.Size, false, this.Binding?.Name, transport.HubTransport);
    }


    /// <summary>
    /// Too much is waiting for this client: a gap in what it is sent would be worse than an end, so it is told why and let go
    /// </summary>
    void FellBehind(PeerQueueFullException ex)
    {
        if (Interlocked.Exchange(ref this.behind, 1) == 1)
            return;

        this.Logger?.LogWarning("{Peer} is too far behind - disconnecting it: {Reason}", connection.RemoteName, ex.Message);
        connection.Abandon();
        var disconnect = new HubDisconnect(HubDisconnectReason.TooSlow, "The connection was too slow to keep up with what the host sent");
        // not here: this runs under the hub's send lock
        _ = Task.Run(() => this.Binding is { } hub ? hub.Endpoint.Disconnect(this.ConnectionId, disconnect) : this.Disconnect(disconnect, CancellationToken.None));
    }


    void SendError(uint id, string type, string message)
    {
        try
        {
            this.Send(PeerProtocol.Encode(PeerMessageKind.Error, id, null, new PeerError(type, message), PeerJsonContext.Default.PeerError));
        }
        catch (Exception ex)
        {
            this.Logger?.LogDebug(ex, "Could not send an error to {Peer}", connection.RemoteName);
        }
    }


    static void DeleteQuietly(string? path)
    {
        if (path == null)
            return;

        try
        {
            File.Delete(path);
        }
        catch
        {
            // a temp file - the OS cleans up
        }
    }


    sealed record PendingUpload(string Name, string Path, long Size, HubConnectedClient Client, HubFileTransferOptions Options, Stopwatch Elapsed);
}
