using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs;

/// <summary>
/// What <see cref="HubMedia"/> does when the link or the reader can't keep up
/// </summary>
public enum HubMediaMode
{
    /// <summary>
    /// The oldest packets are dropped, so what arrives is recent - audio, video
    /// </summary>
    Live,

    /// <summary>
    /// Every packet arrives, in order, and <see cref="HubMedia.Send"/> waits for room
    /// </summary>
    Reliable
}


/// <summary>
/// One packet of <see cref="HubMedia"/>
/// </summary>
/// <param name="From">Who sent it, in a <see cref="HubMediaRoom"/> - null between two ends</param>
/// <param name="Data">The packet, exactly as it was sent</param>
public readonly record struct HubMediaPacket(string? From, ReadOnlyMemory<byte> Data);


/// <summary>
/// Packets both ways between a client and its host, beside the hub's calls: audio, video, anything live. An argument or
/// result of a hub method, and open until either side disposes it or the connection ends - it doesn't come back after a
/// dropped link.
/// <code>
/// Task&lt;HubMedia&gt; JoinCall(string callId);
/// </code>
/// It moves the packets; capturing, encoding and playing them stays with the app.
/// </summary>
public sealed class HubMedia : IAsyncDisposable
{
    // more than this in line, and the oldest go (live) or the sender waits (reliable)
    const int MaxWaiting = 64;
    const int MaxInbox = 256;
    // what is older than this when the link has room again is no longer live
    static readonly long MaxAge = Stopwatch.Frequency * 3 / 10;
    // packets that name their sender say it once, then use a number
    const int MaxNames = 1024;
    static readonly TimeSpan FlushTimeout = TimeSpan.FromSeconds(5);

    readonly object gate = new();
    readonly Queue<Waiting> outbox = new();
    readonly AsyncSignal outgoing = new();
    readonly SemaphoreSlim room = new(MaxWaiting);
    readonly Channel<HubMediaPacket> inbox;
    readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly CancellationTokenSource closing = new();
    readonly List<string> names = new();
    HubLane? lane;
    int maxPacketSize;
    int receiving;
    bool used;
    int closed;
    bool finishing;


    /// <param name="mode">What happens when the link or the reader can't keep up</param>
    /// <param name="maxPacketSize">The largest packet this side takes - the hub's limit when it is lower, or when left out</param>
    public HubMedia(HubMediaMode mode = HubMediaMode.Live, int? maxPacketSize = null)
    {
        if (maxPacketSize < 1)
            throw new ArgumentOutOfRangeException(nameof(maxPacketSize), "A packet needs room for at least a byte");

        this.Mode = mode;
        this.maxPacketSize = maxPacketSize ?? HubLaneLimits.DefaultMaxPacketSize;
        this.inbox = mode == HubMediaMode.Live
            ? Channel.CreateBounded<HubMediaPacket>(new BoundedChannelOptions(MaxInbox) { FullMode = BoundedChannelFullMode.DropOldest }, _ => this.RaiseDropped())
            : Channel.CreateUnbounded<HubMediaPacket>();
    }


    /// <summary>
    /// What happens when the link or the reader can't keep up - set by whoever created it
    /// </summary>
    public HubMediaMode Mode { get; }

    /// <summary>
    /// The largest packet both sides take, once it is open
    /// </summary>
    public int MaxPacketSize => Volatile.Read(ref this.maxPacketSize);

    /// <summary>
    /// Both sides have it, and neither has closed it
    /// </summary>
    public bool IsOpen
    {
        get
        {
            lock (this.gate)
                return this.lane != null && Volatile.Read(ref this.closed) == 0;
        }
    }

    /// <summary>
    /// Live only: this side dropped packets, because the link or the reader is behind. For video, a good time to send a key
    /// frame. On any thread.
    /// </summary>
    public event EventHandler? Dropped;

    /// <summary>
    /// Completes when it closes, whichever side or drop did it. Never fails.
    /// </summary>
    public Task Completion => this.completion.Task;


    /// <summary>
    /// Sends a packet. Live returns at once; reliable waits for room when the link is behind. The packet may be used again
    /// once this returns. Before the other side has it, a few packets are kept.
    /// </summary>
    public ValueTask Send(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default) => this.Send(null, packet, cancellationToken);


    internal async ValueTask Send(string? from, ReadOnlyMemory<byte> packet, CancellationToken cancellationToken)
    {
        if (packet.Length > this.MaxPacketSize)
            throw new ArgumentException($"The packet is {packet.Length} bytes, and {this.MaxPacketSize} is the most the other side takes", nameof(packet));
        this.ThrowIfClosed();

        if (this.Mode == HubMediaMode.Reliable)
        {
            using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, this.closing.Token);
            try
            {
                await this.room.WaitAsync(either.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                this.ThrowIfClosed();
            }
        }

        this.Enqueue(from, packet);
    }


    /// <summary>
    /// Sends without waiting - false when it is closed, or reliable and too far behind
    /// </summary>
    internal bool TrySend(string? from, ReadOnlyMemory<byte> packet)
    {
        if (Volatile.Read(ref this.closed) == 1 || Volatile.Read(ref this.finishing) || (this.Mode == HubMediaMode.Reliable && !this.room.Wait(0)))
            return false;

        this.Enqueue(from, packet);
        return true;
    }


    void Enqueue(string? from, ReadOnlyMemory<byte> packet)
    {
        var dropped = false;
        lock (this.gate)
        {
            if (this.Mode == HubMediaMode.Live && this.outbox.Count >= MaxWaiting)
            {
                this.outbox.Dequeue();
                dropped = true;
            }
            this.outbox.Enqueue(new Waiting(from, packet.ToArray(), Stopwatch.GetTimestamp()));
        }
        this.outgoing.Set();
        if (dropped)
            this.RaiseDropped();
    }


    /// <summary>
    /// The packets from the other side, until it closes. One reader at a time.
    /// </summary>
    public async IAsyncEnumerable<HubMediaPacket> Receive([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref this.receiving, 1) == 1)
            throw new InvalidOperationException("HubMedia has one reader at a time");

        try
        {
            await foreach (var packet in this.inbox.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (this.Mode == HubMediaMode.Reliable)
                    this.lane?.Consumed(packet.Data.Length);
                yield return packet;
            }
        }
        finally
        {
            Volatile.Write(ref this.receiving, 0);
        }
    }


    /// <summary>
    /// Passes on what arrives here to <paramref name="other"/>, one way, until either closes
    /// </summary>
    public async Task RelayTo(HubMedia other, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(other);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, other.closing.Token);
        try
        {
            await foreach (var packet in this.Receive(either.Token).ConfigureAwait(false))
                await other.Send(packet.From, packet.Data, either.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or HubDisconnectedException && !cancellationToken.IsCancellationRequested)
        {
            // the other one closed
        }
    }


    /// <summary>
    /// Closes it on both sides. Reliable media that was sent still goes out first, for up to a few seconds.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        Volatile.Write(ref this.finishing, true);
        if (this.Mode == HubMediaMode.Reliable && this.IsOpen)
        {
            var waiting = Stopwatch.GetTimestamp();
            while (this.room.CurrentCount < MaxWaiting && this.IsOpen && Stopwatch.GetElapsedTime(waiting) < FlushTimeout)
                await Task.Delay(10).ConfigureAwait(false);
        }
        this.Close(true);
    }


    void ThrowIfClosed()
    {
        if (Volatile.Read(ref this.closed) == 1 || Volatile.Read(ref this.finishing))
            throw new HubDisconnectedException("The media has closed");
    }


    void RaiseDropped() => this.Dropped?.Invoke(this, EventArgs.Empty);


    void Close(bool tell)
    {
        if (Interlocked.Exchange(ref this.closed, 1) == 1)
            return;

        HubLane? open;
        lock (this.gate)
        {
            open = this.lane;
            this.outbox.Clear();
        }
        this.closing.Cancel();
        this.inbox.Writer.TryComplete();
        if (tell && open is { IsOver: false })
            _ = Hang(open);
        this.completion.TrySetResult();
    }


    // ---- on a lane ----

    /// <summary>
    /// Puts it on a lane of this side's
    /// </summary>
    internal (HubLaneHandle Handle, HubLane Lane) Offer(HubLanes lanes)
    {
        this.ThrowIfClosed();
        lock (this.gate)
        {
            if (this.used)
                throw new InvalidOperationException("This HubMedia is open already - create one for each connection");
            this.used = true;
        }

        HubLane opened;
        try
        {
            opened = lanes.Open(HubLaneKind.Media, false);
        }
        catch
        {
            this.Close(false);
            throw;
        }
        var max = Math.Min(this.maxPacketSize, lanes.Limits.MaxPacketSize);
        Volatile.Write(ref this.maxPacketSize, max);
        var credit = this.Start(opened);
        return (new HubLaneHandle(opened.Id, MaxPacketSize: max, Credit: credit, Reliable: this.Mode == HubMediaMode.Reliable), opened);
    }


    /// <summary>
    /// The end of a lane the other side opened
    /// </summary>
    internal static HubMedia Join(HubLanes lanes, HubLaneHandle handle)
    {
        var max = Math.Clamp(handle.MaxPacketSize ?? HubLaneLimits.DefaultMaxPacketSize, 1, lanes.Limits.MaxPacketSize);
        var media = new HubMedia(handle.Reliable ? HubMediaMode.Reliable : HubMediaMode.Live, max) { used = true };
        var joined = lanes.Join(handle.Lane, HubLaneKind.Media, false);
        media.Start(joined);
        joined.Grant(handle.Credit);
        joined.Accept(max);
        return media;
    }


    long Start(HubLane opened)
    {
        opened.IsLossy = this.Mode == HubMediaMode.Live && opened.Owner.LosesPackets;
        opened.Sink = this.Arrived;
        opened.PacketLimit = x => Volatile.Write(ref this.maxPacketSize, Math.Clamp(x, 1, this.maxPacketSize));
        lock (this.gate)
            this.lane = opened;

        var credit = opened.Prepare();
        _ = opened.Ended.ContinueWith(_ => this.Close(false), TaskScheduler.Default);
        _ = Task.Run(() => this.Pump(opened));
        // closed while it was being opened
        if (Volatile.Read(ref this.closed) == 1)
            _ = Hang(opened);
        return credit;
    }


    static async Task Hang(HubLane open)
    {
        try
        {
            await open.End(null, 0, HubLaneClass.Control).ConfigureAwait(false);
        }
        catch (HubException)
        {
            // the link went too
        }
    }


    async Task Pump(HubLane opened)
    {
        using var buffer = new PooledBuffer();
        var numbers = new Dictionary<string, int>(StringComparer.Ordinal);
        // what loses live messages has to be told that these can't be
        var order = this.Mode == HubMediaMode.Reliable && opened.Owner.LosesPackets ? HubLaneClass.Ordered : HubLaneClass.Live;
        try
        {
            while (true)
            {
                await this.WaitForPacket().ConfigureAwait(false);
                // the room first and the packet after it: while there is none, newer packets take the place of older ones
                var (_, turn) = await opened.Turn(this.closing.Token).ConfigureAwait(false);
                if (this.TryTake(out var packet))
                {
                    buffer.Clear();
                    Write(buffer, packet, numbers);
                    await opened.Send(buffer.WrittenMemory, turn, order).ConfigureAwait(false);
                    if (this.Mode == HubMediaMode.Reliable)
                        this.room.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            opened.Owner.Logger?.LogDebug(ex, "Media lane {Lane} stopped", opened.Id);
        }
        finally
        {
            this.Close(true);
        }
    }


    async ValueTask WaitForPacket()
    {
        using var cancelled = this.closing.Token.UnsafeRegister(static x => ((AsyncSignal)x!).Set(), this.outgoing);
        while (this.IsQuiet())
            await this.outgoing.Wait().ConfigureAwait(false);
        this.closing.Token.ThrowIfCancellationRequested();
    }


    bool IsQuiet()
    {
        if (this.closing.IsCancellationRequested)
            return false;
        lock (this.gate)
            return this.outbox.Count == 0;
    }


    bool TryTake(out Waiting packet)
    {
        var dropped = false;
        bool taken;
        lock (this.gate)
        {
            var oldest = Stopwatch.GetTimestamp() - MaxAge;
            while (this.Mode == HubMediaMode.Live && this.outbox.Count > 1 && this.outbox.Peek().At < oldest)
            {
                this.outbox.Dequeue();
                dropped = true;
            }
            taken = this.outbox.TryDequeue(out packet);
        }
        if (dropped)
            this.RaiseDropped();
        return taken;
    }


    /// <summary>
    /// [varint from][data], where from is 0 for nobody, or a sender's number * 2 - plus one the first time, with the name
    /// ([varint length][utf8]) after it
    /// </summary>
    static void Write(PooledBuffer output, in Waiting packet, Dictionary<string, int> numbers)
    {
        if (packet.From == null)
        {
            WriteVarInt(output, 0);
        }
        else if (numbers.TryGetValue(packet.From, out var number))
        {
            WriteVarInt(output, (uint)number * 2);
        }
        else
        {
            // the other side keeps what it is told: past the limit it starts over, as this side does
            if (numbers.Count == MaxNames)
                numbers.Clear();
            numbers[packet.From] = numbers.Count + 1;
            WriteVarInt(output, (uint)numbers.Count * 2 + 1);
            var length = Encoding.UTF8.GetByteCount(packet.From);
            WriteVarInt(output, (uint)length);
            Encoding.UTF8.GetBytes(packet.From, output.GetSpan(length));
            output.Advance(length);
        }
        packet.Data.CopyTo(output.GetSpan(packet.Data.Length));
        output.Advance(packet.Data.Length);
    }


    static void WriteVarInt(PooledBuffer output, uint value) => output.Advance(VarInt.Write(output.GetSpan(VarInt.MaxSize), value));


    // on the link's receive loop: never waits
    void Arrived(ReadOnlyMemory<byte> message)
    {
        if (!this.TryRead(message, out var packet) || packet.Data.Length > this.MaxPacketSize)
        {
            var problem = new HubProtocolException("Unreadable media packet");
            this.lane?.Stop(problem);
            return;
        }

        // live never makes the sender wait for this side's reader
        if (this.Mode == HubMediaMode.Live)
            this.lane?.Consumed(message.Length);
        else
            this.lane?.Consumed(message.Length - packet.Data.Length - PerMessage);
        this.inbox.Writer.TryWrite(packet);
    }


    // a lane counts this much for every message, on top of its bytes
    const int PerMessage = 8;


    bool TryRead(ReadOnlyMemory<byte> message, out HubMediaPacket packet)
    {
        packet = default;
        var span = message.Span;
        var at = 0;
        if (!VarInt.TryRead(span, ref at, out var tag))
            return false;

        string? from = null;
        var number = (int)(tag >> 1);
        if (tag % 2 == 1)
        {
            if (!VarInt.TryRead(span, ref at, out var length) || length > (uint)(span.Length - at) || length > 1024)
                return false;
            if (number == 1)
                this.names.Clear();
            if (number != this.names.Count + 1 || number > MaxNames)
                return false;

            from = Encoding.UTF8.GetString(span.Slice(at, (int)length));
            at += (int)length;
            this.names.Add(from);
        }
        else if (tag > 0)
        {
            if (number > this.names.Count)
                return false;
            from = this.names[number - 1];
        }
        packet = new HubMediaPacket(from, message[at..]);
        return true;
    }


    readonly record struct Waiting(string? From, byte[] Data, long At);
}
