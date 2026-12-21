using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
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
/// What a connection takes in as files from the other side
/// </summary>
/// <param name="MaxFileSize">The largest file accepted, by its declared size - null for no limit</param>
/// <param name="MaxOpenFiles">How many files may be arriving at once</param>
/// <param name="Accept">Whether a file (name, declared size) is wanted at all - null takes any</param>
internal sealed record WebSocketFileLimits(long? MaxFileSize, int MaxOpenFiles, Func<string, long, bool>? Accept)
{
    public const int DefaultMaxOpenFiles = 16;

    public static WebSocketFileLimits Default { get; } = new(null, DefaultMaxOpenFiles, null);
}


/// <summary>
/// The peer link over one WebSocket: the same hub session as Multipeer and Nearby (<see cref="PeerHostSession"/> on the
/// host, PeerHubTransport on the client), with files streamed in chunks beside the messages.
/// <code>
/// [1][message]                                   a peer-link message
/// [2][u16 name length][name][i64 size]           a file starts
/// [3][u16 name length][name][bytes]              the next part of it
/// [4][u16 name length][name]                     it is complete
/// [5][u16 name length][name][reason]             the sender gave up on it
/// [6]([varint length][frame])*                   several frames in one
/// [7]                                            the answer to a frame that asked for one
/// [8][lane][bytes]                               part of a large peer-link message
/// [9][lane][bytes]                               its last part
/// </code>
/// A first byte with its top bit set asks the other side to answer as soon as it has read the frame - how a sender knows
/// what is still on the wire (<see cref="FlightWindow"/>).
/// <para>
/// One loop sends, from the lanes of a <see cref="PeerSendQueue"/>. Large messages and files go in parts, so a small message
/// never waits for a big one of another lane.
/// </para>
/// <para>
/// A frame that can't be read closes the connection. A file that isn't wanted, is larger than allowed, is one too many
/// at once, or runs past its declared size is refused: its temp file is dropped, the receiving side hears it failed and
/// the rest of its parts are ignored.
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
    const byte KindFileStart = 2;
    const byte KindFileChunk = 3;
    const byte KindFileEnd = 4;
    const byte KindFileFailed = 5;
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
    readonly WebSocketFileLimits fileLimits;
    readonly int maxMessageSize;
    readonly PeerSendQueue outgoing;
    // what the frame being sent holds - only the send loop touches these
    readonly PooledBuffer frame = new(MaxFrameSize);
    readonly List<TaskCompletionSource> frameFiles = new();
    readonly OutgoingMessage?[] parts = new OutgoingMessage?[(int)PeerSendQueue.Lane.Live + 1];
    readonly Func<PeerSendQueue.Lane, bool> isPartway;
    bool partsNext;
    // large messages arriving, by lane - only the receive loop touches these
    readonly MemoryStream?[] arriving = new MemoryStream?[(int)PeerSendQueue.Lane.Live + 1];
    volatile bool answer;
    volatile bool abandoned;
    // sending and receiving stop separately: a closing connection sends what it has queued and its close frame before it
    // stops reading - cancelling a ClientWebSocket's receive aborts the socket
    readonly CancellationTokenSource sending = new();
    readonly CancellationTokenSource receiving = new();
    readonly TaskCompletionSource sendStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource shutDown = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Dictionary<string, IncomingFile> incoming = new(StringComparer.Ordinal);
    readonly object roomGate = new();
    TaskCompletionSource room = new(TaskCreationOptions.RunContinuationsAsynchronously);
    bool sendDone;
    int disposed;


    /// <param name="maxMessageSize">The largest message taken in, once its parts are put together</param>
    /// <param name="maxQueuedBytes">How much may wait to be sent before <see cref="Send(byte[])"/> refuses more</param>
    public WebSocketPeerConnection(
        string remoteName,
        IWebSocketFrames socket,
        ILogger? logger,
        WebSocketFileLimits? fileLimits = null,
        int maxMessageSize = DefaultMaxMessageSize,
        long maxQueuedBytes = PeerSendQueue.DefaultMaxQueuedBytes,
        bool isEncrypted = false
    )
    {
        this.IsEncrypted = isEncrypted;
        this.maxMessageSize = maxMessageSize;
        this.outgoing = new PeerSendQueue(maxQueuedBytes);
        this.isPartway = lane => this.parts[(int)lane] != null;
        this.RemoteName = remoteName;
        this.socket = socket;
        this.logger = logger;
        this.fileLimits = fileLimits ?? WebSocketFileLimits.Default;
        HubDiagnostics.Track(this);
        this.Completion = Task.WhenAll(Task.Run(this.SendLoop), Task.Run(this.ReceiveLoop), this.shutDown.Task);
    }


    public override string RemoteName { get; }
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

    /// <summary>
    /// Files arriving right now
    /// </summary>
    internal int IncomingFileCount
    {
        get
        {
            lock (this.incoming)
                return this.incoming.Count;
        }
    }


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


    public override async Task SendFile(string path, string name, Action<double>? progress, CancellationToken cancellationToken)
    {
        await using var file = File.OpenRead(path);
        var size = file.Length;
        var start = Header(KindFileStart, name, 8);
        BinaryPrimitives.WriteInt64BigEndian(start.AsSpan(start.Length - 8), size);

        try
        {
            // inside: a start that is queued when the caller gives up still goes out, so the other side must hear it failed
            await this.SendAndWait(start, cancellationToken).ConfigureAwait(false);

            var buffer = new byte[FileChunkSize];
            long sent = 0;
            int read;
            while ((read = await file.ReadAsync(buffer.AsMemory(0, this.PartSize(FileChunkSize)), cancellationToken).ConfigureAwait(false)) > 0)
            {
                var chunk = Header(KindFileChunk, name, read);
                buffer.AsSpan(0, read).CopyTo(chunk.AsSpan(chunk.Length - read));
                await this.SendAndWait(chunk, cancellationToken).ConfigureAwait(false);
                sent += read;
                progress?.Invoke(size == 0 ? 1 : (double)sent / size);
            }
            await this.SendAndWait(Header(KindFileEnd, name, 0), CancellationToken.None).ConfigureAwait(false);
            progress?.Invoke(1);
        }
        catch (Exception ex) when (!this.IsClosed)
        {
            var reason = Encoding.UTF8.GetBytes(ex.Message);
            var failed = Header(KindFileFailed, name, reason.Length);
            reason.CopyTo(failed.AsSpan(failed.Length - reason.Length));
            this.outgoing.TryAddFile(failed, null);
            throw;
        }
    }


    async Task SendAndWait(byte[] frame, CancellationToken cancellationToken)
    {
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!this.outgoing.TryAddFile(frame, sent))
            throw new HubDisconnectedException("The connection has closed");

        await sent.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }


    static byte[] Header(byte kind, string name, int extra)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name);
        var frame = new byte[1 + 2 + nameBytes.Length + extra];
        frame[0] = kind;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(1), (ushort)nameBytes.Length);
        nameBytes.CopyTo(frame, 3);
        return frame;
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
                    foreach (var sent in this.frameFiles)
                        sent.TrySetResult();
                    this.frameFiles.Clear();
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
            foreach (var sent in this.frameFiles.Concat(this.parts.Select(x => x?.Sent)))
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
        var probe = !added && flight.NeedsProbe;
        if (count == 0 && !probe)
        {
            frame = default;
            // an abandoned message still has to be counted out
            if (released > 0)
                this.Drained(released);
            return false;
        }

        var start = count == 1 ? firstAt : 0;
        if (flight.Sending(this.frame.Length - start, hasState, probe, Stopwatch.GetTimestamp()))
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
        // the old file transfers', a whole frame each
        var isFile = item.Lane == PeerSendQueue.Lane.Files && item.IsRaw;
        if (!isFile && size > limit)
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

        // a file's frame has its own kind already
        var at = this.BeginFrame(isFile ? size : size + 1);
        firstAt = count++ == 0 ? at : firstAt;
        if (!isFile)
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
            this.frameFiles.Add(item.Sent);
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
                        this.frameFiles.Add(message.Sent);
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

        if (frame.Length < 3)
            return this.Malformed(frame[0], "is too short for a file name");

        var nameLength = BinaryPrimitives.ReadUInt16BigEndian(frame[1..]);
        if (frame.Length < 3 + nameLength)
            return this.Malformed(frame[0], "is shorter than its file name");

        var name = Encoding.UTF8.GetString(frame.Slice(3, nameLength));
        var body = data[(3 + nameLength)..];

        switch (frame[0])
        {
            case KindFileStart:
                if (body.Length != 8)
                    return this.Malformed(frame[0], "has no file size");

                var size = BinaryPrimitives.ReadInt64BigEndian(body.Span);
                if (size < 0)
                    return this.Malformed(frame[0], "has a negative file size");

                this.StartFile(name, size);
                return true;

            case KindFileChunk:
                this.WriteFile(name, body);
                return true;

            case KindFileEnd:
                this.EndFile(name);
                return true;

            case KindFileFailed:
                IncomingFile? failed;
                lock (this.incoming)
                    this.incoming.Remove(name, out failed);

                failed?.Abandon();
                this.RaiseFileReceived(name, null, new HubException($"The file transfer failed: {Encoding.UTF8.GetString(body.Span)}"));
                return true;

            default:
                this.logger?.LogDebug("Ignoring WebSocket frame kind {Kind} from {Peer}", frame[0], this.RemoteName);
                return true;
        }
    }


    bool Malformed(byte kind, string problem)
    {
        this.logger?.LogWarning("Closing the WebSocket from {Peer}: a frame of kind {Kind} {Problem}", this.RemoteName, kind, problem);
        return false;
    }


    void StartFile(string name, long size)
    {
        string? refusal = null;
        if (this.fileLimits.Accept is { } accept && !accept(name, size))
            refusal = "The file was not expected";
        else if (this.fileLimits.MaxFileSize is { } max && size > max)
            refusal = $"Files are limited to {max} bytes";

        lock (this.incoming)
        {
            // the same name again starts it over
            if (this.incoming.Remove(name, out var replaced))
                replaced.Abandon();

            if (refusal == null && this.incoming.Count >= this.fileLimits.MaxOpenFiles)
                refusal = $"At most {this.fileLimits.MaxOpenFiles} files may arrive at once";

            if (refusal == null)
                refusal = this.CreateFile(name, size);
        }

        if (refusal == null)
        {
            this.RaiseFileProgress(name, 0);
        }
        else
        {
            this.logger?.LogInformation("Refused file {Name} ({Size} bytes) from {Peer}: {Reason}", name, size, this.RemoteName, refusal);
            this.RaiseFileReceived(name, null, new HubException(refusal));
        }
    }


    // the other side is told this - the details can hold paths, and stay in the log
    const string NotStored = "The file could not be stored";


    // under the incoming lock
    string? CreateFile(string name, long size)
    {
        var path = Path.Combine(Path.GetTempPath(), "uhubs-ws-" + Guid.NewGuid().ToString("N"));
        try
        {
            this.incoming[name] = new IncomingFile(path, size, File.Create(path));
            return null;
        }
        catch (Exception ex)
        {
            this.logger?.LogWarning(ex, "Could not create a temp file for {Name}", name);
            return NotStored;
        }
    }


    void WriteFile(string name, ReadOnlyMemory<byte> body)
    {
        IncomingFile? file;
        lock (this.incoming)
            this.incoming.TryGetValue(name, out file);

        // refused, failed or finished - its late parts go nowhere
        if (file == null)
            return;

        string? refusal = null;
        if (file.Received + body.Length > file.Size)
        {
            refusal = $"The file ran past its declared {file.Size} bytes";
        }
        else
        {
            try
            {
                file.Stream.Write(body.Span);
                file.Received += body.Length;
            }
            catch (Exception ex)
            {
                this.logger?.LogWarning(ex, "Could not store {Name}", name);
                refusal = NotStored;
            }
        }

        if (refusal == null)
        {
            this.RaiseFileProgress(name, file.Size == 0 ? 1 : (double)file.Received / file.Size);
            return;
        }

        this.Drop(name, file, refusal);
    }


    void EndFile(string name)
    {
        IncomingFile? done;
        lock (this.incoming)
        {
            this.incoming.TryGetValue(name, out done);
            if (done != null && done.Received == done.Size)
                this.incoming.Remove(name);
        }

        if (done == null)
            return;

        if (done.Received != done.Size)
        {
            this.Drop(name, done, $"Expected {done.Size} bytes but received {done.Received}");
            return;
        }

        try
        {
            done.Stream.Dispose();
            this.RaiseFileReceived(name, done.Path, null);
        }
        catch (Exception ex)
        {
            done.Abandon();
            this.logger?.LogWarning(ex, "Could not store {Name}", name);
            this.RaiseFileReceived(name, null, new HubException(NotStored));
        }
    }


    void Drop(string name, IncomingFile file, string reason)
    {
        lock (this.incoming)
        {
            // only this transfer - a start under the same name since then is another one
            if (this.incoming.TryGetValue(name, out var current) && ReferenceEquals(current, file))
                this.incoming.Remove(name);
        }

        file.Abandon();
        this.logger?.LogInformation("Dropped file {Name} from {Peer}: {Reason}", name, this.RemoteName, reason);
        this.RaiseFileReceived(name, null, new HubException(reason));
    }


    public override void Dispose()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) == 1)
            return;

        // nothing more is queued - what already is still goes out, ahead of the close frame
        this.outgoing.Complete();

        List<IncomingFile> partial;
        lock (this.incoming)
        {
            partial = this.incoming.Values.ToList();
            this.incoming.Clear();
        }
        foreach (var file in partial)
            file.Abandon();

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


    sealed class IncomingFile(string path, long size, FileStream stream)
    {
        public string Path => path;
        public long Size => size;
        public FileStream Stream => stream;
        public long Received { get; set; }

        public void Abandon()
        {
            try
            {
                stream.Dispose();
                File.Delete(path);
            }
            catch
            {
                // a temp file - nothing more to do
            }
        }
    }
}
