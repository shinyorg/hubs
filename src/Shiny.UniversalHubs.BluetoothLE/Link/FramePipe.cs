using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Shiny.UniversalHubs.Protocol;

namespace Shiny.UniversalHubs;

/// <summary>
/// The peer link over the GATT characteristic: each message is a <see cref="FrameKind.Peer"/> message in frames. Paired
/// devices use it when there is no L2CAP link; files, media and resumes then work as they do on that one.
/// </summary>
internal sealed class FramePipe : PeerConnectionBase
{
    /// <summary>
    /// The least a side has to be able to put together again: a frame of the link inside, sealed
    /// </summary>
    public const int MinPayloadSize = 48 * 1024;

    readonly Func<byte[], CancellationToken, Task> send;
    readonly Func<Task>? closing;
    readonly ILogger? logger;
    readonly Channel<byte[]> outgoing = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    readonly CancellationTokenSource lifetime = new();
    readonly TaskCompletionSource finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly object gate = new();
    TaskCompletionSource? idle;
    int waiting;
    int disposed;


    /// <param name="send">Sends one message, however many frames it takes</param>
    /// <param name="closing">Lets the link go, once what is queued has gone or can't</param>
    public FramePipe(string remoteName, Func<byte[], CancellationToken, Task> send, Func<Task>? closing, ILogger? logger)
    {
        this.RemoteName = remoteName;
        this.send = send;
        this.closing = closing;
        this.logger = logger;
        _ = Task.Run(this.SendLoop);
    }


    public override string RemoteName { get; }

    /// <summary>
    /// Done once the pipe has closed and let its link go (on the client: unsubscribed)
    /// </summary>
    public Task Finished => this.finished.Task;

    public void Deliver(ReadOnlyMemory<byte> message) => this.RaiseReceived(message);


    public override void Send(byte[] message)
    {
        lock (this.gate)
            this.waiting++;
        if (this.outgoing.Writer.TryWrite(message))
            return;

        this.Sent();
        throw new HubDisconnectedException("The connection has closed");
    }


    // GATT is slow and has its own queue: nothing more until this has gone
    public override async ValueTask WaitForRoom(CancellationToken cancellationToken)
    {
        Task wait;
        lock (this.gate)
        {
            if (this.waiting == 0)
                return;
            this.idle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            wait = this.idle.Task;
        }
        await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
    }


    void Sent()
    {
        TaskCompletionSource? done = null;
        lock (this.gate)
        {
            if (--this.waiting == 0)
            {
                done = this.idle;
                this.idle = null;
            }
        }
        done?.TrySetResult();
    }


    async Task SendLoop()
    {
        try
        {
            await foreach (var message in this.outgoing.Reader.ReadAllAsync(this.lifetime.Token).ConfigureAwait(false))
            {
                await this.send(message, this.lifetime.Token).ConfigureAwait(false);
                this.Sent();
            }
        }
        catch (Exception ex)
        {
            this.logger?.LogDebug(ex, "Sending to {Peer} stopped", this.RemoteName);
        }

        this.outgoing.Writer.TryComplete();
        TaskCompletionSource? stuck;
        lock (this.gate)
        {
            stuck = this.idle;
            this.idle = null;
            this.waiting = 0;
        }
        stuck?.TrySetResult();
        this.RaiseClosed();
        try
        {
            if (this.closing != null)
                await this.closing().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.logger?.LogDebug(ex, "The link to {Peer} did not close cleanly", this.RemoteName);
        }
        this.finished.TrySetResult();
    }


    /// <summary>
    /// The link under it has gone
    /// </summary>
    public void Lost()
    {
        this.outgoing.Writer.TryComplete();
        this.lifetime.Cancel();
    }


    public override void Dispose()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) == 1)
            return;

        // what is queued still goes, a goodbye above all - for a moment
        this.outgoing.Writer.TryComplete();
        this.lifetime.CancelAfter(WebSocketPeerConnection.CloseTimeout);
    }


    /// <summary>
    /// The client's end, on a link it opens
    /// </summary>
    public static async Task<FramePipe> Open(FrameLink link, string remoteName, HubProtocolOptions options, ILogger? logger, CancellationToken cancellationToken)
    {
        var receiver = new Receiver(options, logger);
        var mtu = 0;
        var nextId = 0;
        try
        {
            mtu = await link.Open(receiver, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await link.Close(true).ConfigureAwait(false);
            throw;
        }

        var pipe = new FramePipe(
            remoteName,
            async (message, ct) =>
            {
                foreach (var frame in FrameCodec.Encode(FrameKind.Peer, (ushort)(++nextId & 0x7FFF), null, message, FrameCodec.GetFrameSize(mtu)))
                    await link.Write(frame, ct).ConfigureAwait(false);
            },
            () => link.Close(!receiver.IsLost),
            logger
        );
        receiver.Attach(pipe);
        return pipe;
    }


    sealed class Receiver(HubProtocolOptions options, ILogger? logger) : IFrameReceiver
    {
        readonly MessageReassembler reassembler = new(Math.Max(options.MaxPayloadSize, MinPayloadSize), options.ReassemblyTimeout, options.MaxPartialMessages);
        FramePipe? pipe;

        public bool IsLost { get; private set; }

        public void Attach(FramePipe attached)
        {
            Volatile.Write(ref this.pipe, attached);
            if (this.IsLost)
                attached.Lost();
        }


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
                Volatile.Read(ref this.pipe)?.Lost();
                return;
            }

            // the host speaks when spoken to, so the pipe is there. A host that knows nothing of it answers with something else.
            if (message?.Kind == FrameKind.Peer)
                Volatile.Read(ref this.pipe)?.Deliver(message.Payload);
            else if (message != null)
                Volatile.Read(ref this.pipe)?.Lost();
        }


        public void OnLinkLost(HubDisconnect drop)
        {
            this.IsLost = true;
            Volatile.Read(ref this.pipe)?.Lost();
        }
    }
}
