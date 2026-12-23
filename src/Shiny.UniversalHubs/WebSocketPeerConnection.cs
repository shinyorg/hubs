using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs;

/// <summary>
/// A message pipe under <see cref="WebSocketPeerConnection"/> - one WebSocket as either side sees it (the host's server
/// socket or the client's ClientWebSocket), or one channel of the Bluetooth L2CAP link
/// </summary>
internal interface IWebSocketFrames
{
    /// <summary>
    /// Sends one binary message
    /// </summary>
    ValueTask Send(ReadOnlyMemory<byte> message, CancellationToken cancellationToken);

    /// <summary>
    /// The next binary message, or null once the socket has closed
    /// </summary>
    ValueTask<byte[]?> Receive(CancellationToken cancellationToken);

    /// <summary>
    /// Sends the close frame and lets the socket go
    /// </summary>
    ValueTask Close(CancellationToken cancellationToken);
}


/// <summary>
/// How a client tells a link that died without a word from a quiet one: anything the other side sends shows it is there;
/// after <paramref name="Interval"/> with nothing, the link sends a frame that asks for an answer, and with nothing by
/// <paramref name="Timeout"/> after that it is given up
/// </summary>
internal readonly record struct PeerLiveness(TimeSpan Interval, TimeSpan Timeout);


/// <summary>
/// The peer link over one WebSocket: the same hub session as Multipeer and Nearby (<see cref="PeerHostSession"/> on the
/// host, PeerHubTransport on the client).
/// <code>
/// [1][message]                                   a peer-link message
/// [2] - [5]                                      the old file transfers' - never reuse them
/// [6]([varint length][frame])*                   several frames in one
/// [7]                                            the answer to a frame that asked for one
/// [8][lane][bytes]                               part of a large peer-link message
/// [9][lane][bytes]                               its last part
/// </code>
/// A first byte with its top bit set asks the other side to answer as soon as it has read the frame - how a sender knows
/// what is still on the wire (<see cref="FlightWindow"/>).
/// <para>
/// One loop sends, from the lanes of a <see cref="PeerSendQueue"/>. Large messages go in parts, so a small message never
/// waits for a big one of another lane.
/// </para>
/// <para>
/// A frame that can't be read closes the connection.
/// </para>
/// </summary>
internal sealed class WebSocketPeerConnection : PeerConnectionBase, IHoldsSends
{
    public void HoldSends() => this.outgoing.Hold();
    public void ReleaseSends() => this.outgoing.Release();

    internal const int FileChunkSize = 32 * 1024;

    /// <summary>
    /// How much may be queued and not yet sent before <see cref="WaitForRoom"/> holds a producer back - enough to keep the
    /// link busy, little enough that a call's reply never waits long behind a stream (under a second at Bluetooth speed)
    /// </summary>
    internal const int SendHighWater = 16 * 1024;

    /// <summary>
    /// How long a closing connection gets to send what it has queued, and then its close frame
    /// </summary>
    internal static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(2);

    const byte KindMessage = 1;
    // 2 to 5 were the old file transfers: never reuse them (an older peer may still send them, and they are ignored)
    const byte KindBatch = 6;
    const byte KindAnswer = 7;
    const byte KindPart = 8;
    const byte KindLastPart = 9;
    const byte AsksForAnswer = 0x80;

    /// <summary>
    /// How much goes out in one frame, and how large a message may be before it is sent in parts - less on a slow link
    /// </summary>
    internal const int MaxFrameSize = 16 * 1024;
    const int MinFrameSize = 1024;

    internal const int DefaultMaxMessageSize = 4 * 1024 * 1024;

    readonly IWebSocketFrames socket;
    readonly ILogger? logger;
    readonly int maxMessageSize;
    readonly PeerSendQueue outgoing;
    // what the frame being sent holds - only the send loop touches these
    readonly PooledBuffer frame = new(MaxFrameSize);
    // told once the frame being sent has gone
    readonly List<TaskCompletionSource> frameSent = new();
    readonly OutgoingMessage?[] parts = new OutgoingMessage?[(int)PeerSendQueue.Lane.Live + 1];
    readonly Func<PeerSendQueue.Lane, bool> isPartway;
    bool partsNext;
    // large messages arriving, by lane - only the receive loop touches these
    readonly MemoryStream?[] arriving = new MemoryStream?[(int)PeerSendQueue.Lane.Live + 1];
    volatile bool answer;
    volatile bool abandoned;
    // liveness: when anything last arrived, and whether the watch wants a frame out that asks for an answer
    long lastHeard = Stopwatch.GetTimestamp();
    volatile bool probeWanted;
    // when the probe the watch asked for went out - 0 until the send loop has sent it
    long probeSentAt;
    // sending and receiving stop separately: a closing connection sends what it has queued and its close frame before it
    // stops reading - cancelling a ClientWebSocket's receive aborts the socket
    readonly CancellationTokenSource sending = new();
    readonly CancellationTokenSource receiving = new();
    readonly TaskCompletionSource sendStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource shutDown = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly object roomGate = new();
    TaskCompletionSource room = new(TaskCreationOptions.RunContinuationsAsynchronously);
    bool sendDone;
    int disposed;


    /// <param name="maxMessageSize">The largest message taken in, once its parts are put together</param>
    /// <param name="maxQueuedBytes">How much may wait to be sent before <see cref="Send(byte[])"/> refuses more</param>
    /// <param name="metrics">Where its queue is measured - the shared instruments when null</param>
    /// <param name="liveness">Gives the link up when the other side goes silent - null to rely on the socket alone</param>
    public WebSocketPeerConnection(
        string remoteName,
        IWebSocketFrames socket,
        ILogger? logger,
        int maxMessageSize = DefaultMaxMessageSize,
        long maxQueuedBytes = PeerSendQueue.DefaultMaxQueuedBytes,
        bool isEncrypted = false,
        HubMetrics? metrics = null,
        PeerLiveness? liveness = null
    )
    {
        this.Metrics = metrics ??= HubMetrics.Shared;
        this.IsEncrypted = isEncrypted;
        this.maxMessageSize = maxMessageSize;
        this.outgoing = new PeerSendQueue(maxQueuedBytes) { Metrics = metrics };
        this.isPartway = lane => this.parts[(int)lane] != null;
        this.RemoteName = remoteName;
        this.socket = socket;
        this.logger = logger;
        metrics.Track(this);
        this.Completion = Task.WhenAll(Task.Run(this.SendLoop), Task.Run(this.ReceiveLoop), this.shutDown.Task);
        if (liveness is { } watch)
            _ = Task.Run(() => this.Watch(watch));
    }


    public override string RemoteName { get; }

    /// <summary>
    /// Where this link is measured - a link inside it (pairing) is measured there too
    /// </summary>
    internal HubMetrics Metrics { get; }
    public override bool IsEncrypted { get; }
    public override PairedDevice? Device => this.device;
    PairedDevice? device;

    /// <summary>
    /// Says which paired device this secure link is to - before anything uses it
    /// </summary>
    public void SetDevice(PairedDevice paired) => this.device = paired;
    public override int MaxMessageSize => this.maxMessageSize;

    /// <summary>
    /// Completes once both directions have stopped and the socket is closed - the host keeps its request open until then
    /// </summary>
    public Task Completion { get; }

    public override void Send(byte[] message)
    {
        if (this.IsClosed || !this.outgoing.TryAddEncoded(message))
            throw new HubDisconnectedException("The connection has closed");
    }


    public override void Send(in PeerSend message)
    {
        if (this.IsClosed || !this.outgoing.TryAdd(message))
            throw new HubDisconnectedException("The connection has closed");
    }


    public override HubLaneSettings Lanes { get; } = new(FileChunkSize, 512 * 1024);


    public override ValueTask SendLane(PeerSend message)
    {
        if (message.Lane == HubLaneClass.Ordered)
            return this.SendOrdered(message);

        if (message.Lane == HubLaneClass.Control)
        {
            if (this.IsClosed || !this.outgoing.TryAddControl(message))
                throw new HubDisconnectedException("The connection has closed");
            return ValueTask.CompletedTask;
        }

        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (this.IsClosed || !this.outgoing.TryAddLane(message, sent))
            throw new HubDisconnectedException("The connection has closed");
        return new ValueTask(sent.Task);
    }


    async ValueTask SendOrdered(PeerSend message)
    {
        await this.WaitForRoom(CancellationToken.None).ConfigureAwait(false);
        // the queue holds on to it, and the sender doesn't wait for that
        this.Send(message with { Payload = message.Payload.ToArray() });
    }


    public override void Abandon()
    {
        this.abandoned = true;
        this.outgoing.Clear();
    }


    /// <summary>
    /// Bytes of messages queued and not yet handed to the socket
    /// </summary>
    internal long QueuedBytes => this.outgoing.QueuedBytes;


    public override async ValueTask WaitForRoom(CancellationToken cancellationToken)
    {
        while (this.IsFull())
        {
            Task wait;
            lock (this.roomGate)
            {
                if (this.room.Task.IsCompleted)
                    this.room = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                wait = this.room.Task;
            }

            // checked again once armed: a drain between the first check and arming would otherwise be missed
            if (this.IsFull())
                await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }


    // a connection that stopped sending holds nobody back - its Send throws instead
    bool IsFull() => !Volatile.Read(ref this.sendDone) && this.QueuedBytes > SendHighWater;


    void Drained(long bytes)
    {
        if (this.outgoing.Release(bytes) > SendHighWater)
            return;

        TaskCompletionSource waiting;
        lock (this.roomGate)
            waiting = this.room;
        waiting.TrySetResult();
    }


    async Task SendLoop()
    {
        try
        {
            // runs until the queue is complete and empty - a closing connection still sends what was queued before it
            var open = true;
            while (open)
            {
                this.sending.Token.ThrowIfCancellationRequested();
                if (this.FillFrame(out var frame, out var released))
                {
                    await this.socket.Send(frame, this.sending.Token).ConfigureAwait(false);
                    foreach (var sent in this.frameSent)
                        sent.TrySetResult();
                    this.frameSent.Clear();
                    if (released > 0)
                        this.Drained(released);
                }
                else
                {
                    open = !this.outgoing.IsFinished;
                    if (open)
                        await this.outgoing.Wait().ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            this.logger?.LogDebug(ex, "WebSocket send to {Peer} stopped", this.RemoteName);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            // anything still waiting will never go out
            this.outgoing.Complete();
            this.outgoing.Clear();
            foreach (var sent in this.frameSent.Concat(this.parts.Select(x => x?.Sent)))
                sent?.TrySetException(new HubDisconnectedException("The connection has closed"));
            this.frame.Dispose();

            Volatile.Write(ref this.sendDone, true);
            lock (this.roomGate)
                this.room.TrySetResult();

            this.sendStopped.TrySetResult();
            this.Dispose();
        }
    }


    // a slow link gets small pieces, so something more urgent is never far behind one
    int PartSize(int max) => Math.Clamp(this.outgoing.Flight.Window / 4, MinFrameSize, max);


    /// <summary>
    /// Puts the next frame together from what may go out now - false when there is nothing.
    /// <paramref name="released"/> is how much of the queue it finishes.
    /// </summary>
    bool FillFrame(out ReadOnlyMemory<byte> frame, out long released)
    {
        released = 0;
        if (this.abandoned)
        {
            this.abandoned = false;
            for (var i = 0; i < this.parts.Length; i++)
            {
                released += this.parts[i]?.Queued ?? 0;
                this.parts[i]?.Sent?.TrySetException(new HubDisconnectedException("The connection has closed"));
                this.parts[i] = null;
            }
        }

        // a batch, until it turns out to hold only one frame
        this.frame.Clear();
        this.Append(KindBatch);
        var count = 0;
        var firstAt = 0;
        if (this.answer)
        {
            this.answer = false;
            firstAt = this.BeginFrame(1);
            this.Append(KindAnswer);
            count++;
        }

        // a large message on its way and the other lanes take turns
        var limit = this.PartSize(MaxFrameSize);
        var hasState = false;
        var added = this.partsNext && this.AppendPart(limit, ref count, ref firstAt, ref hasState, ref released);
        this.partsNext = !added;
        if (!added)
        {
            var more = true;
            while (more)
            {
                int? room = count == 0 ? null : Math.Max(0, limit - this.frame.Length);
                more = this.outgoing.TryTake(room, this.isPartway, out var item);
                if (more)
                {
                    hasState |= item.Lane == PeerSendQueue.Lane.State;
                    more = this.AppendItem(item, limit, ref count, ref firstAt, ref released);
                    added = true;
                }
            }
            if (!added)
                added = this.AppendPart(limit, ref count, ref firstAt, ref hasState, ref released);
        }

        var flight = this.outgoing.Flight;
        // the liveness watch asks for an answer - on its own frame when there is nothing else to send
        var wanted = this.probeWanted;
        if (wanted)
        {
            this.probeWanted = false;
            Volatile.Write(ref this.probeSentAt, Stopwatch.GetTimestamp());
        }
        var probe = !added && (flight.NeedsProbe || wanted);
        if (count == 0 && !probe)
        {
            frame = default;
            // an abandoned message still has to be counted out
            if (released > 0)
                this.Drained(released);
            return false;
        }

        var start = count == 1 ? firstAt : 0;
        if (flight.Sending(this.frame.Length - start, hasState, probe || wanted, Stopwatch.GetTimestamp()))
            this.frame.Written[start] |= AsksForAnswer;
        frame = this.frame.WrittenMemory[start..];
        return true;
    }


    void Append(byte value)
    {
        this.frame.GetSpan(1)[0] = value;
        this.frame.Advance(1);
    }


    /// <summary>
    /// Writes a frame's length within the batch - returns where the frame itself starts
    /// </summary>
    int BeginFrame(int length)
    {
        this.frame.Advance(VarInt.Write(this.frame.GetSpan(VarInt.MaxSize), (uint)length));
        return this.frame.Length;
    }


    /// <summary>
    /// Adds a queued item - false when the frame is done: a large message starts, and goes in parts
    /// </summary>
    bool AppendItem(in PeerSendQueue.Item item, int limit, ref int count, ref int firstAt, ref long released)
    {
        var size = item.Size;
        if (size > limit)
        {
            this.parts[(int)item.Lane] = new OutgoingMessage(
                item.IsRaw ? item.Raw : PeerProtocol.Encode(item.Message),
                item.Lane == PeerSendQueue.Lane.Messages ? size : 0,
                item.Sent
            );
            this.partsNext = true;
            var hasState = false;
            this.AppendPart(limit, ref count, ref firstAt, ref hasState, ref released);
            return false;
        }

        var at = this.BeginFrame(size + 1);
        firstAt = count++ == 0 ? at : firstAt;
        this.Append(KindMessage);

        var output = this.frame.GetSpan(size)[..size];
        if (item.IsRaw)
            item.Raw.Span.CopyTo(output);
        else
            PeerProtocol.Write(item.Message, output);
        this.frame.Advance(size);

        if (item.Lane == PeerSendQueue.Lane.Messages)
            released += size;
        if (item.Sent != null)
            this.frameSent.Add(item.Sent);
        return true;
    }


    /// <summary>
    /// Adds the next part of a large message, when one is on its way and may go on
    /// </summary>
    bool AppendPart(int limit, ref int count, ref int firstAt, ref bool hasState, ref long released)
    {
        for (var i = 0; i < this.parts.Length; i++)
        {
            if (this.parts[i] is { } message && this.outgoing.MayContinue((PeerSendQueue.Lane)i))
            {
                var length = Math.Min(limit, message.Left);
                var at = this.BeginFrame(length + 2);
                firstAt = count++ == 0 ? at : firstAt;
                this.Append(length == message.Left ? KindLastPart : KindPart);
                this.Append((byte)i);
                message.Bytes.Span.Slice(message.Position, length).CopyTo(this.frame.GetSpan(length));
                this.frame.Advance(length);
                message.Position += length;
                hasState |= i == (int)PeerSendQueue.Lane.State;
                if (message.Left == 0)
                {
                    this.parts[i] = null;
                    released += message.Queued;
                    if (message.Sent != null)
                        this.frameSent.Add(message.Sent);
                }
                return true;
            }
        }
        return false;
    }


    /// <param name="queued">What it counts for in the queue until it has gone</param>
    /// <param name="sent">Told once all of it has gone</param>
    sealed class OutgoingMessage(ReadOnlyMemory<byte> bytes, int queued, TaskCompletionSource? sent)
    {
        public ReadOnlyMemory<byte> Bytes => bytes;
        public int Queued => queued;
        public TaskCompletionSource? Sent => sent;
        public int Position { get; set; }
        public int Left => bytes.Length - this.Position;
    }


    async Task ReceiveLoop()
    {
        try
        {
            var open = true;
            while (open && !this.receiving.IsCancellationRequested)
            {
                var frame = await this.socket.Receive(this.receiving.Token).ConfigureAwait(false);
                // any frame shows the other side is there - a busy link needs no answer to prove it
                Volatile.Write(ref this.lastHeard, Stopwatch.GetTimestamp());
                open = frame is { Length: > 0 } && this.Read(frame);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            this.logger?.LogDebug(ex, "WebSocket receive from {Peer} stopped", this.RemoteName);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            this.Dispose();
        }
    }


    /// <summary>
    /// Takes in what arrived as one - false when it can't be read, which ends the connection
    /// </summary>
    bool Read(byte[] data)
    {
        if ((data[0] & AsksForAnswer) != 0)
        {
            data[0] &= AsksForAnswer - 1;
            // before the frame is handled: the answer is about the link, not about how long a handler takes
            this.answer = true;
            this.outgoing.Wake();
        }
        if (data[0] != KindBatch)
            return this.Dispatch(data);

        var at = 1;
        var readable = true;
        while (readable && at < data.Length)
        {
            readable = VarInt.TryRead(data, ref at, out var length)
                && length > 0
                && length <= (uint)(data.Length - at)
                && data[at] != KindBatch;
            if (!readable)
                return this.Malformed(KindBatch, "holds a frame that can't be read");

            readable = this.Dispatch(data.AsMemory(at, (int)length));
            at += (int)length;
        }
        return readable;
    }


    /// <summary>
    /// Adds a part to the large message its lane is receiving
    /// </summary>
    bool TakePart(ReadOnlyMemory<byte> frame, bool isLast)
    {
        if (frame.Length < 2 || frame.Span[1] >= this.arriving.Length)
            return this.Malformed(frame.Span[0], "has no lane");

        var lane = frame.Span[1];
        var message = this.arriving[lane] ??= new MemoryStream();
        if (message.Length + frame.Length - 2 > this.maxMessageSize)
            return this.Malformed(frame.Span[0], $"makes a message over {this.maxMessageSize} bytes");

        message.Write(frame.Span[2..]);
        if (isLast)
        {
            this.arriving[lane] = null;
            this.RaiseReceived(message.GetBuffer().AsMemory(0, (int)message.Length));
        }
        return true;
    }


    bool Dispatch(ReadOnlyMemory<byte> data)
    {
        var frame = data.Span;
        switch (frame[0])
        {
            case KindMessage:
                this.RaiseReceived(data[1..]);
                return true;

            case KindAnswer:
                this.outgoing.Flight.Answered(Stopwatch.GetTimestamp());
                this.outgoing.Wake();
                return true;

            case KindPart:
            case KindLastPart:
                return this.TakePart(data, frame[0] == KindLastPart);
        }

        this.logger?.LogDebug("Ignoring WebSocket frame kind {Kind} from {Peer}", frame[0], this.RemoteName);
        return true;
    }


    bool Malformed(byte kind, string problem)
    {
        this.logger?.LogWarning("Closing the WebSocket from {Peer}: a frame of kind {Kind} {Problem}", this.RemoteName, kind, problem);
        return false;
    }


    /// <summary>
    /// Asks for an answer once the link has been quiet for the interval, and gives it up when nothing at all has come by
    /// the timeout after the ask went out. The deadline runs from the probe, not from the last arrival, so a tick that
    /// comes late (a throttled browser tab, a suspended app) only sends the probe sooner rather than giving up a link it
    /// never asked. A probe that can't go out (a send stuck on a dead socket) gets the interval on top.
    /// </summary>
    async Task Watch(PeerLiveness liveness)
    {
        var quiet = ToStopwatch(liveness.Interval);
        var timeout = ToStopwatch(liveness.Timeout);
        var tick = TimeSpan.FromTicks(Math.Max(TimeSpan.FromMilliseconds(20).Ticks, Math.Min(liveness.Interval.Ticks, liveness.Timeout.Ticks) / 4));
        // the arrival a probe went out after (one probe per quiet spell), and when it was asked for
        var probedAfter = -1L;
        var askedAt = 0L;
        try
        {
            using var timer = new PeriodicTimer(tick);
            var watching = true;
            while (watching && await timer.WaitForNextTickAsync(this.receiving.Token).ConfigureAwait(false))
            {
                var heard = Volatile.Read(ref this.lastHeard);
                var now = Stopwatch.GetTimestamp();
                watching = !this.IsClosed;
                if (watching && probedAfter == heard)
                {
                    // asked, and nothing since
                    var sentAt = Volatile.Read(ref this.probeSentAt);
                    var overdue = sentAt != 0 ? now - sentAt >= timeout : now - askedAt >= quiet + timeout;
                    if (overdue)
                    {
                        this.logger?.LogInformation("No answer from {Peer} in {Seconds:0.#} seconds - giving the link up", this.RemoteName, Stopwatch.GetElapsedTime(heard).TotalSeconds);
                        watching = false;
                        this.Dispose();
                    }
                }
                else if (watching && now - heard >= quiet)
                {
                    probedAfter = heard;
                    askedAt = now;
                    Volatile.Write(ref this.probeSentAt, 0);
                    this.probeWanted = true;
                    this.outgoing.Wake();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // the link is closed
        }
        catch (Exception ex)
        {
            this.logger?.LogDebug(ex, "Watching {Peer} stopped", this.RemoteName);
        }
    }


    static long ToStopwatch(TimeSpan span) => (long)(span.TotalSeconds * Stopwatch.Frequency);


    public override void Dispose()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) == 1)
            return;

        // nothing more is queued - what already is still goes out, ahead of the close frame
        this.outgoing.Complete();

        this.RaiseClosed();
        _ = Task.Run(this.Shutdown);
    }


    async Task Shutdown()
    {
        try
        {
            await this.sendStopped.Task.WaitAsync(CloseTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            this.logger?.LogDebug("WebSocket to {Peer} did not drain in time", this.RemoteName);
        }
        this.sending.Cancel();
        this.outgoing.Wake();

        try
        {
            using var timeout = new CancellationTokenSource(CloseTimeout);
            await this.socket.Close(timeout.Token).AsTask().WaitAsync(CloseTimeout).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.logger?.LogDebug(ex, "WebSocket to {Peer} did not close cleanly", this.RemoteName);
        }
        finally
        {
            this.receiving.Cancel();
            this.shutDown.TrySetResult();
        }
    }
}
