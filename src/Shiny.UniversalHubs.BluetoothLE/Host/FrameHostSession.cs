using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Shiny.BluetoothLE.Hosting;
using Shiny.UniversalHubs.Protocol;
using Shiny.UniversalHubs;

namespace Shiny.UniversalHubs;

/// <summary>
/// The host side of the frame protocol (<see cref="FrameCodec"/>) for one hub: reassembles each link's frames, and runs
/// handshakes, calls, renames, resumes and disconnects through the hub's transport endpoint - BLE is a transport like any
/// other. The BLE host feeds it GATT writes; tests feed it from an in-memory radio.
/// </summary>
internal sealed class FrameHostSession
{
    // by link: the BLE central frames come from - a client that resumed is on a new link with the same connection id
    readonly ConcurrentDictionary<string, FrameHostLink> links = new(StringComparer.OrdinalIgnoreCase);
    readonly HubRuntime endpoint;
    readonly HubProtocolOptions options;
    readonly ILogger? logger;
    CancellationTokenSource lifetime = new();


    public FrameHostSession(HubRuntime endpoint, HubProtocolOptions options, ILogger? logger)
    {
        this.endpoint = endpoint;
        this.options = options;
        this.logger = logger;
    }


    public HubRuntime Endpoint => this.endpoint;

    internal CancellationToken Lifetime => this.lifetime.Token;

    /// <summary>
    /// Sends one frame to a link - set by whoever owns the radio
    /// </summary>
    public Func<FrameHostLink, byte[], CancellationToken, Task>? Notify { get; set; }

    /// <summary>
    /// Starts a paired device's session on a link - null when this host doesn't pair
    /// </summary>
    public Func<FrameHostLink, FramePipe>? OpenPipe { get; set; }

    /// <summary>
    /// Whether the hub takes handshakes over these frames - the hub's own state unless the transport says otherwise
    /// </summary>
    public Func<bool>? IsRunning { get; set; }

    /// <summary>
    /// The transport the session's clients are connected through
    /// </summary>
    public IHubTransport? Transport { get; init; }

    /// <summary>
    /// The app's acceptor, asked at each handshake and resume before the hub hears of the client - the link and the
    /// client's handshake properties (null on a resume). Null accepts everyone.
    /// </summary>
    public Func<FrameHostLink, IReadOnlyDictionary<string, string>?, CancellationToken, Task<HubAcceptResult>>? Accept { get; set; }

    /// <summary>
    /// How long a link has to send its handshake, and how many may be without one - none by default
    /// </summary>
    public TimeSpan HandshakeTimeout { get; init; }
    public int MaxPendingHandshakes { get; init; } = Int32.MaxValue;

    bool Running => this.IsRunning?.Invoke() ?? this.endpoint.IsRunning;

    public ushort FileTransferPsm { get; set; }
    public bool FileTransferSecure { get; set; }

    /// <summary>
    /// The BLE media channel listener - 0 when media channels are off or unavailable
    /// </summary>
    public ushort MediaChannelPsm { get; set; }
    public bool MediaChannelSecure { get; set; }
    public int MediaMaxPacketSize { get; set; }

    /// <summary>
    /// Links with a live connection or one still hand-shaking
    /// </summary>
    public IEnumerable<FrameHostLink> Links => this.links.Values;


    /// <summary>
    /// The client on a link right now - its connection id differs from the link once it has resumed on a new one
    /// </summary>
    public HubConnectedClient? FindClientOnLink(string linkId)
        => this.links.TryGetValue(linkId, out var link) && link.ConnectionId is { } id ? this.endpoint.FindClient(id) : null;


    /// <summary>
    /// Feeds a frame written by a link. Returns false when the frame is malformed (the GATT write should be failed).
    /// Complete messages are dispatched in the background.
    /// </summary>
    public bool OnFrame(string linkId, int mtu, object? native, ReadOnlySpan<byte> frame)
    {
        if (!this.links.TryGetValue(linkId, out var link))
        {
            var added = new FrameHostLink(this, linkId, this.CreateReassembler());
            link = this.links.GetOrAdd(linkId, added);
            if (ReferenceEquals(link, added))
                this.ExpectHandshake(link);
        }
        link.Mtu = mtu;
        if (native != null)
            link.Native = native;

        HubMessage? message;
        try
        {
            lock (link.Reassembler)
                message = link.Reassembler.Add(frame);
        }
        catch (HubProtocolException ex)
        {
            this.logger?.LogWarning(ex, "Bad frame from {Peer}", linkId);
            if (ex.MessageId is { } id && link.ConnectionId != null)
                _ = this.SendError(link, id, nameof(HubProtocolException), ex.Message);

            return false;
        }

        if (message?.Kind == FrameKind.Disconnect)
        {
            // handled inline, in the GATT write - the client unsubscribes right after, and that must find it already gone
            // rather than be taken for a dropped link
            this.OnPeerGone(link.LinkId, ProtocolSerializer.ReadDisconnect(message.Payload).ToDisconnect(HubDisconnectReason.ClientDisconnect));
        }
        else if (message != null && (message.Kind == FrameKind.Peer || link.Pipe != null))
        {
            // a paired device's link carries that and nothing else, from its first message
            if (message.Kind != FrameKind.Peer || link.ConnectionId != null || this.OpenPipe == null)
                return false;
            link.Pipe ??= this.OpenPipe(link);
            link.Pipe.Deliver(message.Payload);
        }
        else if (message?.Kind == FrameKind.Lane)
        {
            // in order, so not in the background - the hub only queues it
            if (link.ConnectionId is { } id && LaneFrame.TryDecode(message.Payload, out var lane))
                this.endpoint.LaneReceived(id, link.Channel, lane);
            else
                this.logger?.LogWarning("Dropping a lane message from {Peer}", linkId);
        }
        else if (message != null)
        {
            // calls run in the background, so a Cancel right behind its call could otherwise be looked at first and lost -
            // the call is known to the link from here, in arrival order
            CallSlot? slot = null;
            if (message.Kind is FrameKind.Invoke or FrameKind.StreamInvoke)
            {
                link.Expect(message.MessageId);
                // its place in line too: the background doesn't keep arrival order
                if (link.ConnectionId is { } id)
                    slot = this.endpoint.QueueCall(id, message.Kind == FrameKind.StreamInvoke ? HubMethodKind.Stream : HubMethodKind.Invoke, message.Name ?? String.Empty);
            }

            // what it is waiting for has come, and deciding on it isn't the link's own time
            if (message.Kind is FrameKind.Handshake or FrameKind.Resume or FrameKind.ResumeProof)
                link.HandshakeStarted();

            _ = Task.Run(() => this.Dispatch(link, message, slot));
        }

        return true;
    }


    /// <summary>
    /// A link that never hand-shakes is dropped, and so is the oldest of too many that haven't yet
    /// </summary>
    void ExpectHandshake(FrameHostLink link)
    {
        if (this.HandshakeTimeout > TimeSpan.Zero)
            _ = this.EnforceHandshake(link);

        if (this.links.Count > this.MaxPendingHandshakes)
        {
            var pending = this.links.Values.Where(x => x.IsPending).ToList();
            foreach (var oldest in pending.OrderBy(x => x.Opened).Take(pending.Count - this.MaxPendingHandshakes))
                _ = this.DropPending(oldest, $"More than {this.MaxPendingHandshakes} links haven't finished their handshake");
        }
    }


    async Task EnforceHandshake(FrameHostLink link)
    {
        await Task.Delay(this.HandshakeTimeout).ConfigureAwait(false);
        if (link.IsPending)
            await this.DropPending(link, $"No handshake within {this.HandshakeTimeout}").ConfigureAwait(false);
    }


    async Task DropPending(FrameHostLink link, string reason)
    {
        // a handshake that comes in right now finds its link gone, as with one that dropped
        if (!this.links.TryRemove(new KeyValuePair<string, FrameHostLink>(link.LinkId, link)))
            return;

        this.logger?.LogInformation("Dropping {Peer}: {Reason}", link.LinkId, reason);
        lock (link.Reassembler)
            link.Reassembler.Clear();
        await this.SayGoodbye(link, new HubDisconnect(HubDisconnectReason.ClientTimeout, reason)).ConfigureAwait(false);
    }


    // a central can't be dropped by the host, only told
    async Task SayGoodbye(FrameHostLink link, HubDisconnect disconnect)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await this.Send(link, FrameKind.Disconnect, link.NextHostMessageId(), null, ProtocolSerializer.Serialize(DisconnectInfo.From(disconnect)), cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.logger?.LogInformation(ex, "Could not deliver disconnect to {Peer}", link.LinkId);
        }
    }


    /// <summary>
    /// A link is gone - the client unsubscribed, disconnected or was removed. The hub holds a client whose link dropped
    /// (rather than one that left) when it can resume.
    /// </summary>
    public void OnPeerGone(string linkId, HubDisconnect disconnect)
    {
        if (!this.links.TryRemove(linkId, out var link))
            return;

        link.Pipe?.Lost();
        link.CancelCalls();
        link.ClientCalls.Close(new HubDisconnectedException("The client's link went before it answered"));
        if (link.ConnectionId is { } id)
            this.endpoint.Disconnected(id, link.Channel, disconnect);
    }


    /// <summary>
    /// Tells links that never finished their handshake to go, and stops answering the ones still under way. The hub's own
    /// clients are disconnected through the hub.
    /// </summary>
    public async Task DisconnectPending(HubDisconnect disconnect)
    {
        var pending = this.links.Values.Where(x => x.ConnectionId == null && x.Pipe == null).ToList();
        await Task.WhenAll(pending.Select(async link =>
        {
            await this.SayGoodbye(link, disconnect).ConfigureAwait(false);
            this.links.TryRemove(new KeyValuePair<string, FrameHostLink>(link.LinkId, link));
        })).ConfigureAwait(false);

        this.lifetime.Cancel();
        this.lifetime = new CancellationTokenSource();
    }


    /// <summary>
    /// Finds the connected client a media token was issued to
    /// </summary>
    public string? FindMediaToken(ReadOnlySpan<byte> token)
    {
        foreach (var link in this.links.Values)
        {
            if (link.ConnectionId is { } id && link.MediaToken is { } issued && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(issued), token))
                return id;
        }
        return null;
    }


    internal void Forget(FrameHostLink link)
    {
        this.links.TryRemove(new KeyValuePair<string, FrameHostLink>(link.LinkId, link));
        link.CancelCalls();
        link.ClientCalls.Close(new HubDisconnectedException("The client was disconnected before it answered"));
    }


    public bool AttachMediaChannel(string connectionId, IHubMediaChannel channel) => this.endpoint.AttachMediaChannel(connectionId, channel);


    async Task Dispatch(FrameHostLink link, HubMessage message, CallSlot? slot)
    {
        using var turn = slot;
        try
        {
            switch (message.Kind)
            {
                case FrameKind.Handshake:
                    await this.OnHandshake(link, message).ConfigureAwait(false);
                    break;

                case FrameKind.Resume:
                    await this.OnResume(link, message, null).ConfigureAwait(false);
                    break;

                case FrameKind.ResumeProof:
                    if (link.TakeChallenge() is { } challenged)
                        await this.OnResume(link, message with { Payload = challenged.Resume }, challenged.Challenge.Answer(message.Payload)).ConfigureAwait(false);
                    break;

                case FrameKind.Cancel:
                    link.Cancel(message.MessageId);
                    break;

                case FrameKind.Invoke:
                case FrameKind.StreamInvoke:
                    try
                    {
                        await this.OnInvoke(link, message, slot).ConfigureAwait(false);
                    }
                    finally
                    {
                        // a call refused before it started never tracked itself
                        link.Unexpect(message.MessageId);
                    }
                    break;

                case FrameKind.Rename:
                    await this.OnRename(link, message).ConfigureAwait(false);
                    break;

                case FrameKind.ClientCallResult:
                    link.ClientCalls.Complete(FrameHostLink.ClientCallId(message.MessageId), message.Payload);
                    break;

                case FrameKind.ClientCallError:
                    link.ClientCalls.Fail(FrameHostLink.ClientCallId(message.MessageId), ReadClientError(message));
                    break;

                // answered straight away, with no hub code - the round trip is the link's latency
                case FrameKind.Ping:
                    await this.Send(link, FrameKind.Pong, message.MessageId, null, DeviceClock.Now(), this.lifetime.Token).ConfigureAwait(false);
                    break;

                default:
                    await this.SendError(link, message.MessageId, nameof(HubProtocolException), $"Unexpected message kind {message.Kind}").ConfigureAwait(false);
                    break;
            }
        }
        catch (Exception ex)
        {
            this.logger?.LogError(ex, "Unhandled error dispatching {Kind} {Id} from {Peer}", message.Kind, message.MessageId, link.LinkId);
        }
        finally
        {
            if (message.Kind is FrameKind.Handshake or FrameKind.Resume or FrameKind.ResumeProof)
                link.HandshakeEnded();
        }
    }


    static Exception ReadClientError(HubMessage message)
    {
        try
        {
            var error = ProtocolSerializer.ReadError(message.Payload);
            return new HubRemoteException(error.ErrorType, error.Message);
        }
        catch (Exception ex)
        {
            return new HubProtocolException($"Unreadable client call error: {ex.Message}");
        }
    }


    async Task OnHandshake(FrameHostLink link, HubMessage message)
    {
        var info = ProtocolSerializer.ReadHandshake(message.Payload);
        string? rejection = null;

        if (!this.Running)
            rejection = "Hub is not running";
        else if (info.ProtocolVersion != FrameCodec.ProtocolVersion)
            rejection = $"Unsupported protocol version {info.ProtocolVersion}";
        else if (link.ConnectionId == null)
        {
            var accepted = await this.AskAcceptor(link, info.Properties ?? new()).ConfigureAwait(false);

            // the link is the connection id - a client that resumes later keeps it on its new link
            rejection = !accepted.IsAccepted ? accepted.Reason : await this.endpoint.Connect(link.LinkId, info with { HostProperties = accepted.HostProperties }, link.Channel, client =>
            {
                client.Mtu = link.Mtu;
            }).ConfigureAwait(false);

            if (rejection == null)
            {
                link.ConnectionId = link.LinkId;

                // the link went (unsubscribed, dropped, swept) while the hub ran OnConnectedAsync - it was gone before it
                // had a connection to end, so the hub lets the client go here, or the central's id stays taken
                if (!this.IsCurrent(link))
                {
                    this.logger?.LogInformation("{Peer} went during its handshake", link.LinkId);
                    this.endpoint.Disconnected(link.LinkId, link.Channel, new HubDisconnect(HubDisconnectReason.ClientTimeout, "The link went during the handshake"));
                    return;
                }

                // only a client that can come back is held
                if (info.Resumable)
                    link.ResumeToken = this.endpoint.EnableResume(link.LinkId);
            }
        }

        var ack = this.CreateAck(link, rejection);
        await this.Send(link, FrameKind.HandshakeAck, message.MessageId, null, ProtocolSerializer.Serialize(ack), this.lifetime.Token).ConfigureAwait(false);

        if (rejection != null)
        {
            this.logger?.LogInformation("Rejected client {Peer}: {Reason}", link.LinkId, rejection);
            this.links.TryRemove(new KeyValuePair<string, FrameHostLink>(link.LinkId, link));
        }
    }


    async Task<HubAcceptResult> AskAcceptor(FrameHostLink link, IReadOnlyDictionary<string, string>? properties)
    {
        if (this.Accept == null)
            return HubAcceptResult.Accepted;

        try
        {
            return await this.Accept(link, properties, this.lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.logger?.LogWarning(ex, "Could not decide {Peer}", link.LinkId);
            return HubAcceptResult.Reject("Not accepted");
        }
    }


    /// <summary>
    /// Whether the link is still the one frames from its central go to - OnPeerGone takes it out first, then looks at its
    /// connection id, so a handshake that sets the id and then finds the link here is never missed by both
    /// </summary>
    bool IsCurrent(FrameHostLink link)
    {
        Interlocked.MemoryBarrier();
        return this.links.TryGetValue(link.LinkId, out var current) && ReferenceEquals(current, link);
    }


    HandshakeAck CreateAck(FrameHostLink link, string? rejection)
    {
        var media = rejection == null && this.MediaChannelPsm > 0;
        if (media)
            link.MediaToken ??= NewToken();

        var window = this.endpoint.ResumeWindow;
        var resume = rejection == null && link.ResumeToken != null && window > TimeSpan.Zero;
        link.CompressFrom = rejection == null && link.ConnectionId is { } connection ? this.endpoint.GetCompression(connection) : null;
        link.Reassembler.TakesCompressed = link.CompressFrom != null;
        return new HandshakeAck(
            rejection == null,
            rejection,
            this.endpoint.HostName,
            this.FileTransferPsm,
            this.FileTransferSecure,
            media ? this.MediaChannelPsm : (ushort)0,
            media && this.MediaChannelSecure,
            media ? link.MediaToken : null,
            media ? this.MediaMaxPacketSize : 0,
            resume ? link.ResumeToken : null,
            resume ? (int)Math.Ceiling(window.TotalSeconds) : 0
        )
        {
            Serializer = rejection == null && link.ConnectionId is { } id ? this.endpoint.GetSerializer(id) : null,
            CompressFrom = link.CompressFrom,
            Ping = rejection == null,
            Lanes = rejection == null
        };
    }


    /// <summary>
    /// A client back on a new link with its resume token. Accepted, the held connection moves onto this link - same
    /// connection id, groups and Items - the ack goes out, then the pushes it missed.
    /// </summary>
    async Task OnResume(FrameHostLink link, HubMessage message, HubResumeProof? proof)
    {
        ResumeInfo? info = null;
        try
        {
            info = ProtocolSerializer.ReadResume(message.Payload);
        }
        catch (Exception ex)
        {
            this.logger?.LogDebug(ex, "Malformed resume from {Peer}", link.LinkId);
        }

        string? rejection;
        if (info == null)
            rejection = "Malformed resume";
        else if (!this.Running)
            rejection = "Hub is not running";
        else if (info.ProtocolVersion != FrameCodec.ProtocolVersion)
            rejection = $"Unsupported protocol version {info.ProtocolVersion}";
        else if (link.ConnectionId != null)
            rejection = "Already connected";
        else if (proof == null && this.endpoint.ChallengeResume(info.Token) is { } challenge)
        {
            link.Challenge(message.Payload, challenge);
            await this.Send(link, FrameKind.ResumeChallenge, message.MessageId, null, challenge.Nonce, this.lifetime.Token).ConfigureAwait(false);
            return;
        }
        else if (await this.AskAcceptor(link, null).ConfigureAwait(false) is { IsAccepted: false } refused)
            // asked again on a resume, so a client refused since can't come back
            rejection = refused.Reason;
        else
        {
            rejection = await this.endpoint.Resume(
                new HubResumeRequest(info.Token) { Proof = proof, AccessToken = info.AccessToken },
                // only a connection made over these frames resumes over them
                "",
                channel => channel is FrameHostLink.LinkChannel own && ReferenceEquals(own.Session, this),
                link.Channel,
                connectionId =>
                {
                    // the new link takes over: frames from this central now belong to the held connection, and whatever
                    // the old link still had under way is over
                    foreach (var old in this.links.Values.Where(x => x != link && x.ConnectionId == connectionId).ToList())
                    {
                        this.links.TryRemove(new KeyValuePair<string, FrameHostLink>(old.LinkId, old));
                        old.CancelCalls();
                    }
                    link.ConnectionId = connectionId;
                    link.ResumeToken = info.Token;

                    // gone already - there is nobody to tell; the connection is let go below
                    if (!this.IsCurrent(link))
                        return Task.CompletedTask;

                    return this.SendLocked(link, FrameKind.HandshakeAck, message.MessageId, null, ProtocolSerializer.Serialize(this.CreateAck(link, null)), this.lifetime.Token);
                },
                this.lifetime.Token
            ).ConfigureAwait(false);

            if (rejection == null)
            {
                // the link went while the connection moved onto it: the hub holds it again (or lets it go) like any
                // dropped link
                if (!this.IsCurrent(link))
                {
                    this.logger?.LogInformation("{Peer} went while resuming", link.LinkId);
                    this.endpoint.Disconnected(link.ConnectionId!, link.Channel, new HubDisconnect(HubDisconnectReason.ClientTimeout, "The link went while resuming"));
                }
                return;
            }
        }

        this.logger?.LogInformation("Could not resume {Peer}: {Reason}", link.LinkId, rejection);
        await this.Send(link, FrameKind.HandshakeAck, message.MessageId, null, ProtocolSerializer.Serialize(new HandshakeAck(false, rejection, this.endpoint.HostName, 0, false)), this.lifetime.Token).ConfigureAwait(false);
        this.links.TryRemove(new KeyValuePair<string, FrameHostLink>(link.LinkId, link));
    }


    async Task OnRename(FrameHostLink link, HubMessage message)
    {
        if (link.ConnectionId is not { } id)
        {
            await this.SendError(link, message.MessageId, nameof(HubProtocolException), "Handshake required").ConfigureAwait(false);
            return;
        }

        string? rejection;
        try
        {
            rejection = await this.endpoint.Rename(id, ProtocolSerializer.ReadRename(message.Payload).Name, this.lifetime.Token).ConfigureAwait(false);
        }
        catch (HubProtocolException ex)
        {
            await this.SendError(link, message.MessageId, nameof(HubProtocolException), ex.Message).ConfigureAwait(false);
            return;
        }

        if (rejection == null)
            await this.Send(link, FrameKind.Completion, message.MessageId, null, ReadOnlyMemory<byte>.Empty, this.lifetime.Token).ConfigureAwait(false);
        else
            await this.SendError(link, message.MessageId, HubRemoteException.RenameRefused, rejection).ConfigureAwait(false);
    }


    async Task OnInvoke(FrameHostLink link, HubMessage message, CallSlot? slot)
    {
        if (link.ConnectionId is not { } connectionId)
        {
            await this.SendError(link, message.MessageId, nameof(HubProtocolException), "Handshake required").ConfigureAwait(false);
            return;
        }

        var method = message.Name ?? "";
        var kind = this.endpoint.GetMethodKind(method);
        var expected = message.Kind == FrameKind.StreamInvoke ? HubMethodKind.Stream : HubMethodKind.Invoke;
        if (kind != expected)
        {
            var error = kind == HubMethodKind.NotFound
                ? $"{this.endpoint.Name} has no method '{method}'"
                : $"'{method}' is {(kind == HubMethodKind.Stream ? "a stream" : "not a stream")}";
            await this.SendError(link, message.MessageId, "HubMethodNotFound", error).ConfigureAwait(false);
            return;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(this.lifetime.Token);
        link.Track(message.MessageId, cts);
        HubInvocationResult? result = null;
        HubStreamInvocation? stream = null;
        try
        {
            if (kind == HubMethodKind.Invoke)
            {
                result = await this.endpoint.Invoke(connectionId, method, message.Payload, slot, cts.Token).ConfigureAwait(false);
                await this.Send(link, FrameKind.Completion, message.MessageId, null, result.Result ?? ReadOnlyMemory<byte>.Empty, cts.Token).ConfigureAwait(false);
            }
            else
            {
                stream = this.endpoint.StartStream(connectionId, method, message.Payload, slot, cts.Token);
                await foreach (var item in stream.Items.WithCancellation(cts.Token).ConfigureAwait(false))
                    await this.Send(link, FrameKind.StreamItem, message.MessageId, null, item, cts.Token).ConfigureAwait(false);

                await this.Send(link, FrameKind.StreamEnd, message.MessageId, null, ReadOnlyMemory<byte>.Empty, cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // the client cancelled, left, or the host is stopping - nobody is waiting for a reply
        }
        catch (Exception ex)
        {
            this.logger?.LogWarning(ex, "{Hub}.{Method} failed", this.endpoint.Name, method);
            await this.SendError(link, message.MessageId, HubRemoteException.TypeOf(ex), ex.Message).ConfigureAwait(false);
        }
        finally
        {
            link.Untrack(message.MessageId);
        }

        // deferred so the caller still gets this method's reply - a stream's StreamEnd or error, however it ended
        if (result is { AbortRequested: true })
            await this.endpoint.Disconnect(connectionId, new HubDisconnect(HubDisconnectReason.ServerDisconnect, result.AbortReason)).ConfigureAwait(false);
        else if (stream is { AbortRequested: true })
            await this.endpoint.Disconnect(connectionId, new HubDisconnect(HubDisconnectReason.ServerDisconnect, stream.AbortReason)).ConfigureAwait(false);
    }


    async Task SendError(FrameHostLink link, ushort messageId, string type, string error)
    {
        try
        {
            var payload = ProtocolSerializer.Serialize(new RemoteError(type, error));
            await this.Send(link, FrameKind.Error, messageId, null, payload, this.lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.logger?.LogWarning(ex, "Failed to send error to {Peer}", link.LinkId);
        }
    }


    internal async Task Send(FrameHostLink link, FrameKind kind, ushort messageId, string? name, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        // whole messages go out under the lock so frames for one link never interleave
        await link.SendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await this.SendLocked(link, kind, messageId, name, payload, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            link.SendLock.Release();
        }
    }


    // under the link's send lock
    async Task SendLocked(FrameHostLink link, FrameKind kind, ushort messageId, string? name, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        var notify = this.Notify ?? throw new HubException("Hub host is not running");
        var packed = FrameCodec.Pack(kind, payload, link.CompressFrom);
        var frames = FrameCodec.Encode(packed.Kind, messageId, name, packed.Payload.Span, FrameCodec.GetFrameSize(link.Mtu));
        foreach (var frame in frames)
            await notify(link, frame, cancellationToken).ConfigureAwait(false);
    }


    MessageReassembler CreateReassembler() => new(this.OpenPipe == null ? this.options.MaxPayloadSize : Math.Max(this.options.MaxPayloadSize, FramePipe.MinPayloadSize), this.options.ReassemblyTimeout, this.options.MaxPartialMessages);

    static string NewToken() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
}


/// <summary>
/// One link (a BLE central) sending frames to a hub
/// </summary>
internal sealed class FrameHostLink
{
    // under their own lock: a call is expected from the moment its message is complete, tracked once it runs, and a
    // Cancel finds it in either state
    readonly Dictionary<ushort, CancellationTokenSource> inFlight = new();
    readonly Dictionary<ushort, bool> expected = new();
    int nextHostId;


    public FrameHostLink(FrameHostSession session, string linkId, MessageReassembler reassembler)
    {
        this.LinkId = linkId;
        this.Reassembler = reassembler;
        this.Channel = new LinkChannel(session, this);
    }


    public string LinkId { get; }

    /// <summary>
    /// Writes to the hub, but isn't in it and isn't being let in - a paired device's session watches its own time
    /// </summary>
    public bool IsPending => this.ConnectionId == null && this.Pipe == null && Volatile.Read(ref this.handshakes) == 0;
    public long Opened { get; } = System.Diagnostics.Stopwatch.GetTimestamp();

    int handshakes;
    public void HandshakeStarted() => Interlocked.Increment(ref this.handshakes);
    public void HandshakeEnded() => Interlocked.Decrement(ref this.handshakes);

    /// <summary>
    /// The hub connection on this link, once its handshake (or resume) was accepted
    /// </summary>
    public string? ConnectionId { get; set; }

    /// <summary>
    /// For a test that addresses its clients by connection id - the link until the client resumes elsewhere
    /// </summary>
    public string Id => this.ConnectionId ?? this.LinkId;

    public object? Native { get; set; }

    /// <summary>
    /// The peer link of a paired device on this one - the hub sees that session, not this link
    /// </summary>
    public FramePipe? Pipe { get; set; }
    public int Mtu { get; set; } = 23;
    public MessageReassembler Reassembler { get; }
    public SemaphoreSlim SendLock { get; } = new(1, 1);
    /// <summary>
    /// What the two sides agreed to compress from - null when they don't
    /// </summary>
    public int? CompressFrom { get; set; }

    public string? ResumeToken { get; set; }

    (ReadOnlyMemory<byte> Resume, HubResumeChallenge Challenge)? challenged;

    /// <summary>
    /// A resume on this link waits for the client's signature
    /// </summary>
    public void Challenge(ReadOnlyMemory<byte> resume, HubResumeChallenge challenge)
    {
        lock (this.Reassembler)
            this.challenged = (resume, challenge);
    }

    /// <summary>
    /// The resume that waited - once: a challenge is good for one answer
    /// </summary>
    public (ReadOnlyMemory<byte> Resume, HubResumeChallenge Challenge)? TakeChallenge()
    {
        lock (this.Reassembler)
        {
            var waiting = this.challenged;
            this.challenged = null;
            return waiting;
        }
    }

    /// <summary>
    /// Issued in the handshake ack when the host serves BLE media channels - the client's first frame on that channel
    /// </summary>
    public string? MediaToken { get; set; }

    /// <summary>
    /// How the hub reaches the client on this link
    /// </summary>
    public IHubPeerChannel Channel { get; }

    /// <summary>
    /// The host's calls to the client on this link, waiting for its answers
    /// </summary>
    public PendingClientCalls ClientCalls { get; } = new();

    /// <summary>
    /// Client call ids travel with the high bit set, like every host allocated id
    /// </summary>
    public static ushort ClientCallFrameId(uint id) => (ushort)(0x8000 | (id & 0x7FFF));
    public static uint ClientCallId(ushort frameId) => (uint)(frameId & 0x7FFF);


    /// <summary>
    /// Host allocated ids have the high bit set so they never collide with client ids
    /// </summary>
    public ushort NextHostMessageId() => (ushort)(0x8000 | (Interlocked.Increment(ref this.nextHostId) & 0x7FFF));

    /// <summary>
    /// Calls on this link that arrived and haven't finished - running, or on their way to
    /// </summary>
    public int InFlightCount
    {
        get
        {
            lock (this.inFlight)
                return this.inFlight.Count + this.expected.Count;
        }
    }


    /// <summary>
    /// A call arrived and is on its way to run - a Cancel for it before it runs cancels it as it starts
    /// </summary>
    public void Expect(ushort id)
    {
        lock (this.inFlight)
            this.expected[id] = false;
    }


    public void Unexpect(ushort id)
    {
        lock (this.inFlight)
            this.expected.Remove(id);
    }


    public void Track(ushort id, CancellationTokenSource cts)
    {
        bool cancelled;
        lock (this.inFlight)
        {
            cancelled = this.expected.Remove(id, out var c) && c;
            if (!cancelled)
                this.inFlight[id] = cts;
        }

        if (cancelled)
            CancelQuietly(cts);
    }


    public void Untrack(ushort id)
    {
        lock (this.inFlight)
            this.inFlight.Remove(id);
    }


    public void Cancel(ushort id)
    {
        CancellationTokenSource? cts;
        lock (this.inFlight)
        {
            if (!this.inFlight.Remove(id, out cts) && this.expected.ContainsKey(id))
                this.expected[id] = true;
        }

        if (cts != null)
            CancelQuietly(cts);
    }


    public void CancelCalls()
    {
        List<CancellationTokenSource> running;
        lock (this.inFlight)
        {
            running = this.inFlight.Values.ToList();
            this.inFlight.Clear();

            // calls still on their way never get to run
            foreach (var id in this.expected.Keys.ToList())
                this.expected[id] = true;
        }

        foreach (var cts in running)
            CancelQuietly(cts);
    }


    static void CancelQuietly(CancellationTokenSource cts)
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }


    internal sealed class LinkChannel(FrameHostSession session, FrameHostLink link) : IHubPeerChannel
    {
        public FrameHostSession Session => session;
        public IHubTransport? Transport => session.Transport;
        // a link the radio couldn't name is no device, not an error that every hub asking about devices would hit
        public object? GetFeature(Type type) => type == typeof(HubDevice)
            ? String.IsNullOrWhiteSpace(link.LinkId) ? null : HubDevice.FromRadio(BleHostTransport.DeviceKind, link.LinkId)
            : link.Native is { } native && type.IsInstanceOfType(native) ? native : null;

        public Task Push(string eventName, byte[] arguments, CancellationToken cancellationToken)
            => session.Send(link, FrameKind.Push, link.NextHostMessageId(), eventName, arguments, cancellationToken);

        public HubLaneSettings? Lanes => LaneFrame.Settings;

        public ValueTask SendLane(HubLaneMessage message)
            => new(session.Send(link, FrameKind.Lane, link.NextHostMessageId(), null, LaneFrame.Encode(message), session.Lifetime));

        public async Task Disconnect(HubDisconnect disconnect, CancellationToken cancellationToken)
        {
            try
            {
                await session.Send(link, FrameKind.Disconnect, link.NextHostMessageId(), null, ProtocolSerializer.Serialize(DisconnectInfo.From(disconnect)), cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                // the hub has let the client go - a handshake on this link starts afresh
                session.Forget(link);
            }
        }

        public async Task<Task<ReadOnlyMemory<byte>>> Call(string name, byte[] arguments, CancellationToken cancellationToken)
        {
            var (id, answer) = link.ClientCalls.Start(
                id => _ = this.SendCancel(id),
                cancellationToken,
                0x7FFF
            );
            try
            {
                await session.Send(link, FrameKind.ClientCall, ClientCallFrameId(id), name, arguments, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                link.ClientCalls.Abandon(id);
                throw;
            }
            catch (Exception ex)
            {
                link.ClientCalls.Abandon(id);
                throw new HubDisconnectedException($"Could not send {name} to the client: {ex.Message}");
            }
            return answer;
        }

        async Task SendCancel(uint id)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await session.Send(link, FrameKind.ClientCallCancel, ClientCallFrameId(id), null, ReadOnlyMemory<byte>.Empty, cts.Token).ConfigureAwait(false);
            }
            catch
            {
                // the link is gone - the client cancels its calls itself
            }
        }

        public Task HostRenamed(string? hostName, CancellationToken cancellationToken)
            => session.Send(link, FrameKind.HostRenamed, link.NextHostMessageId(), null, ProtocolSerializer.Serialize(new RenameInfo(hostName)), cancellationToken);
    }
}
