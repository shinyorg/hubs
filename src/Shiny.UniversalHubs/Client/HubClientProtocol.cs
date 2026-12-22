using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Shiny.UniversalHubs.Protocol;

namespace Shiny.UniversalHubs;

/// <summary>
/// Transport independent client side of the protocol - correlates replies with calls and surfaces host pushes
/// </summary>
internal sealed class HubClientProtocol(
    HubProtocolOptions options,
    Func<byte[], CancellationToken, Task> write,
    ILogger? logger = null
)
{
    readonly ConcurrentDictionary<ushort, Channel<HubMessage>> pending = new();
    // the host's calls this client is answering, by the host's message id
    readonly ConcurrentDictionary<ushort, CancellationTokenSource> hostCalls = new();
    readonly SemaphoreSlim writeLock = new(1, 1);
    readonly MessageReassembler reassembler = new(options.MaxPayloadSize, options.ReassemblyTimeout, options.MaxPartialMessages) { TakesCompressed = true };
    int? compressFrom;
    HubResumeKey? resumeKey;
    int nextId;

    public int Mtu { get; set; } = 23;

    /// <summary>
    /// A push or a host rename from the host, in the order received
    /// </summary>
    public event Action<HubMessage>? Pushed;

    /// <summary>
    /// The host asked us to leave
    /// </summary>
    public event Action<DisconnectInfo>? DisconnectRequested;

    /// <summary>
    /// A lane message from the host, in the order received
    /// </summary>
    public event Action<HubLaneMessage>? LaneReceived;

    /// <summary>
    /// Answers the host's client calls (<see cref="IHubConnectionTransportEvents.Call"/>) - null refuses them
    /// </summary>
    public Func<string, ReadOnlyMemory<byte>, CancellationToken, Task<byte[]?>>? ClientCall { get; set; }


    public void OnFrame(ReadOnlySpan<byte> frame)
    {
        HubMessage? message;
        try
        {
            lock (this.reassembler)
                message = this.reassembler.Add(frame);
        }
        catch (HubProtocolException ex)
        {
            logger?.LogWarning(ex, "Bad frame from host");
            if (ex.MessageId is { } id && this.pending.TryGetValue(id, out var ch))
                ch.Writer.TryComplete(ex);

            return;
        }

        if (message == null)
            return;

        // whoever calls this is the radio: nothing the host sent may throw into it
        try
        {
            this.Take(message);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Unreadable {Kind} from the host", message.Kind);
        }
    }


    void Take(HubMessage message)
    {
        switch (message.Kind)
        {
            case FrameKind.Push:
            case FrameKind.HostRenamed:
                this.Pushed?.Invoke(message);
                break;

            case FrameKind.Lane:
                if (LaneFrame.TryDecode(message.Payload, out var lane))
                    this.LaneReceived?.Invoke(lane);
                else
                    logger?.LogWarning("Unreadable lane message from host");
                break;

            case FrameKind.Disconnect:
                this.DisconnectRequested?.Invoke(ProtocolSerializer.ReadDisconnect(message.Payload));
                break;

            case FrameKind.ClientCall:
                _ = this.AnswerHost(message);
                break;

            case FrameKind.ClientCallCancel:
                if (this.hostCalls.TryRemove(message.MessageId, out var call))
                    CancelQuietly(call);
                break;

            default:
                if (this.pending.TryGetValue(message.MessageId, out var channel))
                    channel.Writer.TryWrite(message);
                else
                    logger?.LogDebug("Dropping {Kind} for unknown call {Id}", message.Kind, message.MessageId);
                break;
        }
    }


    /// <summary>
    /// Runs the host's call and writes the answer, or the failure, back with the call's id
    /// </summary>
    async Task AnswerHost(HubMessage message)
    {
        var cts = new CancellationTokenSource();
        this.hostCalls[message.MessageId] = cts;
        try
        {
            var handler = this.ClientCall ?? throw new HubException("This client doesn't answer client calls");
            var result = await handler(message.Name ?? String.Empty, message.Payload, cts.Token).ConfigureAwait(false);
            if (this.hostCalls.TryRemove(message.MessageId, out _))
                await this.WriteMessage(FrameKind.ClientCallResult, message.MessageId, null, result ?? [], CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // the host stopped waiting, or the link went
        }
        catch (Exception ex)
        {
            if (this.hostCalls.TryRemove(message.MessageId, out _))
            {
                try
                {
                    var error = ProtocolSerializer.Serialize(new RemoteError(HubRemoteException.TypeOf(ex), ex.Message));
                    await this.WriteMessage(FrameKind.ClientCallError, message.MessageId, null, error, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception sendError)
                {
                    logger?.LogDebug(sendError, "Could not tell the host {Call} failed", message.Name);
                }
            }
        }
        finally
        {
            this.hostCalls.TryRemove(message.MessageId, out _);
            cts.Dispose();
        }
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


    /// <summary>
    /// Fails every call in flight - used when the connection drops
    /// </summary>
    public void FailAll(Exception exception)
    {
        foreach (var call in this.hostCalls)
        {
            if (this.hostCalls.TryRemove(call))
                CancelQuietly(call.Value);
        }

        // the dictionary's own enumerator - ToList copies by Count then CopyTo, and a call finishing in between leaves
        // empty entries behind
        foreach (var pair in this.pending)
            pair.Value.Writer.TryComplete(exception);

        lock (this.reassembler)
            this.reassembler.Clear();
    }


    public async Task<HandshakeAck> Handshake(HandshakeInfo info, CancellationToken cancellationToken)
    {
        this.resumeKey = info.Resumable ? HubResumeKey.Create() : null;
        var reply = await this.Call(FrameKind.Handshake, null, ProtocolSerializer.Serialize(info with { Compression = HubCompression.Deflate, ResumeKey = this.resumeKey?.PublicKey }), cancellationToken).ConfigureAwait(false);
        return reply.Kind == FrameKind.HandshakeAck
            ? this.ReadAck(reply)
            : throw Unexpected(reply);
    }


    /// <summary>
    /// Takes a held connection back on a new link. A host older than resume answers with an error (thrown as
    /// <see cref="HubRemoteException"/>).
    /// </summary>
    public async Task<HandshakeAck> Resume(ResumeInfo info, CancellationToken cancellationToken)
    {
        var reply = await this.Call(FrameKind.Resume, null, ProtocolSerializer.Serialize(info), cancellationToken).ConfigureAwait(false);
        if (reply.Kind == FrameKind.ResumeChallenge && this.resumeKey is { } key)
            reply = await this.Call(FrameKind.ResumeProof, null, key.Sign(reply.Payload.Span, info.Token), cancellationToken).ConfigureAwait(false);

        return reply.Kind == FrameKind.HandshakeAck
            ? this.ReadAck(reply)
            : throw Unexpected(reply);
    }


    HandshakeAck ReadAck(HubMessage reply)
    {
        var ack = ProtocolSerializer.ReadHandshakeAck(reply.Payload);
        this.compressFrom = ack.CompressFrom;
        this.traces = ack.Traces;
        return ack;
    }


    // the host reads traced calls
    bool traces;

    (FrameKind Kind, byte[] Payload) Traced(FrameKind kind, byte[] arguments)
        // never what pushes a call over the limit
        => FrameCodec.Traced(kind, arguments, this.traces && arguments.Length + HubDiagnostics.TraceSize <= options.MaxPayloadSize ? HubDiagnostics.Outgoing() : null);


    public async Task<ReadOnlyMemory<byte>> Invoke(string method, byte[] arguments, CancellationToken cancellationToken)
    {
        var (kind, payload) = this.Traced(FrameKind.Invoke, arguments);
        var reply = await this.Call(kind, method, payload, cancellationToken).ConfigureAwait(false);
        return reply.Kind == FrameKind.Completion ? reply.Payload : throw Unexpected(reply);
    }


    public async Task<TimeSpan?> Ping(CancellationToken cancellationToken)
    {
        var reply = await this.Call(FrameKind.Ping, null, [], cancellationToken).ConfigureAwait(false);
        if (reply.Kind != FrameKind.Pong)
            throw Unexpected(reply);

        return DeviceClock.Read(reply.Payload.Span);
    }


    public async Task Rename(string? name, CancellationToken cancellationToken)
    {
        var reply = await this.Call(FrameKind.Rename, null, ProtocolSerializer.Serialize(new RenameInfo(name)), cancellationToken).ConfigureAwait(false);
        if (reply.Kind != FrameKind.Completion)
            throw Unexpected(reply);
    }


    public async IAsyncEnumerable<ReadOnlyMemory<byte>> Stream(string method, byte[] arguments, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var id = this.NextId();
        var channel = Channel.CreateUnbounded<HubMessage>(new UnboundedChannelOptions { SingleReader = true });
        this.pending[id] = channel;
        var completed = false;

        try
        {
            var (kind, payload) = this.Traced(FrameKind.StreamInvoke, arguments);
            await this.WriteMessage(kind, id, method, payload, cancellationToken).ConfigureAwait(false);

            while (true)
            {
                var message = await Read(channel, cancellationToken).ConfigureAwait(false);
                if (message.Kind == FrameKind.StreamEnd)
                {
                    completed = true;
                    yield break;
                }
                if (message.Kind != FrameKind.StreamItem)
                {
                    completed = true;
                    throw Unexpected(message);
                }
                yield return message.Payload;
            }
        }
        finally
        {
            this.pending.TryRemove(id, out _);
            if (!completed)
                this.SendCancel(id);
        }
    }


    async Task<HubMessage> Call(FrameKind kind, string? name, byte[] payload, CancellationToken cancellationToken)
    {
        var id = this.NextId();
        var channel = Channel.CreateUnbounded<HubMessage>(new UnboundedChannelOptions { SingleReader = true });
        this.pending[id] = channel;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.RequestTimeout);
        try
        {
            try
            {
                await this.WriteMessage(kind, id, name, payload, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception) when (channel.Reader.TryPeek(out _))
            {
                // the host had all of it and answered before the radio said it was written (a GATT write's response can
                // come after the reply, and after a disconnect that cancelled the write): the answer counts
            }
            return await Read(channel, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            this.SendCancel(id);
            throw new TimeoutException($"No reply from the host within {options.RequestTimeout}");
        }
        catch (OperationCanceledException)
        {
            this.SendCancel(id);
            throw;
        }
        finally
        {
            this.pending.TryRemove(id, out _);
        }
    }


    async Task WriteMessage(FrameKind kind, ushort id, string? name, byte[] payload, CancellationToken cancellationToken)
    {
        if (payload.Length > options.MaxPayloadSize)
            throw new HubException($"Payload is {payload.Length} bytes which exceeds MaxPayloadSize ({options.MaxPayloadSize}) - send large content as a file");

        var packed = FrameCodec.Pack(kind, payload, this.compressFrom);
        var frames = FrameCodec.Encode(packed.Kind, id, name, packed.Payload.Span, FrameCodec.GetFrameSize(this.Mtu));
        await this.writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var frame in frames)
                await write(frame, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            this.writeLock.Release();
        }
    }


    /// <summary>
    /// Sends a lane message, in turn with the calls
    /// </summary>
    public Task SendLane(HubLaneMessage message, CancellationToken cancellationToken)
        => this.WriteMessage(FrameKind.Lane, this.NextId(), null, LaneFrame.Encode(message), cancellationToken);


    /// <summary>
    /// Tells the host the client is leaving, so it isn't mistaken for a dropped link
    /// </summary>
    public Task SendDisconnect(HubDisconnect disconnect, CancellationToken cancellationToken)
        => this.WriteMessage(FrameKind.Disconnect, this.NextId(), null, ProtocolSerializer.Serialize(DisconnectInfo.From(disconnect)), cancellationToken);


    void SendCancel(ushort id)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await this.WriteMessage(FrameKind.Cancel, id, null, [], cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger?.LogDebug(ex, "Could not send cancel for {Id}", id);
            }
        });
    }


    ushort NextId()
    {
        while (true)
        {
            var id = (ushort)(Interlocked.Increment(ref this.nextId) & 0x7FFF);
            if (id != 0 && !this.pending.ContainsKey(id))
                return id;
        }
    }


    static async Task<HubMessage> Read(Channel<HubMessage> channel, CancellationToken cancellationToken)
    {
        HubMessage message;
        try
        {
            // what already arrived first - a reply or StreamEnd that came just before a disconnect still counts, and
            // ReadAsync checks the token before it looks at what is queued
            message = channel.Reader.TryRead(out var queued)
                ? queued
                : await channel.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ChannelClosedException ex) when (ex.InnerException != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(ex.InnerException);
            throw;
        }

        if (message.Kind == FrameKind.Error)
        {
            var error = ProtocolSerializer.ReadError(message.Payload);
            throw new HubRemoteException(error.ErrorType, error.Message);
        }
        return message;
    }


    static HubProtocolException Unexpected(HubMessage message)
        => new($"Unexpected {message.Kind} reply", message.MessageId);
}
