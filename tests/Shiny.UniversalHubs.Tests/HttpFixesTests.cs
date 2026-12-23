using System.Net.WebSockets;
using System.Threading.Channels;

namespace Shiny.UniversalHubs.Tests;

/// <summary>
/// The WebSocket peer link on its own: malformed frames, how it closes, and the client's message limit
/// </summary>
public class HttpFixesTests
{
    const byte KindMessage = 1;
    const byte KindBatch = 6;
    const byte KindAnswer = 7;
    const byte KindPart = 8;
    const byte AsksForAnswer = 0x80;


    static async Task WaitFor(Func<bool> condition, int timeoutMs = 5000)
    {
        for (var i = 0; i < timeoutMs / 20 && !condition(); i++)
            await Task.Delay(20);
        Assert.True(condition(), "condition not met in time");
    }


    static (WebSocketPeerConnection Connection, FakeFrames Frames, RecordingHandler Handler) Open()
    {
        var frames = new FakeFrames();
        var connection = new WebSocketPeerConnection("peer", frames, null);
        var handler = new RecordingHandler();
        connection.Start(handler);
        return (connection, frames, handler);
    }


    // ---- liveness ----

    static readonly PeerLiveness Quick = new(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(150));

    static (WebSocketPeerConnection Connection, FakeFrames Frames, RecordingHandler Handler) Watched()
    {
        var frames = new FakeFrames();
        var connection = new WebSocketPeerConnection("peer", frames, null, liveness: Quick);
        var handler = new RecordingHandler();
        connection.Start(handler);
        return (connection, frames, handler);
    }


    [Fact]
    public async Task AQuietLinkAsksForAnAnswerAndStaysOpenWhileItGetsOne()
    {
        var (connection, frames, handler) = Watched();
        frames.Answers = true;

        await WaitFor(() => frames.Sent.Count(x => x is [KindBatch | AsksForAnswer]) >= 3);
        Assert.False(handler.IsClosed);
        connection.Dispose();
    }


    [Fact]
    public async Task ALinkWithNoAnswerIsGivenUp()
    {
        var (connection, frames, handler) = Watched();

        await WaitFor(() => handler.IsClosed);
        Assert.Contains(frames.Sent, x => x is [KindBatch | AsksForAnswer]);
        await connection.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }


    // a probe that can't go out (the send is stuck, as on a dead socket) still ends the link, with the interval on top
    [Fact]
    public async Task AProbeStuckBehindABlockedSendStillGivesTheLinkUp()
    {
        var frames = new FakeFrames { SendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var connection = new WebSocketPeerConnection("peer", frames, null, liveness: Quick);
        var handler = new RecordingHandler();
        connection.Start(handler);

        await WaitFor(() => frames.Waiting > 0);
        await WaitFor(() => handler.IsClosed);
        frames.SendGate.SetResult();
        await connection.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }


    // a busy host proves it is there with what it sends: an answer stuck behind its data doesn't end the link
    [Fact]
    public async Task ALinkThatKeepsBringingDataStaysOpenWithoutAnswers()
    {
        var (connection, frames, handler) = Watched();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(1))
        {
            frames.Deliver([KindMessage, 1]);
            await Task.Delay(40, TestContext.Current.CancellationToken);
        }

        // a slow machine may let a gap run past the interval and ask - what counts is that the link, never answered, stays
        Assert.False(handler.IsClosed);
        connection.Dispose();
    }


    [Fact]
    public async Task WithoutLivenessAQuietLinkSendsNothing()
    {
        var (connection, frames, handler) = Open();
        await Task.Delay(400, TestContext.Current.CancellationToken);
        Assert.Empty(frames.Sent);
        Assert.False(handler.IsClosed);
        connection.Dispose();
    }


    // an older peer may still send the retired file frames (kinds 2 to 5): they are passed over, not taken for an attack
    [Fact]
    public async Task RetiredFileFramesAreIgnored()
    {
        var (connection, frames, handler) = Open();
        frames.Deliver([2, 0, 1, (byte)'f', 0, 0, 0, 0, 0, 0, 0, 10]);
        frames.Deliver([3, 0, 1, (byte)'f', 1, 2, 3]);
        frames.Deliver([KindMessage, 42]);

        await WaitFor(() => handler.Messages.Count == 1);
        Assert.Equal([42], handler.Messages[0]);
        Assert.False(handler.IsClosed);
        connection.Dispose();
    }


    public static TheoryData<byte[]> MalformedFrames => new()
    {
        new byte[] { KindBatch, 10, KindMessage },     // a length past the end
        new byte[] { KindBatch, 2, KindBatch, 0 },     // a batch in a batch
        new byte[] { KindPart },                       // no lane
        new byte[] { KindPart, 255, 1 }                // a lane that doesn't exist
    };


    [Theory]
    [MemberData(nameof(MalformedFrames))]
    public async Task MalformedFrameClosesTheConnection(byte[] frame)
    {
        var (connection, frames, handler) = Open();
        frames.Deliver(frame);

        await WaitFor(() => handler.IsClosed);
        await connection.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Empty(handler.Messages);
    }


    [Fact]
    public async Task ClosingSendsWhatIsQueuedThenTheCloseFrame()
    {
        var (connection, frames, _) = Open();
        // a receive must be waiting for there to be one to cancel - on a slow runner the loop could start after the close
        await WaitFor(() => frames.Receiving > 0);
        frames.SendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Send([1, 2, 3]);
        // on its way before the next is queued - together they would share a frame
        await WaitFor(() => frames.Waiting > 0);
        connection.Send([4, 5, 6]);
        connection.Dispose();
        frames.SendGate.SetResult();

        await connection.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(2, frames.Sent.Count);
        Assert.Equal([KindMessage, 4, 5, 6], frames.Sent[1]);

        // the close frame goes out before the receive is cancelled (which aborts a ClientWebSocket)
        Assert.Equal(["sent", "sent", "close", "receive-cancelled"], frames.Events);
    }


    // found by the device tests: Send only queues, so a hub stream over the Bluetooth L2CAP link queued seconds of items
    // and a call after cancelling it waited behind them all. WaitForRoom holds a producer back once a little is queued.
    [Fact]
    public async Task WaitForRoomHoldsAProducerBackUntilTheSocketDrains()
    {
        var (connection, frames, _) = Open();
        frames.Answers = true;
        frames.SendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var message = new byte[1024];

        // what fits under the limit goes straight in
        await connection.WaitForRoom(TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        for (var i = 0; i <= WebSocketPeerConnection.SendHighWater / message.Length; i++)
            connection.Send(message);
        Assert.True(connection.QueuedBytes > WebSocketPeerConnection.SendHighWater);

        var room = connection.WaitForRoom(TestContext.Current.CancellationToken).AsTask();
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.False(room.IsCompleted);

        frames.SendGate.SetResult();
        await room.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await WaitFor(() => connection.QueuedBytes == 0);
        connection.Dispose();
    }


    [Fact]
    public async Task WaitForRoomLetsGoWhenTheConnectionCloses()
    {
        var (connection, frames, _) = Open();
        frames.SendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        for (var i = 0; i <= WebSocketPeerConnection.SendHighWater / 1024; i++)
            connection.Send(new byte[1024]);

        var room = connection.WaitForRoom(TestContext.Current.CancellationToken).AsTask();
        connection.Dispose();
        frames.SendGate.SetResult();

        await room.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }


    [Fact]
    public async Task ClientClosesOnAMessageOverTheLimit()
    {
        var socket = new FloodingWebSocket();
        var frames = new HttpClientTransport.ClientFrames(socket, null, 100 * 1024, null);

        var message = await frames.Receive(TestContext.Current.CancellationToken);

        Assert.Null(message);
        Assert.Equal(WebSocketCloseStatus.MessageTooBig, socket.ClosedWith);
        Assert.True(socket.Received <= 100 * 1024 + 16 * 1024);
    }


    [Fact]
    public async Task ClientReceivesWholeAndFragmentedMessages()
    {
        var socket = new FloodingWebSocket();
        socket.Script.Enqueue(([1, 2, 3], true));
        socket.Script.Enqueue(([4, 5], false));
        socket.Script.Enqueue(([6], true));
        var frames = new HttpClientTransport.ClientFrames(socket, null, 1024, null);

        Assert.Equal([1, 2, 3], await frames.Receive(TestContext.Current.CancellationToken));
        Assert.Equal([4, 5, 6], await frames.Receive(TestContext.Current.CancellationToken));
    }


    sealed class RecordingHandler : IPeerConnectionHandler
    {
        readonly List<byte[]> messages = new();
        volatile bool closed;

        public List<byte[]> Messages
        {
            get
            {
                lock (this.messages)
                    return this.messages.ToList();
            }
        }

        public bool IsClosed => this.closed;

        public void Received(ReadOnlyMemory<byte> message)
        {
            lock (this.messages)
                this.messages.Add(message.ToArray());
        }

        public void Closed() => this.closed = true;
    }


    sealed class FakeFrames : IWebSocketFrames
    {
        readonly Channel<byte[]> inbound = Channel.CreateUnbounded<byte[]>();
        readonly List<byte[]> sent = new();
        readonly List<string> events = new();
        int waiting;

        public TaskCompletionSource? SendGate { get; set; }

        /// <summary>
        /// Says what it has read when it is asked, as every real peer does - more than 16 KB waits for it
        /// </summary>
        public bool Answers { get; set; }
        public int Waiting => Volatile.Read(ref this.waiting);

        int receiving;
        // receives started - the connection's receive loop runs on the thread pool, so a test can wait for it to be listening
        public int Receiving => Volatile.Read(ref this.receiving);

        public List<byte[]> Sent
        {
            get
            {
                lock (this.sent)
                    return this.sent.ToList();
            }
        }

        public List<string> Events
        {
            get
            {
                lock (this.events)
                    return this.events.ToList();
            }
        }

        public void Deliver(byte[] frame) => this.inbound.Writer.TryWrite(frame);

        void Log(string entry)
        {
            lock (this.events)
                this.events.Add(entry);
        }

        public async ValueTask Send(ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
        {
            if (this.SendGate is { } gate)
            {
                Interlocked.Increment(ref this.waiting);
                await gate.Task.WaitAsync(cancellationToken);
            }
            lock (this.sent)
                this.sent.Add(message.ToArray());
            this.Log("sent");
            if (this.Answers && (message.Span[0] & AsksForAnswer) != 0)
                this.Deliver([KindAnswer]);
        }

        public async ValueTask<byte[]?> Receive(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref this.receiving);
            try
            {
                return await this.inbound.Reader.ReadAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                this.Log("receive-cancelled");
                throw;
            }
        }

        public ValueTask Close(CancellationToken cancellationToken)
        {
            this.Log("close");
            return ValueTask.CompletedTask;
        }
    }


    /// <summary>
    /// Plays its script, then sends one message that never ends, 16 KB at a time
    /// </summary>
    sealed class FloodingWebSocket : WebSocket
    {
        WebSocketState state = WebSocketState.Open;

        public Queue<(byte[] Data, bool EndOfMessage)> Script { get; } = new();
        public WebSocketCloseStatus? ClosedWith { get; private set; }
        public long Received { get; private set; }

        public override WebSocketCloseStatus? CloseStatus => this.ClosedWith;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => this.state;
        public override string? SubProtocol => null;

        public override void Abort() => this.state = WebSocketState.Aborted;

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
            => this.CloseOutputAsync(closeStatus, statusDescription, cancellationToken);

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            this.ClosedWith = closeStatus;
            this.state = WebSocketState.CloseSent;
            return Task.CompletedTask;
        }

        public override void Dispose() => this.state = WebSocketState.Closed;

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            if (this.Script.TryDequeue(out var next))
            {
                next.Data.CopyTo(buffer.AsSpan());
                return Task.FromResult(new WebSocketReceiveResult(next.Data.Length, WebSocketMessageType.Binary, next.EndOfMessage));
            }

            var count = Math.Min(16 * 1024, buffer.Count);
            this.Received += count;
            return Task.FromResult(new WebSocketReceiveResult(count, WebSocketMessageType.Binary, false));
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }
}
