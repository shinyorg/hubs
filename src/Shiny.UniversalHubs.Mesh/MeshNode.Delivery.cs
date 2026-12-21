using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs;

/// <summary>
/// Sending: broadcasts, direct messages that wait for their ack, requests that wait for their reply - retried, a retry
/// flooding where the first try followed the route - and answering requests (once, however often they are asked).
/// </summary>
internal sealed partial class MeshNode
{
    sealed class PendingSend(MeshEnvelope envelope, bool expectsReply, DateTimeOffset deadline, DateTimeOffset nextAttempt)
    {
        public MeshEnvelope Envelope { get; } = envelope;
        public bool ExpectsReply { get; } = expectsReply;
        public DateTimeOffset Deadline { get; } = deadline;
        public DateTimeOffset NextAttempt { get; set; } = nextAttempt;
        public int Attempt { get; set; }
        public TaskCompletionSource<byte[]?> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    sealed class ReplyState(DateTimeOffset at)
    {
        public int Started;
        public int Resends;
        public DateTimeOffset At { get; } = at;
        public MeshEnvelope? Reply { get; set; }
    }

    readonly ConcurrentDictionary<string, PendingSend> pending = new();
    readonly ConcurrentDictionary<string, ReplyState> replies = new();
    readonly ConcurrentDictionary<string, long> directSequences = new();
    long broadcastSequence;


    MeshEnvelope NewEnvelope(MeshKind kind, string? destination, string? topic, string? correlation, long sequence, byte[] payload, byte ttl)
    {
        var e = new MeshEnvelope(
            Guid.NewGuid().ToString("N"),
            kind,
            this.me.NodeId,
            this.me.PublicKey,
            this.epoch,
            sequence,
            destination,
            topic,
            correlation,
            DateTimeOffset.FromUnixTimeMilliseconds(this.Now.ToUnixTimeMilliseconds()),
            payload,
            [],
            ttl,
            0,
            0
        );
        return e with { Signature = this.me.Sign(MeshProtocol.SignedBytes(e)) };
    }


    byte DefaultTtl => (byte)this.options.DefaultTtl;


    MeshTopic<T> TopicFor<T>()
        => this.settings.Topics.FirstOrDefault(x => x.Type == typeof(T)) as MeshTopic<T>
           ?? throw new InvalidOperationException($"{typeof(T).Name} has no mesh topic - register it with mesh.Topic<{typeof(T).Name}, THandler>(...) or mesh.Topic<{typeof(T).Name}>(...)");


    void ValidateTarget(string nodeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        if (nodeId == this.me.NodeId)
            throw new ArgumentException("That is this node", nameof(nodeId));
    }


    /// <summary>
    /// Sends one of this node's own envelopes: noted as seen, so it is never relayed back
    /// </summary>
    void SendOwn(MeshEnvelope envelope)
    {
        this.seen.Add(Key(envelope), this.Now);
        this.Transmit(envelope, null);
    }


    public Task Broadcast<T>(T body, CancellationToken cancellationToken = default)
    {
        this.EnsureRunning();
        var topic = TopicFor<T>();
        var envelope = this.NewEnvelope(
            MeshKind.Broadcast,
            null,
            topic.Name,
            null,
            Interlocked.Increment(ref this.broadcastSequence),
            topic.Serialize(body),
            topic.Ttl ?? this.DefaultTtl
        );
        this.store.Add(envelope, this.Now);
        this.SendOwn(envelope);
        return Task.CompletedTask;
    }


    public async Task SendTo<T>(string nodeId, T body, CancellationToken cancellationToken = default)
    {
        this.EnsureRunning();
        this.ValidateTarget(nodeId);
        var topic = TopicFor<T>();
        var envelope = this.NewEnvelope(
            MeshKind.Direct,
            nodeId,
            topic.Name,
            null,
            this.directSequences.AddOrUpdate(nodeId, 1, (_, x) => x + 1),
            topic.Serialize(body),
            topic.Ttl ?? this.DefaultTtl
        );
        await this.SendReliable(envelope, false, cancellationToken).ConfigureAwait(false);
    }


    public async Task<TResult> Ask<TRequest, TResult>(string nodeId, TRequest request, CancellationToken cancellationToken = default)
    {
        this.EnsureRunning();
        this.ValidateTarget(nodeId);
        var registered = this.settings.Requests.FirstOrDefault(x => x.RequestType == typeof(TRequest))
            ?? throw new InvalidOperationException($"{typeof(TRequest).Name} has no request topic - register it with mesh.Request<{typeof(TRequest).Name}, {typeof(TResult).Name}>(...)");
        var topic = registered as MeshRequestTopic<TRequest, TResult>
            ?? throw new InvalidOperationException($"The {registered.Name} request topic doesn't answer {typeof(TResult).Name}");

        var envelope = this.NewEnvelope(MeshKind.Request, nodeId, topic.Name, null, 0, topic.Serialize(request), this.DefaultTtl);
        var reply = await this.SendReliable(envelope, true, cancellationToken).ConfigureAwait(false);
        var answer = ReadReply(reply);
        return topic.ReadResult(answer);
    }


    static byte[] ReadReply(byte[]? reply)
    {
        var wire = reply is null ? null : JsonSerializer.Deserialize(reply, MeshJsonContext.Default.MeshReplyWire);
        if (wire is null)
            throw new MeshRequestException("The node sent an empty reply", null);
        if (wire.Failed)
            throw new MeshRequestException(wire.Error ?? "The request failed", wire.ErrorType);
        return wire.Result ?? [];
    }


    /// <summary>
    /// Asks one of the mesh's own request topics (files, media)
    /// </summary>
    async Task<MeshAnswer> AskSystem(string nodeId, string topic, byte[] payload, CancellationToken cancellationToken)
    {
        var envelope = this.NewEnvelope(MeshKind.Request, nodeId, topic, null, 0, payload, this.DefaultTtl);
        var reply = await this.SendReliable(envelope, true, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize(ReadReply(reply), MeshJsonContext.Default.MeshAnswer)
               ?? throw new MeshRequestException("The node sent an empty answer", null);
    }


    /// <summary>
    /// Sends and waits for the ack (or the reply) - retried until DeliveryTimeout
    /// </summary>
    async Task<byte[]?> SendReliable(MeshEnvelope envelope, bool expectsReply, CancellationToken cancellationToken)
    {
        var now = this.Now;
        var send = new PendingSend(envelope, expectsReply, now + this.options.DeliveryTimeout, now + this.options.RetryInterval);
        this.pending[envelope.Id] = send;
        using var registration = cancellationToken.Register(() =>
        {
            if (this.pending.TryRemove(envelope.Id, out var p))
                p.Done.TrySetCanceled(cancellationToken);
        });

        this.SendOwn(envelope);
        return await send.Done.Task.ConfigureAwait(false);
    }


    /// <summary>
    /// A direct message this node doesn't wait for (closing a file or a media channel)
    /// </summary>
    void SendAndForget(string nodeId, string topic, byte[] payload)
    {
        if (this.IsRunning)
        {
            var envelope = this.NewEnvelope(MeshKind.Direct, nodeId, topic, null, this.directSequences.AddOrUpdate(nodeId, 1, (_, x) => x + 1), payload, this.DefaultTtl);
            _ = Quietly(this.SendReliable(envelope, false, CancellationToken.None));
        }
    }


    void Retry(DateTimeOffset now)
    {
        foreach (var send in this.pending.Values)
        {
            if (now >= send.Deadline)
            {
                if (this.pending.TryRemove(send.Envelope.Id, out _))
                {
                    var what = send.ExpectsReply ? "didn't answer" : "wasn't reached";
                    send.Done.TrySetException(new MeshDeliveryException(
                        send.Envelope.Destination!,
                        $"{send.Envelope.Destination} {what} within {this.options.DeliveryTimeout.TotalSeconds:0.#}s"
                    ));
                }
            }
            else if (now >= send.NextAttempt)
            {
                // a retry floods: the route the first try took may be gone
                send.Attempt = Math.Min(send.Attempt + 1, MeshProtocol.MaxAttempts);
                send.NextAttempt = now + this.options.RetryInterval * Math.Pow(2, Math.Min(send.Attempt, 3));
                this.SendOwn(send.Envelope with { Attempt = (byte)send.Attempt });
            }
        }
    }


    void FailPending()
    {
        foreach (var id in this.pending.Keys.ToList())
        {
            if (this.pending.TryRemove(id, out var send))
                send.Done.TrySetException(new MeshDeliveryException(send.Envelope.Destination!, "The mesh stopped"));
        }
    }


    void Complete(string? correlation, string from, byte[]? payload, bool isReply)
    {
        var matches = correlation != null
            && this.pending.TryGetValue(correlation, out var send)
            && send.Envelope.Destination == from
            && send.ExpectsReply == isReply;

        if (matches && this.pending.TryRemove(correlation!, out var done))
            done.Done.TrySetResult(payload);
    }


    // ---------------------------------------------------------------- arriving at this node

    void Arrived(MeshEnvelope envelope, DateTimeOffset now)
    {
        switch (envelope.Kind)
        {
            case MeshKind.Direct:
                this.SendAck(envelope);
                if (this.handled.Add(envelope.Id, now))
                    this.Offer(envelope, broadcast: false, now);
                break;

            case MeshKind.Ack:
                this.Complete(envelope.Correlation, envelope.Origin, null, false);
                break;

            case MeshKind.Request:
                this.AnswerOnce(envelope, now);
                break;

            case MeshKind.Reply:
                this.Complete(envelope.Correlation, envelope.Origin, envelope.Payload, true);
                break;

            case MeshKind.FileChunk:
                this.SendAck(envelope);
                if (this.handled.Add(envelope.Id, now))
                    this.ReceiveChunk(envelope, now);
                break;

            case MeshKind.MediaPacket:
                this.ReceiveMedia(envelope);
                break;
        }
    }


    // every copy is acked - the ack of an earlier one may be what got lost
    void SendAck(MeshEnvelope envelope)
        => this.SendOwn(this.NewEnvelope(MeshKind.Ack, envelope.Origin, null, envelope.Id, 0, [], this.DefaultTtl));


    void AnswerOnce(MeshEnvelope request, DateTimeOffset now)
    {
        var state = this.replies.GetOrAdd(request.Id, _ => new ReplyState(now));
        if (Interlocked.Exchange(ref state.Started, 1) == 0)
        {
            _ = this.Answer(request, state);
        }
        else if (state.Reply is { } reply)
        {
            // asked again: the reply got lost - send it again, as a new attempt so relays pass it on
            var resend = Math.Min(Interlocked.Increment(ref state.Resends), MeshProtocol.MaxAttempts);
            this.SendOwn(reply with { Attempt = (byte)resend });
        }
    }


    async Task Answer(MeshEnvelope request, ReplyState state)
    {
        MeshReplyWire wire;
        try
        {
            wire = request.Topic?.StartsWith(MeshProtocol.SystemTopicPrefix, StringComparison.Ordinal) == true
                ? await this.AnswerSystem(request).ConfigureAwait(false)
                : await this.AnswerApp(request).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // only a HubException was written for the other node - the rest can hold paths and the like, and stays in the log
            var known = ex is HubException;
            var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
            this.logger?.LogWarning(ex, "Answering {Topic} from {Node} failed (error {ErrorId})", request.Topic, request.Origin, id);
            wire = new MeshReplyWire(true, known ? HubRemoteException.TypeOf(ex) : HubRemoteException.CallFailed, known ? ex.Message : $"The request failed (error {id})", null);
        }

        var payload = JsonSerializer.SerializeToUtf8Bytes(wire, MeshJsonContext.Default.MeshReplyWire);
        var reply = this.NewEnvelope(MeshKind.Reply, request.Origin, null, request.Id, 0, payload, this.DefaultTtl);
        state.Reply = reply;
        if (this.IsRunning)
            this.SendOwn(reply);
    }


    async Task<MeshReplyWire> AnswerApp(MeshEnvelope request)
    {
        var topic = this.settings.Requests.FirstOrDefault(x => x.Name == request.Topic);
        var answering = topic?.Answer(this.services, request, this.Stopping);
        return answering is null
            ? new MeshReplyWire(true, null, $"This node doesn't answer '{request.Topic}'", null)
            : new MeshReplyWire(false, null, null, await answering.ConfigureAwait(false));
    }


    async Task<MeshReplyWire> AnswerSystem(MeshEnvelope request)
    {
        var answer = request.Topic switch
        {
            MeshProtocol.FileOfferTopic => await this.OnFileOffer(request).ConfigureAwait(false),
            MeshProtocol.FileDoneTopic => await this.OnFileDone(request).ConfigureAwait(false),
            MeshProtocol.MediaOpenTopic => this.OnMediaOpen(request),
            _ => new MeshAnswer(false, $"This node doesn't know '{request.Topic}'")
        };
        return new MeshReplyWire(false, null, null, JsonSerializer.SerializeToUtf8Bytes(answer, MeshJsonContext.Default.MeshAnswer));
    }


    void ExpireReplies(DateTimeOffset now)
    {
        var keep = this.options.DeliveryTimeout * 2;
        foreach (var id in this.replies.Where(x => now - x.Value.At > keep).Select(x => x.Key).ToList())
            this.replies.TryRemove(id, out _);
    }
}
