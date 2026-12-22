using System.Buffers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs;

/// <summary>
/// One side's lanes on a hub connection. It outlives the link: when a dropped client comes back, file lanes carry on from
/// what the receiver has, and so do the calls they belong to, while media and stream lanes end with the link.
/// </summary>
internal sealed class HubLanes(bool isHost, HubLaneLimits limits, ILogger? logger, HubMetrics? metrics = null)
{
    // how a file lane of the other side's ended, for a sender that lost the word of it with the link
    const int MaxRemembered = 64;
    // more than this before this side is ready is no honest peer
    const int MaxEarly = 1024;

    readonly object gate = new();
    readonly Dictionary<uint, HubLane> lanes = new();
    readonly Dictionary<uint, TaskCompletionSource<ReadOnlyMemory<byte>>> outgoingCalls = new();
    readonly Dictionary<uint, IncomingCall> incomingCalls = new();
    readonly Queue<(uint Id, Exception? Failure)> remembered = new();
    readonly Queue<HubLaneMessage> early = new();
    Func<HubLaneMessage, ValueTask>? send;
    HubLaneSettings? settings;
    Exception? closed;
    bool ready;
    uint next = isHost ? 2u : 1u;


    public HubLaneLimits Limits => limits;

    /// <summary>
    /// What carries the lanes may lose a <see cref="HubLaneClass.Live"/> message (a mesh): live media isn't counted then, as
    /// what never arrives would use up what the sender may send
    /// </summary>
    public bool LosesPackets { get; init; }
    public ILogger? Logger => logger;

    /// <summary>
    /// Runs a call the client made on a lane - set on the host. Called on the receive loop, in order: takes the call's place
    /// in line, and returns while it runs. Its result goes to <see cref="Answer"/>.
    /// </summary>
    public Action<LaneCall>? CallReceived { get; set; }

    /// <summary>
    /// There is a link to send on
    /// </summary>
    public bool IsAttached => Volatile.Read(ref this.send) != null;

    public HubLaneSettings Settings => Volatile.Read(ref this.settings) ?? HubLaneSettings.Default;

    public int Count
    {
        get
        {
            lock (this.gate)
                return this.lanes.Count;
        }
    }


    /// <summary>
    /// How long since anything moved on any of them - none for open media, which may be silent, and null without lanes
    /// </summary>
    public TimeSpan? Quiet
    {
        get
        {
            lock (this.gate)
            {
                return this.lanes.Count == 0
                    ? null
                    : this.lanes.Values.Min(x => x.Kind == HubLaneKind.Media ? TimeSpan.Zero : x.Quiet);
            }
        }
    }


    // ---- the link and the connection ----

    /// <summary>
    /// The connection is on a link. After a drop, both sides say where they are.
    /// </summary>
    public void Attach(HubLaneSettings settings, Func<HubLaneMessage, ValueTask> send)
    {
        List<HubLane> open;
        List<uint> calls;
        lock (this.gate)
        {
            if (this.closed != null)
                return;

            this.settings = settings;
            this.send = send;
            open = this.lanes.Values.ToList();
            calls = this.outgoingCalls.Keys.ToList();
        }
        foreach (var lane in open)
            lane.Attached();
        // an empty call asks what became of it
        foreach (var call in calls)
            this.SendControl(new HubLaneMessage(HubLaneMessageKind.Call, call, default));

        // what the other side sent before this side got here
        var more = true;
        while (more)
        {
            HubLaneMessage message;
            lock (this.gate)
            {
                more = this.early.TryDequeue(out message);
                this.ready |= !more;
            }
            if (more)
                this.Handle(message);
        }
    }


    /// <summary>
    /// The link dropped, and the connection may come back
    /// </summary>
    public void Detach()
    {
        List<HubLane> open;
        lock (this.gate)
        {
            this.send = null;
            this.ready = false;
            this.early.Clear();
            open = this.lanes.Values.ToList();
        }
        foreach (var lane in open)
            lane.Detached();
    }


    /// <summary>
    /// The connection is over, and every lane with it
    /// </summary>
    public void Close(Exception reason)
    {
        List<HubLane> open;
        List<TaskCompletionSource<ReadOnlyMemory<byte>>> waiting;
        List<IncomingCall> running;
        lock (this.gate)
        {
            if (this.closed != null)
                return;

            this.closed = reason;
            this.send = null;
            this.early.Clear();
            open = this.lanes.Values.ToList();
            waiting = this.outgoingCalls.Values.ToList();
            running = this.incomingCalls.Values.ToList();
            this.outgoingCalls.Clear();
            this.incomingCalls.Clear();
        }
        foreach (var lane in open)
            lane.Fail(reason);
        foreach (var call in waiting)
            call.TrySetException(reason);
        foreach (var call in running)
            call.Cancel();
    }


    // ---- lanes ----

    /// <summary>
    /// A new lane of this side's
    /// </summary>
    public HubLane Open(HubLaneKind kind, bool resumable)
    {
        lock (this.gate)
        {
            this.AssertRoom(kind);
            return this.Add(new HubLane(this, this.NextId(), kind, resumable, false));
        }
    }


    /// <summary>
    /// A lane the other side opened, by the number in its handle
    /// </summary>
    public HubLane Join(uint id, HubLaneKind kind, bool resumable)
    {
        lock (this.gate)
        {
            // a peer can't name one of this side's lanes, or one twice
            if (!this.IsTheirs(id) || this.lanes.ContainsKey(id))
                throw new HubProtocolException($"Lane {id} can't be opened");

            this.AssertRoom(kind);
            return this.Add(new HubLane(this, id, kind, resumable, true));
        }
    }


    bool IsTheirs(uint id) => id > 0 && (id % 2 == 0) != isHost;


    // under the gate
    uint NextId()
    {
        var id = this.next;
        this.next += 2;
        return id;
    }


    // under the gate
    void AssertRoom(HubLaneKind kind)
    {
        if (this.closed != null)
            throw new HubDisconnectedException("The connection has closed");
        if (this.settings == null)
            throw new HubException("This connection can't carry files, media or streams");
        if (this.send == null)
            throw new HubDisconnectedException("The link is down");
        if (this.lanes.Count >= HubLaneLimits.MaxOpen)
            throw new HubException($"Too many files, media and streams are open - {HubLaneLimits.MaxOpen} is the limit for one connection");
        if (kind == HubLaneKind.Media && this.lanes.Values.Count(x => x.Kind == HubLaneKind.Media) >= limits.MaxMedia)
            throw new HubException($"Too much media is open - {limits.MaxMedia} is the limit for one connection");
    }


    // under the gate
    HubLane Add(HubLane lane)
    {
        this.lanes.Add(lane.Id, lane);
        (metrics ?? HubMetrics.Shared).LaneOpened();
        return lane;
    }


    public void Remove(HubLane lane, Exception? failure)
    {
        bool removed;
        lock (this.gate)
        {
            removed = this.lanes.TryGetValue(lane.Id, out var known) && ReferenceEquals(known, lane) && this.lanes.Remove(lane.Id);
            if (removed && lane.Incoming && lane.Resumable)
            {
                this.remembered.Enqueue((lane.Id, failure));
                if (this.remembered.Count > MaxRemembered)
                    this.remembered.Dequeue();
            }
        }
        if (removed)
            (metrics ?? HubMetrics.Shared).LaneClosed();
    }


    // ---- from the link ----

    /// <summary>
    /// From the link, in order. Never waits.
    /// </summary>
    public void Received(HubLaneMessage message)
    {
        lock (this.gate)
        {
            if (this.closed != null)
                return;

            if (!this.ready)
            {
                if (this.early.Count < MaxEarly)
                    this.early.Enqueue(message);
                return;
            }
        }
        this.Handle(message);
    }


    void Handle(HubLaneMessage message)
    {
        HubLane? lane;
        lock (this.gate)
            this.lanes.TryGetValue(message.Lane, out lane);

        switch (message.Kind)
        {
            case HubLaneMessageKind.Call:
                this.TakeCall(message);
                break;

            case HubLaneMessageKind.Reply:
                this.TakeReply(message);
                break;

            case var _ when lane != null:
                lane.Received(message);
                break;

            case HubLaneMessageKind.Stop:
                this.StopCall(message);
                break;

            // it wants more of a lane that ended here
            case HubLaneMessageKind.Credit or HubLaneMessageKind.Resume when !this.IsTheirs(message.Lane):
                this.SendControl(new HubLaneMessage(HubLaneMessageKind.Stop, message.Lane, default));
                break;

            // it asks what this side has. A lane this side never heard of belongs to a call that hasn't started.
            case HubLaneMessageKind.Resume when message.Payload.IsEmpty:
                List<Exception?> ended;
                lock (this.gate)
                    ended = this.remembered.Where(x => x.Id == message.Lane).Select(x => x.Failure).ToList();
                if (ended.Count > 0)
                    this.SendControl(new HubLaneMessage(HubLaneMessageKind.Stop, message.Lane, HubLane.Describe(ended[^1])));
                break;
        }
    }


    // ---- sending ----

    /// <summary>
    /// Sends on the link there is now - done once the payload may be used again
    /// </summary>
    public ValueTask Send(in HubLaneMessage message)
        => Volatile.Read(ref this.send) is { } link
            ? link(message)
            : throw new HubDisconnectedException("The link is down");


    /// <summary>
    /// Sends without waiting. One that is lost with its link is made up for by the resume.
    /// </summary>
    public void SendControl(HubLaneMessage message) => _ = this.TrySend(message with { Class = HubLaneClass.Control });


    async Task TrySend(HubLaneMessage message)
    {
        try
        {
            await this.Send(message).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "Could not send {Kind} for lane {Lane}", message.Kind, message.Lane);
        }
    }


    // ---- calls ----
    // A call with a file that can carry on after a drop has to be able to as well, so it isn't tied to the link's own calls:
    // the host keeps it running, and its answer, until the client says it has it.

    /// <summary>
    /// Calls a hub method and waits for its result, through drops the connection comes back from
    /// </summary>
    public async Task<ReadOnlyMemory<byte>> Call(string method, byte[] arguments, CancellationToken cancellationToken)
    {
        var answer = new TaskCompletionSource<ReadOnlyMemory<byte>>(TaskCreationOptions.RunContinuationsAsynchronously);
        uint id;
        lock (this.gate)
        {
            if (this.closed != null)
                throw this.closed;
            id = this.NextId();
            this.outgoingCalls.Add(id, answer);
        }
        try
        {
            await this.Send(new HubLaneMessage(HubLaneMessageKind.Call, id, EncodeCall(method, arguments)) { Class = HubLaneClass.Ordered }).ConfigureAwait(false);
            return await answer.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            bool waiting;
            lock (this.gate)
                waiting = this.outgoingCalls.Remove(id);
            // nobody waits for it any more
            if (waiting)
                this.SendControl(new HubLaneMessage(HubLaneMessageKind.Stop, id, default));
        }
    }


    static byte[] EncodeCall(string method, byte[] arguments)
    {
        var name = Encoding.UTF8.GetByteCount(method);
        var message = new byte[VarInt.Size((uint)name) + name + arguments.Length];
        var at = VarInt.Write(message, (uint)name);
        at += Encoding.UTF8.GetBytes(method, message.AsSpan(at));
        arguments.CopyTo(message, at);
        return message;
    }


    void TakeCall(HubLaneMessage message)
    {
        if (this.CallReceived is not { } run || !this.IsTheirs(message.Lane))
            return;

        IncomingCall? known;
        lock (this.gate)
            this.incomingCalls.TryGetValue(message.Lane, out known);

        if (message.Payload.IsEmpty)
        {
            if (known == null)
                this.SendControl(new HubLaneMessage(HubLaneMessageKind.Stop, message.Lane, HubLane.Describe(new HubDisconnectedException("The link to the host dropped - the call may not have completed"))));
            else if (known.Reply is { } reply)
                this.SendReply(message.Lane, reply);
            return;
        }

        var span = message.Payload.Span;
        var at = 0;
        if (known != null || !VarInt.TryRead(span, ref at, out var length) || length > (uint)(span.Length - at))
        {
            this.SendReply(message.Lane, Failed(new HubProtocolException("Unreadable call")));
            return;
        }

        var call = new IncomingCall();
        lock (this.gate)
        {
            // only answers the client never took: one that behaves has none
            var kept = this.incomingCalls.Where(x => x.Value.Reply != null).Select(x => x.Key).ToList();
            foreach (var old in kept.Take(kept.Count - HubLaneLimits.MaxOpen))
                this.incomingCalls.Remove(old);
            this.incomingCalls.Add(message.Lane, call);
        }
        var method = Encoding.UTF8.GetString(span.Slice(at, (int)length));
        run(new LaneCall(message.Lane, method, message.Payload[(at + (int)length)..], call.Token));
    }


    /// <summary>
    /// How a call ended - kept until the client has it. Completes once it is on its way.
    /// </summary>
    public Task Answer(LaneCall call, byte[]? result, Exception? error)
    {
        byte[] reply = error == null ? [1, .. result ?? []] : Failed(error);
        lock (this.gate)
        {
            if (!this.incomingCalls.TryGetValue(call.Id, out var known))
                return Task.CompletedTask;
            known.Reply = reply;
        }
        return this.SendReply(call.Id, reply);
    }


    static byte[] Failed(Exception error)
        => [0, .. JsonSerializer.SerializeToUtf8Bytes(new PeerError(HubRemoteException.TypeOf(error), error.Message), PeerJsonContext.Default.PeerError)];


    Task SendReply(uint id, byte[] reply) => this.TrySend(new HubLaneMessage(HubLaneMessageKind.Reply, id, reply) { Class = HubLaneClass.Ordered });


    void TakeReply(HubLaneMessage message)
    {
        TaskCompletionSource<ReadOnlyMemory<byte>>? waiting;
        lock (this.gate)
            this.outgoingCalls.Remove(message.Lane, out waiting);
        this.SendControl(new HubLaneMessage(HubLaneMessageKind.Stop, message.Lane, default));

        if (message.Payload.IsEmpty)
            waiting?.TrySetException(new HubProtocolException("Unreadable reply"));
        else if (message.Payload.Span[0] == 1)
            waiting?.TrySetResult(message.Payload[1..]);
        else
            waiting?.TrySetException(HubLane.ReadError(message.Payload[1..]) ?? new HubProtocolException("Unreadable reply"));
    }


    void StopCall(HubLaneMessage message)
    {
        TaskCompletionSource<ReadOnlyMemory<byte>>? waiting;
        IncomingCall? running;
        lock (this.gate)
        {
            this.outgoingCalls.Remove(message.Lane, out waiting);
            this.incomingCalls.Remove(message.Lane, out running);
        }
        running?.Cancel();
        waiting?.TrySetException(HubLane.ReadError(message.Payload) ?? new HubDisconnectedException("The host gave up on the call"));
    }


    sealed class IncomingCall
    {
        readonly CancellationTokenSource cancelled = new();

        public CancellationToken Token => this.cancelled.Token;
        public byte[]? Reply { get; set; }
        public void Cancel() => this.cancelled.Cancel();
    }
}


/// <summary>
/// A call that came on a lane
/// </summary>
internal sealed record LaneCall(uint Id, string Method, ReadOnlyMemory<byte> Arguments, CancellationToken Cancelled);
