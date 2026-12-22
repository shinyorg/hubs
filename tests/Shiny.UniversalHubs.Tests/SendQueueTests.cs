using System.Diagnostics;
using System.Threading.Channels;

namespace Shiny.UniversalHubs.Tests;

/// <summary>
/// What a slow link sends first, what it drops, and how much it lets out before the other side has read it
/// </summary>
public class SendQueueTests
{
    static readonly Func<PeerSendQueue.Lane, bool> NothingPartway = _ => false;

    static PeerSend Push(string name, byte value, HubDelivery delivery = HubDelivery.Reliable, object? key = null)
        => new(PeerMessageKind.Push, 0, name, new[] { value }) { Delivery = new HubMessageDelivery(delivery, key) };

    static List<(string? Name, byte Value)> Drain(PeerSendQueue queue)
    {
        var sent = new List<(string?, byte)>();
        while (queue.TryTake(null, NothingPartway, out var item))
            sent.Add((item.Message.Name, item.Message.Payload.Length == 0 ? (byte)0 : item.Message.Payload.Span[0]));
        return sent;
    }


    [Fact]
    public void ANewerStateTakesTheOlderOnesPlace()
    {
        var queue = new PeerSendQueue(1024);
        queue.TryAdd(Push("Moved", 1, HubDelivery.Latest, "a"));
        queue.TryAdd(Push("Moved", 2, HubDelivery.Latest, "b"));
        queue.TryAdd(Push("Moved", 3, HubDelivery.Latest, "a"));
        queue.TryAdd(Push("World", 4, HubDelivery.Unreliable));
        queue.TryAdd(Push("World", 5, HubDelivery.Unreliable));

        Assert.Equal([("Moved", (byte)3), ("Moved", (byte)2), ("World", (byte)5)], Drain(queue));
    }


    [Fact]
    public void EveryReliableMessageGoesInOrderBetweenStates()
    {
        var queue = new PeerSendQueue(1024);
        for (byte i = 1; i <= 3; i++)
        {
            queue.TryAdd(Push("Scored", i));
            queue.TryAdd(Push("Moved", (byte)(i + 10), HubDelivery.Latest, (int)i));
        }
        queue.TryAdd(new PeerSend(PeerMessageKind.Pong, 1, null, default));

        var sent = Drain(queue);
        Assert.Null(sent[0].Name);
        // turns, so neither starves the other
        Assert.Equal(["Moved", "Scored", "Moved", "Scored", "Moved", "Scored"], sent.Skip(1).Select(x => x.Name));
        Assert.Equal([1, 2, 3], sent.Where(x => x.Name == "Scored").Select(x => (int)x.Value));
    }


    [Fact]
    public void ReliableMessagesOverTheLimitAreRefusedAndStateIsnt()
    {
        var queue = new PeerSendQueue(100);
        var large = new PeerSend(PeerMessageKind.Push, 0, "Large", new byte[90]);
        Assert.True(queue.TryAdd(large));
        Assert.Throws<PeerQueueFullException>(() => queue.TryAdd(large));
        Assert.True(queue.TryAdd(Push("Moved", 1, HubDelivery.Latest)));

        queue.Clear();
        Assert.Equal(0, queue.QueuedBytes);
        Assert.True(queue.TryAdd(large));
    }


    [Fact]
    public void AClosingQueueSendsWhatMustArriveAndDropsState()
    {
        var queue = new PeerSendQueue(1024);
        queue.TryAdd(Push("Moved", 1, HubDelivery.Latest));
        queue.TryAdd(Push("Scored", 2));
        queue.Complete();

        Assert.False(queue.TryAdd(Push("Scored", 3)));
        Assert.False(queue.IsFinished);
        Assert.Equal([("Scored", (byte)2)], Drain(queue));
        Assert.True(queue.IsFinished);
    }


    [Fact]
    public void StateWaitsWhileTheLinkIsBehind()
    {
        var flight = new FlightWindow();
        var second = Stopwatch.Frequency;
        var now = second * 100;

        Assert.True(flight.Sending(100, true, false, now));
        flight.Answered(now + second / 100);

        now += second;
        Assert.True(flight.Sending(100, true, false, now));
        Assert.True(flight.MayFollow(now + second / 50));
        Assert.False(flight.MayFollow(now + second / 10));

        flight.Answered(now + second / 5);
        Assert.True(flight.MayFollow(now + second / 5));
    }


    [Fact]
    public void TheWindowShrinksOnASlowLinkAndGrowsOnAFastOne()
    {
        var flight = new FlightWindow();
        var second = Stopwatch.Frequency;
        var now = second * 100;

        // answers come at once, and there is always more to send than the window takes
        for (var i = 0; i < 4; i++)
        {
            Assert.True(flight.Sending(flight.Window, false, false, now));
            Assert.False(flight.HasRoom);
            now += second / 1000;
            flight.Answered(now);
        }
        Assert.Equal(FlightWindow.StartWindow * 16, flight.Window);

        for (var i = 0; i < 10; i++)
        {
            Assert.True(flight.Sending(flight.Window, false, false, now));
            now += second / 2;
            flight.Answered(now);
        }
        Assert.Equal(FlightWindow.MinWindow, flight.Window);
    }


    [Theory]
    [InlineData(0u, 1)]
    [InlineData(127u, 1)]
    [InlineData(128u, 2)]
    [InlineData(UInt32.MaxValue, 5)]
    public void VarIntsRoundTrip(uint value, int size)
    {
        var bytes = new byte[VarInt.MaxSize];
        Assert.Equal(size, VarInt.Size(value));
        Assert.Equal(size, VarInt.Write(bytes, value));

        var at = 0;
        Assert.True(VarInt.TryRead(bytes, ref at, out var read));
        Assert.Equal((value, size), (read, at));

        // cut off, and too large for 32 bits
        at = 0;
        Assert.False(VarInt.TryRead(bytes.AsSpan(0, size - 1), ref at, out _));
        at = 0;
        Assert.False(VarInt.TryRead([0xFF, 0xFF, 0xFF, 0xFF, 0x1F], ref at, out _));
    }


    [Fact]
    public void MessagesCarryANumberInPlaceOfTheirName()
    {
        string[] names = ["Steer", "World"];
        var named = PeerProtocol.Encode(new PeerSend(PeerMessageKind.Push, 0, "World", new byte[] { 7 }));
        var numbered = PeerProtocol.Encode(new PeerSend(PeerMessageKind.Push, 0, "World", new byte[] { 7 }) { Number = 2 });
        Assert.Equal(5, numbered.Length);
        Assert.Equal(named.Length - 5, numbered.Length);

        foreach (var bytes in new[] { named, numbered })
        {
            var message = PeerProtocol.Decode(bytes, names);
            Assert.Equal((PeerMessageKind.Push, "World", 7), (message.Kind, message.Name, message.Payload.Span[0]));
        }

        // a number nobody gave out
        Assert.Throws<HubProtocolException>(() => PeerProtocol.Decode(numbered));
        Assert.Throws<HubProtocolException>(() => PeerProtocol.Decode(numbered, ["Steer"]));
    }


    // ---- two connections, back to back ----

    [Fact]
    public async Task ALargeMessageDoesntHoldUpState()
    {
        await using var pair = new Pair();
        pair.ToRight.Pause();
        var large = new byte[200 * 1024];
        Random.Shared.NextBytes(large);
        pair.Left.Send(new PeerSend(PeerMessageKind.Push, 0, "Large", large));
        pair.Left.Send(new PeerSend(PeerMessageKind.Push, 0, "After", default));
        pair.Left.Send(Push("Moved", 1, HubDelivery.Latest));
        pair.ToRight.Resume();

        var received = await pair.ReceivedOnRight(3);
        Assert.Equal(["Moved", "Large", "After"], received.Select(x => x.Name));
        Assert.Equal(large, received[1].Payload.ToArray());
    }


    [Fact]
    public async Task WhatWaitsTogetherSharesAFrame()
    {
        await using var pair = new Pair();
        pair.ToRight.Pause();
        for (byte i = 0; i < 50; i++)
            pair.Left.Send(Push("Scored", i));
        pair.ToRight.Resume();

        var received = await pair.ReceivedOnRight(50);
        Assert.Equal(Enumerable.Range(0, 50), received.Select(x => (int)x.Payload.Span[0]));
        Assert.True(pair.ToRight.Count <= 3, $"{pair.ToRight.Count} frames for 50 small messages");
    }


    [Fact]
    public async Task AStalledPeerIsOnlySentTheNewestStateOnceItReadsAgain()
    {
        await using var pair = new Pair();
        pair.Left.Send(Push("Moved", 0, HubDelivery.Latest));
        await pair.ReceivedOnRight(1);

        // the pipe takes whatever it is given, as an operating system does, and nothing comes out of it
        pair.ToRight.Stall();
        var stalled = Stopwatch.StartNew();
        byte last = 0;
        while (stalled.Elapsed < TimeSpan.FromMilliseconds(600))
        {
            pair.Left.Send(Push("Moved", ++last, HubDelivery.Latest));
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        pair.ToRight.Release();

        await WaitFor(() => pair.Received.LastOrDefault().Payload is { Length: > 0 } payload && payload.Span[0] == last);
        Assert.True(pair.Received.Count < last / 2, $"{pair.Received.Count} of {last} states went out during the stall");
    }


    [Theory]
    [InlineData(new byte[] { 6, 5, 1 })]             // a batch whose frame is longer than the batch
    [InlineData(new byte[] { 6, 0 })]                // an empty frame in one
    [InlineData(new byte[] { 6, 2, 6, 0 })]          // a batch in a batch
    [InlineData(new byte[] { 6, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF })]
    [InlineData(new byte[] { 8 })]                   // a part of no lane
    [InlineData(new byte[] { 9, 200, 1 })]           // a lane that isn't one
    public async Task FramesThatCantBeReadCloseTheConnection(byte[] frame)
    {
        await using var pair = new Pair();
        pair.ToRight.Write(frame);
        await WaitFor(() => pair.RightClosed);
        Assert.Empty(pair.Received);
    }


    [Fact]
    public async Task PartsOfAMessageOverTheLimitCloseTheConnection()
    {
        await using var pair = new Pair(maxMessageSize: 1000);
        var part = new byte[602];
        (part[0], part[1]) = (8, 2);
        pair.ToRight.Write(part);
        pair.ToRight.Write(part);
        await WaitFor(() => pair.RightClosed);
    }


    static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
            await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.True(condition(), "condition not met in time");
    }


    sealed class Pair : IAsyncDisposable, IPeerConnectionHandler
    {
        readonly List<PeerMessage> received = new();
        volatile bool rightClosed;

        public Pair(int maxMessageSize = WebSocketPeerConnection.DefaultMaxMessageSize)
        {
            this.Left = new WebSocketPeerConnection("right", new Frames(this.ToLeft, this.ToRight), null);
            this.Right = new WebSocketPeerConnection("left", new Frames(this.ToRight, this.ToLeft), null, maxMessageSize: maxMessageSize);
            this.Left.Start(new Ignore());
            this.Right.Start(this);
        }

        public Pipe ToRight { get; } = new();
        public Pipe ToLeft { get; } = new();
        public WebSocketPeerConnection Left { get; }
        public WebSocketPeerConnection Right { get; }
        public bool RightClosed => this.rightClosed;

        public List<PeerMessage> Received
        {
            get
            {
                lock (this.received)
                    return this.received.ToList();
            }
        }

        public async Task<List<PeerMessage>> ReceivedOnRight(int count)
        {
            await WaitFor(() => this.Received.Count >= count);
            return this.Received;
        }

        void IPeerConnectionHandler.Received(ReadOnlyMemory<byte> message)
        {
            lock (this.received)
                this.received.Add(PeerProtocol.Decode(message));
        }
        public void FileProgress(string name, double fraction) { }
        public void FileReceived(string name, string? path, Exception? error) { }
        public void Closed() => this.rightClosed = true;

        public async ValueTask DisposeAsync()
        {
            this.ToRight.Resume();
            this.ToRight.Release();
            this.Left.Dispose();
            this.Right.Dispose();
            await Task.WhenAll(this.Left.Completion, this.Right.Completion).WaitAsync(TimeSpan.FromSeconds(10));
        }
    }


    sealed class Ignore : IPeerConnectionHandler
    {
        public void Received(ReadOnlyMemory<byte> message) { }
        public void FileProgress(string name, double fraction) { }
        public void FileReceived(string name, string? path, Exception? error) { }
        public void Closed() { }
    }


    /// <summary>
    /// One direction. Paused, a send waits; stalled, sends go in and nothing comes out.
    /// </summary>
    sealed class Pipe
    {
        readonly Channel<byte[]> frames = Channel.CreateUnbounded<byte[]>();
        volatile TaskCompletionSource open = Completed();
        volatile TaskCompletionSource flowing = Completed();
        int count;

        public int Count => Volatile.Read(ref this.count);
        public void Pause() => this.open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Resume() => this.open.TrySetResult();
        public void Stall() => this.flowing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Release() => this.flowing.TrySetResult();

        public void Write(byte[] frame) => this.frames.Writer.TryWrite(frame);
        public void End() => this.frames.Writer.TryComplete();

        public async ValueTask Send(byte[] frame, CancellationToken cancellationToken)
        {
            await this.open.Task.WaitAsync(cancellationToken);
            Interlocked.Increment(ref this.count);
            this.Write(frame);
        }

        public async ValueTask<byte[]?> Read(CancellationToken cancellationToken)
        {
            if (!await this.frames.Reader.WaitToReadAsync(cancellationToken))
                return null;

            await this.flowing.Task.WaitAsync(cancellationToken);
            return await this.frames.Reader.ReadAsync(cancellationToken);
        }

        static TaskCompletionSource Completed()
        {
            var done = new TaskCompletionSource();
            done.SetResult();
            return done;
        }
    }


    sealed class Frames(Pipe input, Pipe output) : IWebSocketFrames
    {
        public ValueTask Send(ReadOnlyMemory<byte> message, CancellationToken cancellationToken) => output.Send(message.ToArray(), cancellationToken);
        public ValueTask<byte[]?> Receive(CancellationToken cancellationToken) => input.Read(cancellationToken);

        public ValueTask Close(CancellationToken cancellationToken)
        {
            output.End();
            return ValueTask.CompletedTask;
        }
    }
}


/// <summary>
/// On their own: a send counts in the hub's meter, and another test's listener would allocate on this thread
/// </summary>
[Collection(HostileInput.Name)]
public class SendQueueAllocationTests
{
    [Fact]
    public void SendingStateAllocatesNothing()
    {
        // what a game's host does for each client, many times a second. The key is boxed by the contract's push, once.
        var queue = new PeerSendQueue(1024 * 1024);
        object key = 3;
        var state = new PeerSend(PeerMessageKind.Push, 0, "Moved", new byte[200]) { Number = 4, Delivery = new HubMessageDelivery(HubDelivery.Latest, key) };
        var output = new byte[1024];
        void Send(int times)
        {
            for (var i = 0; i < times; i++)
            {
                queue.TryAdd(state);
                queue.TryAdd(state);
                if (!queue.TryTake(1024, static _ => false, out var item))
                    throw new InvalidOperationException("nothing to send");
                PeerProtocol.Write(item.Message, output);
            }
        }

        // the best of a few: under memory pressure the shared ArrayPool drops what it holds, and the next rent allocates.
        // On its own: a replaced state counts in the hub's meter, and a test listening to it at the same time allocates here
        Send(100);
        var least = long.MaxValue;
        for (var round = 0; round < 5 && least > 1000; round++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            Send(1000);
            least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        Assert.InRange(least, 0, 1000);
    }
}
