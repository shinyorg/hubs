using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs;

/// <summary>
/// Calls: a request to one node and its answer, with the files and media they carry (<see cref="MeshChannel"/>) - and running
/// the app's node for what comes in, starting each author's messages in order
/// </summary>
internal sealed partial class MeshRuntime
{
    /// <summary>
    /// Calls with files or media one other node may have open on this one
    /// </summary>
    const int MaxChannelsPerNode = 16;

    /// <summary>
    /// A request this node is answering, or has answered
    /// </summary>
    sealed class Answering(MeshEnvelope request, DateTimeOffset at)
    {
        public MeshEnvelope Request { get; } = request;
        public DateTimeOffset At { get; set; } = at;
        public CancellationTokenSource Cancel { get; } = new();
        public bool IsStarted { get; set; }
        public bool IsAcked { get; set; }
        public bool IsDone { get; set; }
    }

    readonly IMeshDispatcher dispatcher;
    readonly SemaphoreSlim slots;
    readonly ConcurrentDictionary<Guid, Answering> answering = new();
    readonly ConcurrentDictionary<Guid, MeshChannel> channels = new();
    internal int OpenChannels => this.channels.Count;
    // a late message of a call that has ended is acked, so its sender stops
    readonly SeenCache<Guid> endedChannels = new(4096, TimeSpan.FromMinutes(5));


    // ---------------------------------------------------------------- calling

    /// <summary>
    /// Calls a method of one node and waits for its answer
    /// </summary>
    /// <param name="answersOnLane">The result is a file or media</param>
    /// <param name="read">Reads the result, from its bytes and the call's lanes</param>
    internal async Task<T> Call<T>(string nodeId, string method, HubArgumentWriter arguments, bool answersOnLane, Func<ReadOnlyMemory<byte>, HubLanes?, T> read, CancellationToken cancellationToken)
    {
        this.EnsureRunning();
        this.ValidateTarget(nodeId);
        cancellationToken.ThrowIfCancellationRequested();

        // its place is taken before anything is waited for
        var blank = this.Blank(MeshKind.Request, nodeId, null, this.NextDirect(nodeId), this.DefaultTtl);
        var secret = answersOnLane || arguments.HasLanes ? RandomNumberGenerator.GetBytes(MeshRequest.SecretSize) : null;
        var channel = secret == null ? null : new MeshChannel(this, blank.Id, nodeId, true, secret, this.options, this.logger);
        if (channel != null)
            this.channels[blank.Id] = channel;

        var answered = false;
        try
        {
            var (replyKey, lifetime) = this.sealKeys.Current(this.Now);
            var written = channel == null ? arguments.ToArray(this.Serializer) : arguments.ToArray(this.Serializer, channel.Lanes);
            var text = new MeshRequest(lifetime, replyKey, secret, method, written).ToBytes();
            this.CheckSize(text);

            var reply = await this.SendSealed(blank, text, null, true, channel, cancellationToken).ConfigureAwait(false);
            var result = read(ReadReply(reply), channel?.Lanes);
            answered = true;
            await arguments.FileSettled().ConfigureAwait(false);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            this.TellQuietly(MeshKind.Cancel, nodeId, blank.Id);
            throw;
        }
        finally
        {
            if (!answered)
            {
                var reason = new HubException($"{method} did not complete");
                arguments.StopLanes(reason);
                channel?.Close(reason);
            }
            if (channel != null)
                channel.IsCallDone = true;
        }
    }


    static ReadOnlyMemory<byte> ReadReply(byte[]? reply)
    {
        if (reply is null or [])
            throw new MeshRequestException("The node sent an empty reply", null);
        if (reply[0] == 1)
            return reply.AsMemory(1);

        try
        {
            var error = JsonSerializer.Deserialize(reply.AsSpan(1), PeerJsonContext.Default.PeerError);
            throw new MeshRequestException(error?.Message ?? "The call failed", error?.Type);
        }
        catch (JsonException)
        {
            throw new MeshRequestException("The node sent an unreadable reply", null);
        }
    }


    /// <summary>
    /// Something this node doesn't wait for, acked and retried like the rest
    /// </summary>
    void TellQuietly(MeshKind kind, string nodeId, Guid correlation)
    {
        if (this.IsRunning)
            _ = Quietly(this.SendReliable(this.NewEnvelope(kind, nodeId, correlation, 0, [], this.DefaultTtl), false, CancellationToken.None));
    }


    // ---------------------------------------------------------------- answering

    void RequestArrived(MeshEnvelope envelope, DateTimeOffset now)
    {
        // asked again: the ack got lost, or the answer is late
        if (this.answering.ContainsKey(envelope.Id))
        {
            this.SendAck(envelope);
            return;
        }
        if (this.Open(envelope, now) is not { } text)
            return;

        var request = MeshRequest.Read(text);
        var state = new Answering(envelope, now);
        this.answering[envelope.Id] = state;
        this.LearnKey(envelope.Origin, request.ReplyKey, request.KeyLifetime);

        MeshChannel? channel = null;
        var isFull = request.LaneSecret != null && this.channels.Values.Count(x => !x.IsCaller && x.NodeId == envelope.Origin) >= MaxChannelsPerNode;
        if (request.LaneSecret is { } secret && !isFull)
        {
            channel = new MeshChannel(this, envelope.Id, envelope.Origin, false, secret, this.options, this.logger);
            this.channels[envelope.Id] = channel;
        }
        this.Offer(new MeshLine(envelope.Origin, null), envelope, () => this.StartCall(state, request, channel, isFull), now);
    }


    // The three below return once the call has started: the delivery loop starts the next one then. Calls with files or media
    // last as long as those do, so they don't take one of the slots; how many a node may have is limited instead.

    async Task StartBroadcast(MeshEnvelope envelope)
    {
        await this.slots.WaitAsync(this.Stopping).ConfigureAwait(false);
        _ = this.RunMessage(envelope, envelope.Method!, envelope.Payload);
    }


    async Task StartMessage(MeshEnvelope envelope, string method, byte[] arguments)
    {
        await this.slots.WaitAsync(this.Stopping).ConfigureAwait(false);
        _ = this.RunMessage(envelope, method, arguments);
    }


    async Task StartCall(Answering state, MeshRequest request, MeshChannel? channel, bool isFull)
    {
        state.IsStarted = true;
        if (channel == null)
            await this.slots.WaitAsync(this.Stopping).ConfigureAwait(false);
        _ = this.RunCall(state, request, channel, isFull);
    }


    async Task RunMessage(MeshEnvelope envelope, string method, byte[] arguments)
    {
        try
        {
            await this.Invoke(envelope, method, arguments, null, this.Stopping).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.logger?.LogWarning(ex, "{Method} from {Node} failed", method, envelope.Origin);
        }
        finally
        {
            this.slots.Release();
        }
    }


    async Task RunCall(Answering state, MeshRequest request, MeshChannel? channel, bool isFull)
    {
        var envelope = state.Request;
        byte[] reply;
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(state.Cancel.Token, this.Stopping, channel?.Closing ?? CancellationToken.None);
        try
        {
            if (isFull)
                throw new HubException($"Too many calls with files or media are open - {MaxChannelsPerNode} is the limit for one node");

            var result = await this.Invoke(envelope, request.Method, request.Arguments, channel?.Lanes, cancelled.Token).ConfigureAwait(false);
            reply = [1, .. result ?? []];
            this.CheckSize(reply);
        }
        catch (Exception ex)
        {
            reply = [0, .. JsonSerializer.SerializeToUtf8Bytes(this.Describe(ex, request.Method, envelope.Origin), PeerJsonContext.Default.PeerError)];
        }
        finally
        {
            if (channel == null)
                this.slots.Release();
        }

        if (!state.Cancel.IsCancellationRequested && this.IsRunning)
        {
            var blank = this.Blank(MeshKind.Reply, envelope.Origin, envelope.Id, 0, this.DefaultTtl);
            await Quietly(this.SendSealed(blank, reply, request.ReplyKey, false, null, this.Stopping)).ConfigureAwait(false);
        }
        state.IsDone = true;
        state.At = this.Now;
        if (channel != null)
            channel.IsCallDone = true;
    }


    // only a HubException was written for the other node - the rest can hold paths and the like, and stays in the log
    PeerError Describe(Exception ex, string method, string nodeId)
    {
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        this.logger?.LogWarning(ex, "{Method} from {Node} failed (error {ErrorId})", method, nodeId, id);
        return ex is HubException
            ? new PeerError(HubRemoteException.TypeOf(ex), ex.Message)
            : new PeerError(HubRemoteException.CallFailed, $"The call failed (error {id})");
    }


    async Task<byte[]?> Invoke(MeshEnvelope envelope, string method, byte[] arguments, HubLanes? lanes, CancellationToken cancellationToken)
    {
        var reader = new HubArgumentReader(this.Serializer, arguments, lanes);
        Exception? failure = null;
        try
        {
            await using var scope = this.services.CreateAsyncScope();
            var node = this.dispatcher.Create(scope.ServiceProvider);
            try
            {
                var context = new MeshCallerContext(envelope.Origin, envelope.Hops + 1, envelope.Sent, envelope.Kind == MeshKind.Broadcast);
                ((IMeshNodeInternal)node).Initialize(context, this);
                return await this.dispatcher.Invoke(node, method, reader, this.Serializer, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (node is IAsyncDisposable later)
                    await later.DisposeAsync().ConfigureAwait(false);
                else
                    (node as IDisposable)?.Dispose();
            }
        }
        catch (Exception ex)
        {
            failure = ex;
            throw;
        }
        finally
        {
            reader.Release(failure);
        }
    }


    void Cancelled(MeshEnvelope envelope)
    {
        if (envelope.Correlation is { } id && this.answering.TryGetValue(id, out var state) && state.Request.Origin == envelope.Origin && !state.IsDone)
        {
            state.Cancel.Cancel();
            if (this.channels.TryGetValue(id, out var channel))
                channel.Close(new HubException("The caller gave up"));
        }
    }


    void ExpireReplies(DateTimeOffset now)
    {
        // an answer that takes a moment: the caller needn't ask again
        foreach (var state in this.answering.Values.Where(x => !x.IsAcked && !x.IsDone && now - x.At > this.options.RetryInterval / 2))
        {
            state.IsAcked = true;
            this.SendAck(state.Request);
        }

        var keep = this.options.DeliveryTimeout * 2;
        foreach (var id in this.answering.Where(x => (x.Value.IsDone || !x.Value.IsStarted) && now - x.Value.At > keep).Select(x => x.Key).ToList())
            this.answering.TryRemove(id, out _);
    }


    // ---------------------------------------------------------------- the lanes of calls

    /// <summary>
    /// Sends a lane message of a call. Done once the other node has it - or won't, and then the channel is closed. Never fails.
    /// </summary>
    internal Task SendLane(MeshChannel channel, MeshKind kind, long sequence, byte[] text)
    {
        if (channel.Closing.IsCancellationRequested || !this.IsRunning)
            return Task.CompletedTask;

        var blank = this.Blank(kind, channel.NodeId, channel.Call, sequence, this.DefaultTtl);
        var envelope = this.Sign(blank with { Payload = channel.Seal(text, kind, sequence, MeshProtocol.SealContext(blank)) });
        if (kind == MeshKind.LanePacket)
        {
            this.SendOwn(envelope);
            return Task.CompletedTask;
        }
        return this.SendLane(channel, envelope);
    }


    async Task SendLane(MeshChannel channel, MeshEnvelope envelope)
    {
        try
        {
            var now = this.Now;
            var send = new PendingSend(envelope, false, now + this.options.DeliveryTimeout, now + this.options.RetryInterval);
            await this.SendReliable(send, CancellationToken.None).ConfigureAwait(false);
            channel.LastHeard = this.Now;
        }
        catch (Exception ex)
        {
            // the last word of a channel that was done anyway is nothing to go by
            this.logger?.LogDebug(ex, "A lane message to {Node} was lost", channel.NodeId);
            channel.Close(ex as HubException ?? new MeshDeliveryException(channel.NodeId, "The mesh stopped"));
        }
    }


    void LaneArrived(MeshEnvelope envelope, DateTimeOffset now)
    {
        var id = envelope.Correlation ?? default;
        var isAcked = envelope.Kind != MeshKind.LanePacket;
        if (!this.channels.TryGetValue(id, out var channel))
        {
            // One it never heard of may belong to a request still on its way, so it isn't acked and comes again. If this node
            // started again meanwhile, the sender gives up in the end.
            if (envelope.Kind == MeshKind.Lane && this.endedChannels.Contains(id))
                this.SendAck(envelope);
            return;
        }
        if (channel.NodeId != envelope.Origin)
            return;

        try
        {
            channel.LastHeard = now;
            if ((envelope.Kind == MeshKind.Probe || channel.Received(envelope, MeshProtocol.SealContext(envelope))) && isAcked)
                this.SendAck(envelope);
        }
        catch (CryptographicException ex)
        {
            this.logger?.LogWarning("A lane message from {Node} couldn't be opened: {Reason}", envelope.Origin, ex.Message);
        }
        catch (ObjectDisposedException)
        {
            // the call ended this moment: the message comes again, and is acked as one of a call that is over
        }
    }


    /// <summary>
    /// Lets go of channels that are done, and asks after the other side of one that has been quiet
    /// </summary>
    void WatchChannels(DateTimeOffset now)
    {
        foreach (var channel in this.channels.Values)
        {
            if (channel.Lanes.Count == 0)
            {
                if (channel.IsCallDone && this.channels.TryRemove(channel.Call, out _))
                {
                    this.endedChannels.Add(channel.Call, now);
                    channel.Dispose();
                }
            }
            else if (!channel.IsProbing && now - channel.LastHeard > this.options.DeliveryTimeout / 2)
            {
                channel.IsProbing = true;
                _ = this.Probe(channel);
            }
        }
    }


    async Task Probe(MeshChannel channel)
    {
        await this.SendLane(channel, this.NewEnvelope(MeshKind.Probe, channel.NodeId, channel.Call, 0, [], this.DefaultTtl)).ConfigureAwait(false);
        channel.IsProbing = false;
    }


    void CloseChannels()
    {
        foreach (var channel in this.channels.Values.ToList())
        {
            if (this.channels.TryRemove(channel.Call, out _))
                channel.Dispose();
        }
        foreach (var state in this.answering.Values)
            state.Cancel.Cancel();
        this.answering.Clear();
    }
}
