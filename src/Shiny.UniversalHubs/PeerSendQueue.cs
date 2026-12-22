using System.Diagnostics;

namespace Shiny.UniversalHubs;

/// <summary>
/// One peer-link message on its way out - its payload is only copied when it is written to the link, and must not change
/// before then
/// </summary>
internal readonly record struct PeerSend(PeerMessageKind Kind, uint Id, string? Name, ReadOnlyMemory<byte> Payload)
{
    /// <summary>
    /// The number both sides know <see cref="Name"/> by, sent in its place - 0 while there is none
    /// </summary>
    public int Number { get; init; }

    public HubMessageDelivery Delivery { get; init; }

    /// <summary>
    /// For a lane's message: what it may wait behind
    /// </summary>
    public HubLaneClass Lane { get; init; }

    /// <summary>
    /// The payload is compressed (<see cref="HubCompression"/>)
    /// </summary>
    public bool Packed { get; init; }

    /// <summary>
    /// For a call: the caller's trace (<see cref="HubDiagnostics.TraceSize"/> bytes), sent as a <see cref="PeerMessageKind.Traced"/>
    /// message - null for none
    /// </summary>
    public byte[]? Trace { get; init; }

    public int Size => PeerProtocol.Measure(this);
}


/// <summary>
/// The reliable messages waiting for a link are over its limit
/// </summary>
internal sealed class PeerQueueFullException(long limit)
    : HubException($"More than {limit} bytes are waiting to be sent - the link can't keep up");


/// <summary>
/// What a link has to send, in lanes: control (handshake replies, pings) goes first; then state (only the newest value of
/// each), live media, messages (everything, in order) and files take turns, so none of them starves another. What is on the wire and
/// not yet read is limited too (<see cref="FlightWindow"/>): past that, waiting here is better, because here a newer state
/// can still replace an older one.
/// </summary>
internal sealed class PeerSendQueue(long maxQueuedBytes)
{
    /// <summary>
    /// Reliable messages a link may have waiting, unless the app sets it
    /// </summary>
    public const long DefaultMaxQueuedBytes = 8 * 1024 * 1024;

    /// <summary>
    /// Where replaced state is counted
    /// </summary>
    public HubMetrics Metrics { get; init; } = HubMetrics.Shared;

    internal enum Lane : byte
    {
        Control = 0,
        State = 1,
        Messages = 2,
        Files = 3,
        Live = 4
    }

    internal readonly record struct Item(Lane Lane, PeerSend Message, ReadOnlyMemory<byte> Raw, TaskCompletionSource? Sent)
    {
        /// <summary>
        /// Already a whole frame (a file's part) or a whole encoded message, rather than <see cref="Message"/>
        /// </summary>
        public bool IsRaw => !this.Raw.IsEmpty;
        public int Size => this.IsRaw ? this.Raw.Length : this.Message.Size;
    }

    readonly record struct StateKey(string? Name, object? Key);

    readonly object gate = new();
    readonly AsyncSignal signal = new();
    readonly Queue<Item> control = new();
    readonly Queue<Item> messages = new();
    readonly Queue<Item> files = new();
    readonly Queue<Item> live = new();
    // the newest value of each state, and the order they are sent in: a newer value keeps the older one's place
    readonly Queue<StateKey> stateOrder = new();
    readonly Dictionary<StateKey, Item> states = new();
    Lane last = Lane.Live;
    long queued;
    bool completed;
    int holds;


    public FlightWindow Flight { get; } = new();

    /// <summary>
    /// Bytes of reliable messages waiting, or being sent
    /// </summary>
    public long QueuedBytes => Interlocked.Read(ref this.queued);


    /// <summary>
    /// Queues a message - false once the queue is complete. Throws <see cref="PeerQueueFullException"/> when too many
    /// reliable ones are waiting.
    /// </summary>
    public bool TryAdd(in PeerSend message)
    {
        // a reply to a handshake or ping is first in line. Everything else that isn't state keeps its order.
        var lane = message.Kind is PeerMessageKind.HandshakeReply or PeerMessageKind.Ping or PeerMessageKind.Pong
            ? Lane.Control
            : message.Delivery.IsReplaceable ? Lane.State : Lane.Messages;
        return this.TryAdd(new Item(lane, message, default, null));
    }

    /// <summary>
    /// Queues a message that is already encoded, in order with the reliable ones
    /// </summary>
    public bool TryAddEncoded(ReadOnlyMemory<byte> message) => this.TryAdd(new Item(Lane.Messages, default, message, null));


    /// <summary>
    /// Queues part of a file or a live packet - <paramref name="sent"/> completes once it has gone out. Its sender waits for
    /// that before the next, so there is never much of it here.
    /// </summary>
    public bool TryAddLane(in PeerSend message, TaskCompletionSource sent)
        => this.TryAdd(new Item(message.Lane == HubLaneClass.Live ? Lane.Live : Lane.Files, message, default, sent));

    /// <summary>
    /// Queues a small message ahead of everything else
    /// </summary>
    public bool TryAddControl(in PeerSend message) => this.TryAdd(new Item(Lane.Control, message, default, null));


    bool TryAdd(in Item item)
    {
        bool replaced;
        lock (this.gate)
        {
            if (this.completed)
                return false;

            replaced = this.Add(item);
        }
        this.signal.Set();
        if (replaced)
            this.Metrics.Replaced();
        return true;
    }


    // under the gate - true when it took an older state's place
    bool Add(in Item item)
    {
        switch (item.Lane)
        {
            case Lane.Control:
                this.control.Enqueue(item);
                return false;

            case Lane.State:
                var key = new StateKey(item.Message.Name, item.Message.Delivery.Key);
                var replaced = this.states.ContainsKey(key);
                this.states[key] = item;
                if (!replaced)
                    this.stateOrder.Enqueue(key);
                return replaced;

            case Lane.Files:
                this.files.Enqueue(item);
                return false;

            case Lane.Live:
                this.live.Enqueue(item);
                return false;

            default:
                var size = item.Size;
                // one message always fits, however large
                if (this.queued > 0 && this.queued + size > maxQueuedBytes)
                    throw new PeerQueueFullException(maxQueuedBytes);

                Interlocked.Add(ref this.queued, size);
                this.messages.Enqueue(item);
                return false;
        }
    }


    /// <summary>
    /// The next message to send, if one may go out now and takes no more than <paramref name="room"/> bytes (any size when
    /// null). <paramref name="blocked"/>: the lane is partway through a large message, whose rest goes first.
    /// </summary>
    public bool TryTake(int? room, Func<Lane, bool> blocked, out Item item)
    {
        lock (this.gate)
        {
            if (this.TryDequeue(this.control, room, out item))
                return true;
            if (this.holds > 0 && !this.completed)
                return false;

            // a closing link sends what it has, without waiting for the other side to keep up
            var now = Stopwatch.GetTimestamp();
            var mayState = !this.completed && this.Flight.MayFollow(now);
            var mayBulk = this.completed || this.Flight.HasRoom;

            // from the lane after the one that went last
            for (var i = 1; i <= LaneCount; i++)
            {
                var lane = (Lane)(((int)this.last - 1 + i) % LaneCount + 1);
                var taken = !blocked(lane) && lane switch
                {
                    Lane.State => mayState && this.TryDequeueState(room, out item),
                    Lane.Live => mayState && this.TryDequeue(this.live, room, out item),
                    Lane.Messages => mayBulk && this.TryDequeue(this.messages, room, out item),
                    _ => mayBulk && this.TryDequeue(this.files, room, out item)
                };
                if (taken)
                {
                    this.last = lane;
                    return true;
                }
            }
            return false;
        }
    }


    /// <summary>
    /// Whether the next part of a large message may go out now
    /// </summary>
    public bool MayContinue(Lane lane)
    {
        lock (this.gate)
        {
            if (this.completed)
                return true;
        }
        return lane is Lane.State or Lane.Live ? this.Flight.MayFollow(Stopwatch.GetTimestamp()) : this.Flight.HasRoom;
    }


    /// <summary>
    /// Keeps everything but control here until <see cref="Release()"/>, so it goes out together
    /// </summary>
    public void Hold()
    {
        lock (this.gate)
            this.holds++;
    }

    public void Release()
    {
        lock (this.gate)
            this.holds--;
        this.signal.Set();
    }


    bool TryDequeue(Queue<Item> queue, int? room, out Item item)
        => queue.TryPeek(out item) && !(item.Size > room) && queue.TryDequeue(out item);


    bool TryDequeueState(int? room, out Item item)
    {
        item = default;
        if (!this.stateOrder.TryPeek(out var key) || !this.states.TryGetValue(key, out item) || item.Size > room)
            return false;

        this.stateOrder.Dequeue();
        this.states.Remove(key);
        return true;
    }


    /// <summary>
    /// A reliable message has left - it no longer counts against the limit
    /// </summary>
    public long Release(long bytes) => Interlocked.Add(ref this.queued, -bytes);


    /// <summary>
    /// The queue is complete and empty: nothing is left to send, ever
    /// </summary>
    public bool IsFinished
    {
        get
        {
            lock (this.gate)
                return this.completed && this.IsEmpty;
        }
    }


    /// <summary>
    /// Waits until something was queued, the other side caught up, or somebody called <see cref="Wake"/>
    /// </summary>
    public ValueTask Wait() => this.signal.Wait();


    /// <summary>
    /// Wakes the sender: the other side answered, there is an answer to send, or it has to stop
    /// </summary>
    public void Wake() => this.signal.Set();


    // the ones that take turns
    const int LaneCount = 4;

    // state and live media aren't part of it: a closing link has no use for them
    bool IsEmpty => this.control.Count == 0 && this.messages.Count == 0 && this.files.Count == 0;


    /// <summary>
    /// Nothing more is queued - what already is still goes out, except state and live media
    /// </summary>
    public void Complete()
    {
        List<TaskCompletionSource> waiting;
        lock (this.gate)
        {
            this.completed = true;
            this.stateOrder.Clear();
            this.states.Clear();
            waiting = this.live.Where(x => x.Sent != null).Select(x => x.Sent!).ToList();
            this.live.Clear();
        }
        Drop(waiting);
        this.signal.Set();
    }


    /// <summary>
    /// Drops everything that hasn't been sent
    /// </summary>
    public void Clear()
    {
        List<TaskCompletionSource> waiting;
        lock (this.gate)
        {
            waiting = this.files.Concat(this.live).Where(x => x.Sent != null).Select(x => x.Sent!).ToList();
            foreach (var message in this.messages)
                Interlocked.Add(ref this.queued, -message.Size);

            this.control.Clear();
            this.messages.Clear();
            this.files.Clear();
            this.live.Clear();
            this.stateOrder.Clear();
            this.states.Clear();
        }
        Drop(waiting);
    }


    static void Drop(List<TaskCompletionSource> waiting)
    {
        foreach (var sent in waiting)
            sent.TrySetException(new HubDisconnectedException("The connection has closed"));
    }
}


/// <summary>
/// How much is on the wire that the other side hasn't read. Now and then a frame asks for an answer (a probe, one at a
/// time); how long the answer takes says whether the link is building a queue.
/// </summary>
/// <remarks>
/// The operating system takes far more than a slow link can carry, and says nothing about it. Without this, seconds of old
/// state wait in its buffer, where nothing can replace them.
/// </remarks>
internal sealed class FlightWindow
{
    internal const int MinWindow = 4 * 1024;
    internal const int StartWindow = 16 * 1024;
    internal const int MaxWindow = 4 * 1024 * 1024;

    // state goes out while the last answer is no later than this past the link's usual round trip
    static readonly long StatePatience = Stopwatch.Frequency / 20;
    // an answer later than this means a queue is building
    static readonly long Congested = Stopwatch.Frequency / 10;
    static readonly long ProbeSpacing = Stopwatch.Frequency * 25 / 1000;
    static readonly long RoundTripAge = Stopwatch.Frequency * 10;
    // so few bytes tell nothing about the link, and an answer to each would double the traffic of a quiet one
    const int ProbeBytes = 2 * 1024;

    readonly object gate = new();
    long sent;
    long read;
    long probedAt;
    long probePosition;
    bool probing;
    bool limited;
    int window = StartWindow;
    // the lowest round trip of this period and the last one, so a link that got slower for good is noticed
    long lowest = Int64.MaxValue;
    long lastLowest = Int64.MaxValue;
    long periodStarted = Stopwatch.GetTimestamp();


    public int Window
    {
        get
        {
            lock (this.gate)
                return this.window;
        }
    }


    /// <summary>
    /// Whether more messages and files may go out
    /// </summary>
    public bool HasRoom
    {
        get
        {
            lock (this.gate)
            {
                var room = this.sent - this.read < this.window;
                this.limited |= !room;
                return room;
            }
        }
    }


    /// <summary>
    /// Whether state may go out: the link isn't behind
    /// </summary>
    public bool MayFollow(long now)
    {
        lock (this.gate)
            return !this.probing || now - this.probedAt <= this.RoundTrip + StatePatience;
    }


    /// <summary>
    /// A stuck window has no probe out to open it again - one has to be sent on its own
    /// </summary>
    public bool NeedsProbe
    {
        get
        {
            lock (this.gate)
                return !this.probing && this.sent - this.read >= this.window;
        }
    }


    // under the gate
    long RoundTrip => Math.Min(this.lowest, this.lastLowest) is var low && low == Int64.MaxValue ? 0 : low;


    /// <summary>
    /// A frame is about to go out - returns whether it should ask for an answer
    /// </summary>
    public bool Sending(int bytes, bool hasState, bool isProbe, long now)
    {
        lock (this.gate)
        {
            this.sent += bytes;
            var unanswered = this.sent - this.probePosition;
            if (this.probing || !(isProbe || unanswered >= ProbeBytes || (hasState && now - this.probedAt >= ProbeSpacing)))
                return false;

            this.probing = true;
            this.probedAt = now;
            this.probePosition = this.sent;
            return true;
        }
    }


    /// <summary>
    /// The other side read the frame that asked
    /// </summary>
    public void Answered(long now)
    {
        lock (this.gate)
        {
            if (!this.probing)
                return;

            this.probing = false;
            this.read = this.probePosition;
            var took = now - this.probedAt;
            if (now - this.periodStarted > RoundTripAge)
            {
                this.periodStarted = now;
                this.lastLowest = this.lowest;
                this.lowest = Int64.MaxValue;
            }
            this.lowest = Math.Min(this.lowest, took);

            var late = took - this.RoundTrip;
            if (late > Congested)
                this.window = Math.Max(MinWindow, this.window / 2);
            else if (this.limited && late <= StatePatience)
                this.window = Math.Min(MaxWindow, this.window * 2);
            this.limited = false;
        }
    }
}
