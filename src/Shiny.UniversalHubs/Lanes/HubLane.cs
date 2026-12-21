using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;

namespace Shiny.UniversalHubs;

internal enum HubLaneKind
{
    File,
    Media,
    Stream
}


/// <summary>
/// One lane: bytes each way, never more than the receiver said it takes. A file or stream only uses one direction, media
/// both.
/// </summary>
/// <param name="incoming">The other side opened it</param>
internal sealed class HubLane(HubLanes lanes, uint id, HubLaneKind kind, bool resumable, bool incoming)
{
    readonly object gate = new();
    readonly AsyncSignal senderSignal = new();
    readonly AsyncSignal readerSignal = new();
    readonly Queue<ReadOnlyMemory<byte>> inbox = new();
    readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // sending
    long sent;
    // sent, and what is being sent: the receiver may have it before this side knows it left
    long reach;
    long limit;
    int epoch;
    bool mustResume;
    bool endSent;
    bool stopped;

    // receiving
    long received;
    long consumed;
    long granted;
    bool accepts;
    bool remoteEnded;

    Exception? failure;
    bool over;
    bool claimed;
    bool taken;
    long lastActive = Stopwatch.GetTimestamp();


    public uint Id => id;
    public HubLaneKind Kind => kind;
    public bool Resumable => resumable;
    public bool Incoming => incoming;
    public HubLanes Owner => lanes;

    /// <summary>
    /// The most this side takes in all - past it the lane fails. Set before <see cref="Accept"/>.
    /// </summary>
    public long? MaxBytes { get; set; }

    /// <summary>
    /// Messages may go missing on the way, so neither side counts them
    /// </summary>
    public bool IsLossy { get; set; }

    /// <summary>
    /// Takes each message as it arrives, instead of <see cref="Read"/>. Must not wait. Set before <see cref="Accept"/>.
    /// </summary>
    public Action<ReadOnlyMemory<byte>>? Sink { get; set; }

    /// <summary>
    /// The largest packet the other side takes, once it said so
    /// </summary>
    public Action<int>? PacketLimit { get; set; }

    /// <summary>
    /// Completes when the lane is over, whichever way: never faulted, <see cref="Failure"/> says why
    /// </summary>
    public Task Ended => this.ended.Task;

    public Exception? Failure
    {
        get
        {
            lock (this.gate)
                return this.failure;
        }
    }

    public bool IsOver
    {
        get
        {
            lock (this.gate)
                return this.over;
        }
    }

    /// <summary>
    /// The other side said it needs nothing more
    /// </summary>
    public bool IsStopped
    {
        get
        {
            lock (this.gate)
                return this.stopped;
        }
    }

    public long BytesReceived
    {
        get
        {
            lock (this.gate)
                return this.received;
        }
    }


    /// <summary>
    /// How long since anything moved on it
    /// </summary>
    public TimeSpan Quiet => Stopwatch.GetElapsedTime(Interlocked.Read(ref this.lastActive));

    void Touch() => Interlocked.Exchange(ref this.lastActive, Stopwatch.GetTimestamp());


    // ---- sending ----

    /// <summary>
    /// Lets it go when nobody takes it in time - for a result, whose caller may have stopped waiting
    /// </summary>
    public async Task ExpireUnclaimed(TimeSpan after)
    {
        await Task.WhenAny(this.ended.Task, Task.Delay(after)).ConfigureAwait(false);
        bool isClaimed;
        lock (this.gate)
            isClaimed = this.claimed;
        if (!isClaimed)
            this.Fail(new HubException("Nobody took it"));
    }


    /// <summary>
    /// Waits until something may be sent. Returns where to send from, which goes back after a resume, and the turn it is for.
    /// </summary>
    public async ValueTask<(long Position, int Epoch)> Turn(CancellationToken cancellationToken)
    {
        using var cancelled = cancellationToken.UnsafeRegister(static x => ((AsyncSignal)x!).Set(), this.senderSignal);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (this.gate)
            {
                this.ThrowIfOver();
                if (lanes.IsAttached && !this.mustResume && (this.sent < this.limit || (this.IsLossy && this.limit > 0)))
                    return (this.sent, this.epoch);
            }
            await this.senderSignal.Wait().ConfigureAwait(false);
        }
    }


    /// <summary>
    /// Sends the next bytes - done once <paramref name="payload"/> may be used again. False when the link dropped under it:
    /// take a new <see cref="Turn"/>. Throws when the lane can't carry on.
    /// </summary>
    public async ValueTask<bool> Send(ReadOnlyMemory<byte> payload, int turn, HubLaneClass lane)
    {
        lock (this.gate)
        {
            if (turn != this.epoch)
                return false;
            this.reach = this.sent + this.Weight(payload.Length);
        }

        try
        {
            await lanes.Send(new HubLaneMessage(HubLaneMessageKind.Data, id, payload) { Class = lane }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return this.Interrupted(turn, ex);
        }

        lock (this.gate)
        {
            if (turn != this.epoch)
                return false;

            this.sent = this.reach;
        }
        this.Touch();
        return true;
    }


    /// <summary>
    /// Says that was all, or why there is no more. A file's receiver answers with a stop once it has everything.
    /// </summary>
    public async ValueTask<bool> End(Exception? error, int turn, HubLaneClass lane)
    {
        lock (this.gate)
        {
            if (this.over)
                return true;
            this.endSent = true;
        }

        try
        {
            await lanes.Send(new HubLaneMessage(HubLaneMessageKind.End, id, Describe(error)) { Class = lane }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return this.Interrupted(turn, ex);
        }
        // a file waits to hear that everything arrived: until then a drop can still take the lane back
        if (error != null || kind != HubLaneKind.File)
            this.Finish(error);
        return true;
    }


    /// <summary>
    /// Waits for the receiver to have everything - false when a resume wants some of it again
    /// </summary>
    public async ValueTask<bool> WaitForStop(int turn, CancellationToken cancellationToken)
    {
        using var cancelled = cancellationToken.UnsafeRegister(static x => ((AsyncSignal)x!).Set(), this.senderSignal);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (this.gate)
            {
                if (this.stopped)
                    return true;

                this.ThrowIfOver();
                if (turn != this.epoch || this.mustResume)
                {
                    this.endSent = false;
                    return false;
                }
            }
            await this.senderSignal.Wait().ConfigureAwait(false);
        }
    }


    // the link failed under a send: a lane that can resume waits for the next one
    bool Interrupted(int turn, Exception cause)
    {
        if (resumable)
        {
            lock (this.gate)
            {
                if (turn == this.epoch && !this.over)
                    this.mustResume = true;
            }
            return false;
        }

        var failed = cause as HubException ?? new HubDisconnectedException($"The link failed: {cause.Message}");
        this.Fail(failed);
        // it may have been over already, and without a failure: the other side had stopped reading
        throw this.Failure ?? failed;
    }


    // a file counts its own bytes, so a resume says where in it to go on. Elsewhere an empty message has to count too.
    int Weight(int length) => kind == HubLaneKind.File ? length : length + 8;


    // under the gate
    void ThrowIfOver()
    {
        if (this.over)
            throw this.failure ?? new HubException("The other side stopped reading");
    }


    // ---- receiving ----

    /// <summary>
    /// Tells the sender it is wanted, before anything is read
    /// </summary>
    public void Claim() => lanes.SendControl(new HubLaneMessage(HubLaneMessageKind.Credit, id, new byte[8]));


    /// <summary>
    /// Starts taking what the other side sends
    /// </summary>
    /// <param name="maxPacketSize">For media: the largest packet taken</param>
    public void Accept(int? maxPacketSize = null)
    {
        var window = this.Prepare();

        var payload = new byte[maxPacketSize == null ? 8 : 12];
        BinaryPrimitives.WriteInt64LittleEndian(payload, window);
        if (maxPacketSize is { } max)
            BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(8), max);
        lanes.SendControl(new HubLaneMessage(HubLaneMessageKind.Credit, id, payload));
    }


    /// <summary>
    /// Takes what the other side sends, without telling it: returns how much, for the handle to say
    /// </summary>
    public long Prepare()
    {
        lock (this.gate)
        {
            this.accepts = true;
            return this.granted = this.consumed + lanes.Settings.Window;
        }
    }


    /// <summary>
    /// What the handle said its opener takes
    /// </summary>
    public void Grant(long limit)
    {
        lock (this.gate)
            this.limit = limit;
        this.senderSignal.Set();
    }


    /// <summary>
    /// <see cref="Accept"/>, the first time only
    /// </summary>
    public bool TryAccept()
    {
        lock (this.gate)
        {
            if (this.taken)
                return false;
            this.taken = true;
        }
        this.Accept();
        return true;
    }


    /// <summary>
    /// The next bytes, or null at the end. One reader at a time. Say <see cref="Consumed"/> once they are used.
    /// </summary>
    public async ValueTask<ReadOnlyMemory<byte>?> Read(CancellationToken cancellationToken)
    {
        using var cancelled = cancellationToken.UnsafeRegister(static x => ((AsyncSignal)x!).Set(), this.readerSignal);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (this.gate)
            {
                if (this.inbox.TryDequeue(out var next))
                    return next;
                if (this.failure != null)
                    throw this.failure;
                if (this.remoteEnded || this.over)
                    return null;
            }
            await this.readerSignal.Wait().ConfigureAwait(false);
        }
    }


    /// <summary>
    /// A message of this many bytes is out of the way, so the other side may send more
    /// </summary>
    public void Consumed(int length)
    {
        if (this.IsLossy)
            return;

        long grant;
        lock (this.gate)
        {
            this.consumed += this.Weight(length);
            var window = lanes.Settings.Window;
            if (this.over || this.remoteEnded || this.consumed + window - this.granted < window / 2)
                return;

            grant = this.granted = this.consumed + window;
        }
        var payload = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(payload, grant);
        lanes.SendControl(new HubLaneMessage(HubLaneMessageKind.Credit, id, payload));
    }


    /// <summary>
    /// The receiver needs nothing more: it has everything, or <paramref name="error"/> says why not
    /// </summary>
    public void Stop(Exception? error = null)
    {
        lock (this.gate)
        {
            if (this.over)
                return;
        }
        lanes.SendControl(new HubLaneMessage(HubLaneMessageKind.Stop, id, Describe(error)));
        this.Finish(error);
    }


    // ---- from the link ----

    public void Received(HubLaneMessage message)
    {
        this.Touch();
        var payload = message.Payload;
        switch (message.Kind)
        {
            case HubLaneMessageKind.Data:
                this.Arrived(payload);
                break;

            case HubLaneMessageKind.Credit when payload.Length >= 8:
                lock (this.gate)
                {
                    this.claimed = true;
                    this.limit = Math.Max(this.limit, BinaryPrimitives.ReadInt64LittleEndian(payload.Span));
                    // a reader that starts after a drop has nothing to resume
                    if (this.mustResume && this.reach == 0)
                    {
                        this.epoch++;
                        this.mustResume = false;
                    }
                }
                if (payload.Length >= 12)
                    this.PacketLimit?.Invoke(BinaryPrimitives.ReadInt32LittleEndian(payload.Span[8..]));
                this.senderSignal.Set();
                break;

            case HubLaneMessageKind.Resume when payload.Length >= 16 && resumable:
                lock (this.gate)
                {
                    // never past what was sent, whatever it claims
                    this.sent = Math.Clamp(BinaryPrimitives.ReadInt64LittleEndian(payload.Span), 0, this.reach);
                    this.limit = BinaryPrimitives.ReadInt64LittleEndian(payload.Span[8..]);
                    this.epoch++;
                    this.mustResume = false;
                }
                this.senderSignal.Set();
                break;

            // the sender asks - this side said what it has when the link came back
            case HubLaneMessageKind.Resume when payload.IsEmpty && incoming:
                break;

            case HubLaneMessageKind.End:
                this.RemoteEnded(ReadError(payload));
                break;

            case HubLaneMessageKind.Stop:
                this.RemoteStopped(ReadError(payload));
                break;

            default:
                this.Break(new HubProtocolException($"Unreadable {message.Kind} for lane {id}"));
                break;
        }
    }


    void Arrived(ReadOnlyMemory<byte> payload)
    {
        Exception? problem = null;
        lock (this.gate)
        {
            // late: this side stopped, or its lane ended - and a file has no empty parts
            if (this.over || this.remoteEnded || (kind == HubLaneKind.File && payload.IsEmpty))
                return;

            this.received += this.Weight(payload.Length);
            if (!this.accepts || (!this.IsLossy && this.received - this.Weight(payload.Length) >= this.granted))
                problem = new HubProtocolException("The other side sent more than it was allowed to");
            else if (this.MaxBytes is { } max && this.received > max)
                problem = new HubException($"The other side sent more than the {max} bytes this hub takes");
            else if (this.Sink == null)
                this.inbox.Enqueue(payload);
        }

        if (problem != null)
            this.Break(problem);
        else if (this.Sink is { } sink)
            sink(payload);
        else
            this.readerSignal.Set();
    }


    void Break(Exception problem)
    {
        lanes.SendControl(new HubLaneMessage(HubLaneMessageKind.Stop, id, Describe(problem)));
        this.Fail(problem);
    }


    void RemoteEnded(Exception? error)
    {
        if (error != null)
        {
            this.Fail(error);
            return;
        }

        lock (this.gate)
            this.remoteEnded = true;
        this.readerSignal.Set();
        // whoever reads a file says when it has everything; what a stream has left is read from its inbox
        if (kind != HubLaneKind.File)
            this.Finish(null);
    }


    void RemoteStopped(Exception? error)
    {
        bool isSender;
        lock (this.gate)
        {
            isSender = !incoming && kind != HubLaneKind.Media;
            this.stopped = this.endSent && error == null;
        }

        if (error != null)
            this.Fail(error);
        else if (isSender)
            this.Finish(null);
        else
            // the answer to a resume: the sender has let the lane go
            this.Fail(new HubException("The other side gave up on it"));
    }


    // ---- the link and the connection ----

    public void Detached()
    {
        if (!resumable)
        {
            this.Fail(new HubDisconnectedException("The link dropped"));
            return;
        }
        lock (this.gate)
            this.mustResume = true;
        this.senderSignal.Set();
    }


    public void Attached()
    {
        this.Touch();
        if (!resumable)
            return;

        if (!incoming)
        {
            // where the reader is - it may have finished, and said so on the old link
            lanes.SendControl(new HubLaneMessage(HubLaneMessageKind.Resume, id, default));
            return;
        }

        long has;
        long window;
        bool reading;
        lock (this.gate)
        {
            if (this.over)
                return;
            reading = this.accepts;
        }
        if (!reading)
        {
            this.Claim();
            return;
        }

        lock (this.gate)
        {
            has = this.received;
            window = this.granted = this.consumed + lanes.Settings.Window;
        }
        var payload = new byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(payload, has);
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(8), window);
        lanes.SendControl(new HubLaneMessage(HubLaneMessageKind.Resume, id, payload));
    }


    public void Fail(Exception reason)
    {
        lock (this.gate)
        {
            if (this.over)
                return;
            this.failure = reason;
        }
        this.Finish(reason);
    }


    void Finish(Exception? error)
    {
        lock (this.gate)
        {
            if (this.over)
                return;
            this.over = true;
            this.failure ??= error;
        }
        lanes.Remove(this, error);
        this.senderSignal.Set();
        this.readerSignal.Set();
        this.ended.TrySetResult();
    }


    // ---- errors ----

    public static byte[] Describe(Exception? error) => error == null
        ? []
        : JsonSerializer.SerializeToUtf8Bytes(
            new PeerError(HubRemoteException.TypeOf(error), error is HubException ? error.Message : "The other side failed"),
            PeerJsonContext.Default.PeerError
        );


    public static Exception? ReadError(ReadOnlyMemory<byte> payload)
    {
        if (payload.IsEmpty)
            return null;

        try
        {
            var error = JsonSerializer.Deserialize(payload.Span, PeerJsonContext.Default.PeerError);
            return error == null ? new HubProtocolException("Unreadable error") : new HubRemoteException(error.Type, error.Message);
        }
        catch (JsonException)
        {
            return new HubProtocolException("Unreadable error");
        }
    }
}
