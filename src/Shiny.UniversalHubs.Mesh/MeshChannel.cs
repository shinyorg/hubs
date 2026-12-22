namespace Shiny.UniversalHubs;

/// <summary>
/// The lanes of one call between two nodes: the files and media it carries, both ways. What has to arrive is acked, retried and
/// put back in order; live media goes best effort. It ends with the call and its last lane.
/// </summary>
internal sealed class MeshChannel : IDisposable
{
    // more than this out of order is no honest peer: a sender only has a few on their way
    const int MaxEarly = 1024;

    readonly MeshRuntime mesh;
    readonly MeshLaneKeys keys;
    readonly SemaphoreSlim window;
    readonly CancellationTokenSource closing = new();
    readonly object gate = new();
    readonly SortedDictionary<long, HubLaneMessage> early = new();
    long sent;
    long sentLive;
    long next = 1;
    long lastLive;
    int closed;


    public MeshChannel(MeshRuntime mesh, Guid call, string nodeId, bool isCaller, byte[] secret, MeshOptions options, Microsoft.Extensions.Logging.ILogger? logger)
    {
        this.mesh = mesh;
        this.Call = call;
        this.NodeId = nodeId;
        this.IsCaller = isCaller;
        this.keys = new MeshLaneKeys(secret, call, isCaller);
        this.window = new SemaphoreSlim(options.FileWindow);
        this.LastHeard = mesh.Now;

        var limits = new HubLaneLimits(options.MaxFileSize, options.MaxMediaPacketSize, HubLaneLimits.DefaultMaxMedia);
        this.Lanes = new HubLanes(!isCaller, limits, logger, mesh.Metrics) { LosesPackets = true };
        this.Lanes.Attach(new HubLaneSettings(options.FileChunkSize, options.FileChunkSize * options.FileWindow * 2), this.Send);
    }


    /// <summary>
    /// The request's id
    /// </summary>
    public Guid Call { get; }
    public string NodeId { get; }
    public bool IsCaller { get; }
    public HubLanes Lanes { get; }

    /// <summary>
    /// The call itself has ended: the channel does with its last lane
    /// </summary>
    public bool IsCallDone { get; set; }

    /// <summary>
    /// When anything last came from the other node, acks included
    /// </summary>
    public DateTimeOffset LastHeard { get; set; }
    public bool IsProbing { get; set; }
    public CancellationToken Closing => this.closing.Token;


    ValueTask Send(HubLaneMessage message)
    {
        if (message.Class == HubLaneClass.Live)
        {
            this.mesh.SendLane(this, MeshKind.LanePacket, Interlocked.Increment(ref this.sentLive), Encode(message));
            return ValueTask.CompletedTask;
        }
        if (message.Class != HubLaneClass.Control)
            return this.SendInTurn(message);

        _ = this.mesh.SendLane(this, MeshKind.Lane, Interlocked.Increment(ref this.sent), Encode(message));
        return ValueTask.CompletedTask;
    }


    async ValueTask SendInTurn(HubLaneMessage message)
    {
        try
        {
            await this.window.WaitAsync(this.closing.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw new HubDisconnectedException("The call has ended");
        }
        _ = this.Confirmed(this.mesh.SendLane(this, MeshKind.Lane, Interlocked.Increment(ref this.sent), Encode(message)));
    }


    async Task Confirmed(Task sending)
    {
        await sending.ConfigureAwait(false);
        this.window.Release();
    }


    public byte[] Seal(ReadOnlySpan<byte> text, MeshKind line, long sequence, byte[] context) => this.keys.Seal(text, line, sequence, context);


    // [kind][lane: varint][payload]
    static byte[] Encode(in HubLaneMessage message)
    {
        var output = new byte[1 + VarInt.Size(message.Lane) + message.Payload.Length];
        output[0] = (byte)message.Kind;
        var at = 1 + VarInt.Write(output.AsSpan(1), message.Lane);
        message.Payload.Span.CopyTo(output.AsSpan(at));
        return output;
    }


    static HubLaneMessage Decode(byte[] data)
    {
        var at = 1;
        if (data.Length < 2 || !VarInt.TryRead(data, ref at, out var lane) || !Enum.IsDefined((HubLaneMessageKind)data[0]))
            throw MeshEnvelopeCodec.Unreadable();
        // calls go in requests: a lane can't make one
        if ((HubLaneMessageKind)data[0] is HubLaneMessageKind.Call or HubLaneMessageKind.Reply)
            throw MeshEnvelopeCodec.Unreadable();
        return new HubLaneMessage((HubLaneMessageKind)data[0], lane, data.AsMemory(at));
    }


    /// <summary>
    /// From the other node, one at a time. False when it can't be kept, so it mustn't be acked.
    /// </summary>
    public bool Received(MeshEnvelope envelope, byte[] context)
    {
        var line = envelope.Kind;
        var message = Decode(this.keys.Open(envelope.Payload, line, envelope.Sequence, context));
        var ready = new List<HubLaneMessage>();
        lock (this.gate)
        {
            if (line == MeshKind.LanePacket)
            {
                // late media is no use, and never repeated
                if (envelope.Sequence <= this.lastLive)
                    return true;
                this.lastLive = envelope.Sequence;
                ready.Add(message);
            }
            else if (envelope.Sequence >= this.next)
            {
                if (this.early.Count >= MaxEarly && envelope.Sequence != this.next)
                    return false;
                this.early.TryAdd(envelope.Sequence, message);
                while (this.early.Remove(this.next, out var following))
                {
                    ready.Add(following);
                    this.next++;
                }
            }
        }
        foreach (var x in ready)
            this.Lanes.Received(x);
        return true;
    }


    public void Close(Exception reason)
    {
        if (Interlocked.Exchange(ref this.closed, 1) == 1)
            return;
        this.closing.Cancel();
        this.Lanes.Close(reason);
    }


    public void Dispose()
    {
        this.Close(new HubDisconnectedException("The call has ended"));
        this.keys.Dispose();
    }
}
