using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs;

/// <summary>
/// Sending: broadcasts, and what goes to one node - sealed for it, and retried until it is acked or answered, a retry flooding
/// where the first try followed the route
/// </summary>
internal sealed partial class MeshRuntime
{
    // a node whose key keeps changing isn't worth more
    const int MaxReseals = 3;

    /// <summary>
    /// Something for one node, waiting for its ack or answer
    /// </summary>
    sealed class PendingSend(MeshEnvelope envelope, bool expectsReply, DateTimeOffset deadline, DateTimeOffset nextAttempt)
    {
        public MeshEnvelope Envelope { get; set; } = envelope;
        public string Destination => this.Envelope.Destination!;
        public bool ExpectsReply { get; } = expectsReply;
        public DateTimeOffset Deadline { get; set; } = deadline;
        public DateTimeOffset NextAttempt { get; set; } = nextAttempt;
        public int Attempt { get; set; }

        /// <summary>
        /// The node has it, and is working on the answer
        /// </summary>
        public bool IsAcked { get; set; }

        /// <summary>
        /// A call with files or media waits for as long as those move
        /// </summary>
        public MeshChannel? Channel { get; init; }

        // sealed with a key the node may turn out not to have any more
        public byte[]? SealedWith { get; set; }
        public Func<byte[], MeshEnvelope>? SealAgain { get; init; }
        public int Reseals { get; set; }

        public TaskCompletionSource<byte[]?> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    readonly HubProtocolOptions protocol;
    readonly MeshSealKeys sealKeys;
    readonly MeshPeerKeys peerKeys = new();
    readonly Dictionary<string, Task<byte[]>> keyRequests = new();
    readonly ConcurrentDictionary<Guid, PendingSend> pending = new();
    readonly ConcurrentDictionary<string, long> directSequences = new();
    // by line: "" for all but the methods with settings of their own
    readonly ConcurrentDictionary<string, long> broadcastSequences = new();


    byte DefaultTtl => (byte)this.options.DefaultTtl;


    MeshEnvelope NewEnvelope(MeshKind kind, string? destination, Guid? correlation, long sequence, byte[] payload, byte ttl, string? method = null, MeshFlags flags = MeshFlags.None)
        => this.Sign(this.Blank(kind, destination, correlation, sequence, ttl, method, flags) with { Payload = payload });


    MeshEnvelope Blank(MeshKind kind, string? destination, Guid? correlation, long sequence, byte ttl, string? method = null, MeshFlags flags = MeshFlags.None) => new(
        Guid.NewGuid(),
        kind,
        flags,
        this.me.NodeId,
        this.me.PublicKey,
        this.epoch,
        sequence,
        destination,
        method,
        correlation,
        DateTimeOffset.FromUnixTimeMilliseconds(this.Now.ToUnixTimeMilliseconds()),
        [],
        [],
        ttl,
        0,
        0
    );


    MeshEnvelope Sign(MeshEnvelope e) => e with { Signature = this.me.Sign(MeshProtocol.SignedBytes(e)) };


    void ValidateTarget(string nodeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        if (nodeId.Length != 32 || !nodeId.All(Char.IsAsciiHexDigitLower))
            throw new ArgumentException($"'{nodeId}' isn't a node id", nameof(nodeId));
        if (this.identity?.NodeId == nodeId)
            throw new ArgumentException("That is this node", nameof(nodeId));
    }


    void CheckSize(byte[] payload)
    {
        // the envelope around it needs some room as well
        var max = this.protocol.MaxPayloadSize - 1024;
        if (payload.Length > max)
            throw new HubException($"The message is {payload.Length} bytes, and {max} is the most the mesh carries - send large content as a HubFile");
    }


    /// <summary>
    /// Sends one of this node's own envelopes: noted as seen, so it is never relayed back
    /// </summary>
    void SendOwn(MeshEnvelope envelope)
    {
        this.seen.Add(Key(envelope), this.Now);
        this.Transmit(envelope, null);
    }


    // ---------------------------------------------------------------- to everyone

    public MeshAll<T> All<T>() where T : class
    {
        this.CheckContract<T>();
        return new MeshAll<T>(this);
    }


    public T Node<T>(string nodeId) where T : class
    {
        this.CheckContract<T>();
        this.ValidateTarget(nodeId);
        return MeshProxies.Create<T>(new MeshTarget(this, nodeId));
    }


    void CheckContract<T>()
    {
        if (typeof(T) != this.dispatcher.ContractType)
            throw new InvalidOperationException($"This mesh's contract is {this.dispatcher.ContractType.Name}, not {typeof(T).Name}");
    }


    internal Task Broadcast(string method, HubArgumentWriter arguments, int maxHops, bool catchUp, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        this.EnsureRunning();
        var payload = arguments.ToArray(this.Serializer);
        this.CheckSize(payload);

        // what some nodes never see would look like a gap in the common count, and hold the author's other messages up
        var isOwn = maxHops > 0 || !catchUp;
        var flags = (catchUp ? MeshFlags.None : MeshFlags.Transient) | (isOwn ? MeshFlags.OwnLine : MeshFlags.None);
        var sequence = this.broadcastSequences.AddOrUpdate(isOwn ? method : "", 1, static (_, x) => x + 1);
        var ttl = maxHops > 0 ? (byte)Math.Min(maxHops, 255) : this.DefaultTtl;
        var envelope = this.NewEnvelope(MeshKind.Broadcast, null, null, sequence, payload, ttl, method, flags);
        if (catchUp)
            this.store.Add(envelope, this.Now);
        this.SendOwn(envelope);
        return Task.CompletedTask;
    }


    // ---------------------------------------------------------------- to one node

    long NextDirect(string nodeId) => this.directSequences.AddOrUpdate(nodeId, 1, static (_, x) => x + 1);


    internal async Task SendDirect(string nodeId, string method, HubArgumentWriter arguments, CancellationToken cancellationToken)
    {
        this.EnsureRunning();
        this.ValidateTarget(nodeId);
        var text = MeshRequest.Call(method, arguments.ToArray(this.Serializer));
        this.CheckSize(text);
        // its place is taken before anything is waited for
        var blank = this.Blank(MeshKind.Direct, nodeId, null, this.NextDirect(nodeId), this.DefaultTtl);
        await this.SendSealed(blank, text, null, false, null, cancellationToken).ConfigureAwait(false);
    }


    /// <summary>
    /// Seals <paramref name="text"/> into <paramref name="blank"/> for its node, asking for the node's key first when it isn't
    /// known, and waits for the ack or the answer
    /// </summary>
    async Task<byte[]?> SendSealed(MeshEnvelope blank, byte[] text, byte[]? key, bool expectsReply, MeshChannel? channel, CancellationToken cancellationToken)
    {
        MeshEnvelope Seal(byte[] with)
        {
            try
            {
                return this.Sign(blank with { Payload = MeshSeal.Seal(with, text, MeshProtocol.SealContext(blank)) });
            }
            catch (CryptographicException ex)
            {
                throw new HubProtocolException($"{blank.Destination} gave an unusable key: {ex.Message}");
            }
        }

        key ??= await this.KeyOf(blank.Destination!, cancellationToken).ConfigureAwait(false);
        var now = this.Now;
        var send = new PendingSend(Seal(key), expectsReply, now + this.options.DeliveryTimeout, now + this.options.RetryInterval)
        {
            Channel = channel,
            SealedWith = key,
            SealAgain = Seal
        };
        return await this.SendReliable(send, cancellationToken).ConfigureAwait(false);
    }


    Task<byte[]?> SendReliable(MeshEnvelope envelope, bool expectsReply, CancellationToken cancellationToken)
    {
        var now = this.Now;
        return this.SendReliable(new PendingSend(envelope, expectsReply, now + this.options.DeliveryTimeout, now + this.options.RetryInterval), cancellationToken);
    }


    /// <summary>
    /// Sends and waits for the ack (or the answer) - retried until the deadline
    /// </summary>
    async Task<byte[]?> SendReliable(PendingSend send, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var id = send.Envelope.Id;
        this.pending[id] = send;
        // stopped while it was being made
        if (!this.IsRunning)
        {
            this.pending.TryRemove(id, out _);
            throw new MeshDeliveryException(send.Destination, "The mesh stopped");
        }

        await using var registration = cancellationToken.Register(() =>
        {
            if (this.pending.TryRemove(id, out var p))
                p.Done.TrySetCanceled(cancellationToken);
        }).ConfigureAwait(false);

        this.SendOwn(send.Envelope);
        return await send.Done.Task.ConfigureAwait(false);
    }


    void Retry(DateTimeOffset now)
    {
        foreach (var send in this.pending.Values)
        {
            // what the call carries is still on its way
            if (send.Channel?.Lanes.Quiet is { } quiet)
                send.Deadline = Later(send.Deadline, now + this.options.DeliveryTimeout - quiet);

            if (now >= send.Deadline)
            {
                if (this.pending.TryRemove(send.Envelope.Id, out _))
                {
                    var what = send.ExpectsReply && send.IsAcked ? "didn't answer" : "wasn't reached";
                    send.Done.TrySetException(new MeshDeliveryException(send.Destination, $"{send.Destination} {what} within {this.options.DeliveryTimeout.TotalSeconds:0.#}s"));
                }
            }
            else if (now >= send.NextAttempt && !send.IsAcked)
            {
                this.TryAgain(send, now);
            }
        }
    }


    static DateTimeOffset Later(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;


    // floods: the route the first try took may be gone
    void TryAgain(PendingSend send, DateTimeOffset now)
    {
        send.Attempt = Math.Min(send.Attempt + 1, MeshProtocol.MaxAttempts);
        send.NextAttempt = now + this.options.RetryInterval * Math.Pow(2, Math.Min(send.Attempt, 3));
        this.SendOwn(send.Envelope with { Attempt = (byte)send.Attempt });
    }


    void FailPending()
    {
        foreach (var id in this.pending.Keys.ToList())
        {
            if (this.pending.TryRemove(id, out var send))
                send.Done.TrySetException(new MeshDeliveryException(send.Destination, "The mesh stopped"));
        }
    }


    /// <summary>
    /// What waits for <paramref name="envelope"/>, which has to come from the node that was asked
    /// </summary>
    PendingSend? Waiting(MeshEnvelope envelope)
        => envelope.Correlation is { } id && this.pending.TryGetValue(id, out var send) && send.Destination == envelope.Origin ? send : null;


    void Acked(MeshEnvelope envelope)
    {
        if (this.Waiting(envelope) is not { } send)
            return;

        send.IsAcked = true;
        if (!send.ExpectsReply && this.pending.TryRemove(send.Envelope.Id, out _))
            send.Done.TrySetResult(null);
    }


    void Answered(MeshEnvelope envelope, MeshKind asked, byte[] payload)
    {
        if (this.Waiting(envelope) is { ExpectsReply: true } send && send.Envelope.Kind == asked && this.pending.TryRemove(send.Envelope.Id, out _))
            send.Done.TrySetResult(payload);
    }


    // every copy is acked - the ack of an earlier one may be what got lost
    void SendAck(MeshEnvelope envelope)
        => this.SendOwn(this.NewEnvelope(MeshKind.Ack, envelope.Origin, envelope.Id, 0, [], this.DefaultTtl));


    // ---------------------------------------------------------------- the keys messages are sealed with

    /// <summary>
    /// The key to seal with for a node, asked for over the mesh unless it is known. Several messages at once ask once.
    /// </summary>
    async Task<byte[]> KeyOf(string nodeId, CancellationToken cancellationToken)
    {
        Task<byte[]> asking;
        lock (this.keyRequests)
        {
            if (this.peerKeys.Find(nodeId, this.Now) is { } known)
                return known;
            if (!this.keyRequests.TryGetValue(nodeId, out asking!))
                this.keyRequests[nodeId] = asking = this.AskForKey(nodeId);
        }
        return await asking.WaitAsync(cancellationToken).ConfigureAwait(false);
    }


    async Task<byte[]> AskForKey(string nodeId)
    {
        // the caller notes the request first
        await Task.Yield();
        try
        {
            var reply = await this.SendReliable(this.NewEnvelope(MeshKind.KeyRequest, nodeId, null, 0, [], this.DefaultTtl), true, CancellationToken.None).ConfigureAwait(false);
            if (reply is not { Length: 4 + NoiseHandshake.KeySize })
                throw new HubProtocolException($"{nodeId} gave no key to encrypt with");

            var lifetime = TimeSpan.FromSeconds(System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(reply));
            var key = reply[4..];
            this.LearnKey(nodeId, key, lifetime);
            return key;
        }
        finally
        {
            lock (this.keyRequests)
                this.keyRequests.Remove(nodeId);
        }
    }


    // no longer than this node keeps its own, whatever the other says
    void LearnKey(string nodeId, byte[] key, TimeSpan lifetime)
        => this.peerKeys.Learn(nodeId, key, lifetime < this.options.EncryptionKeyLifetime ? lifetime : this.options.EncryptionKeyLifetime, this.Now);


    // the signature on the envelope is what makes it this node's key: a relay can't put in its own
    void GiveKey(MeshEnvelope request)
    {
        var (key, lifetime) = this.sealKeys.Current(this.Now);
        this.SendOwn(this.NewEnvelope(MeshKind.KeyReply, request.Origin, request.Id, 0, [.. MeshSeal.Seconds(lifetime), .. key], this.DefaultTtl));
    }


    async Task SealAgain(PendingSend send)
    {
        if (send.SealAgain is not { } seal || send.SealedWith is not { } old || send.Reseals >= MaxReseals)
            return;

        send.Reseals++;
        // another copy's "unknown" isn't about the next key
        send.SealedWith = null;
        this.peerKeys.Forget(send.Destination, old);
        try
        {
            var key = await this.KeyOf(send.Destination, this.Stopping).ConfigureAwait(false);
            send.Envelope = seal(key);
            send.SealedWith = key;
            this.TryAgain(send, this.Now);
        }
        catch (Exception ex)
        {
            this.logger?.LogDebug(ex, "No new key from {Node}", send.Destination);
            if (this.pending.TryRemove(send.Envelope.Id, out _))
                send.Done.TrySetException(ex is HubException ? ex : new MeshDeliveryException(send.Destination, $"{send.Destination} wasn't reached"));
        }
    }


    /// <summary>
    /// Opens what was sealed for this node - null when it can't be, and its author has been told if that helps
    /// </summary>
    byte[]? Open(MeshEnvelope envelope, DateTimeOffset now)
    {
        try
        {
            var text = this.sealKeys.Open(envelope.Payload, MeshProtocol.SealContext(envelope), now);
            if (text == null)
                this.SendOwn(this.NewEnvelope(MeshKind.KeyUnknown, envelope.Origin, envelope.Id, 0, [], this.DefaultTtl));
            return text;
        }
        catch (CryptographicException ex)
        {
            this.logger?.LogWarning("A message from {Node} couldn't be opened: {Reason}", envelope.Origin, ex.Message);
            return null;
        }
    }


    // ---------------------------------------------------------------- arriving at this node

    void Arrived(MeshEnvelope envelope, DateTimeOffset now)
    {
        switch (envelope.Kind)
        {
            case MeshKind.Direct:
                this.DirectArrived(envelope, now);
                break;

            case MeshKind.Request:
                this.RequestArrived(envelope, now);
                break;

            case MeshKind.Ack:
                if (this.Waiting(envelope)?.Channel is { } acked)
                    acked.LastHeard = now;
                this.Acked(envelope);
                break;

            case MeshKind.Reply:
                if (this.Open(envelope, now) is { } reply)
                {
                    this.SendAck(envelope);
                    this.Answered(envelope, MeshKind.Request, reply);
                }
                break;

            case MeshKind.KeyRequest:
                this.GiveKey(envelope);
                break;

            case MeshKind.KeyReply:
                this.Answered(envelope, MeshKind.KeyRequest, envelope.Payload);
                break;

            case MeshKind.KeyUnknown:
                if (this.Waiting(envelope) is { } rejected)
                    _ = this.SealAgain(rejected);
                break;

            case MeshKind.Lane or MeshKind.LanePacket or MeshKind.Probe:
                this.LaneArrived(envelope, now);
                break;

            case MeshKind.Cancel:
                this.SendAck(envelope);
                this.Cancelled(envelope);
                break;
        }
    }


    void DirectArrived(MeshEnvelope envelope, DateTimeOffset now)
    {
        if (this.handled.Contains(envelope.Id))
        {
            this.SendAck(envelope);
        }
        else if (this.Open(envelope, now) is { } text)
        {
            var (method, arguments) = MeshRequest.ReadCall(text);
            this.handled.Add(envelope.Id, now);
            this.SendAck(envelope);
            this.Offer(new MeshLine(envelope.Origin, null), envelope, () => this.StartMessage(envelope, method, arguments), now);
        }
    }
}
