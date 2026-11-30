using System.Buffers.Binary;
using System.Reactive.Threading.Tasks;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Shiny.BluetoothLE;

namespace Shiny.UniversalHubs;

/// <summary>
/// The kinds of frame on the Bluetooth L2CAP link. Part of the peer-link wire (<see cref="PeerProtocol.Version"/>):
/// never renumber.
/// </summary>
internal enum BleLinkFrameKind : byte
{
    // client -> host: a new channel, body = [link version]. The host answers a version it doesn't speak with Close.
    Open = 0x01,

    // both: one message of a channel's WebSocketPeerConnection
    Message = 0x02,

    // both: the channel is over
    Close = 0x03
}


/// <summary>
/// The Bluetooth L2CAP link: one L2CAP channel per device carrying the peer-link session HTTP, Multipeer and Nearby use,
/// one logical channel per hub connection. Discovery stays on the advertisement; the host's link PSM is read from a GATT
/// characteristic in each hub service (<see cref="CharacteristicUuid"/>), and a host without it (older, or with the link
/// off) is used over GATT frames as before.
/// </summary>
internal static class BleLinkProtocol
{
    /// <summary>
    /// The version of the link's framing, sent in every Open and in the GATT link record
    /// </summary>
    public const byte Version = 1;

    /// <summary>
    /// The readable characteristic in each hub service holding the link record: [version][PSM, u16 LE][secure]
    /// </summary>
    public const string CharacteristicUuid = "e9a6f2b1-4c7d-4a35-9b1e-6d2f0c8a5e71";

    /// <summary>
    /// [length of the rest, u32 LE][kind][channel, u32 LE]
    /// </summary>
    public const int HeaderSize = 4 + 1 + 4;

    // the largest WebSocketPeerConnection frame is a 32 KB file chunk and its name, or a hub message
    public static int MaxFrameSize(HubProtocolOptions options) => Math.Max(options.MaxPayloadSize, WebSocketPeerConnection.FileChunkSize) + 64 * 1024;


    public static byte[] EncodeInfo(ushort psm, bool secure)
    {
        var info = new byte[4];
        info[0] = Version;
        BinaryPrimitives.WriteUInt16LittleEndian(info.AsSpan(1), psm);
        info[3] = secure ? (byte)1 : (byte)0;
        return info;
    }


    /// <summary>
    /// The host's link PSM - null when it has none, or speaks another version of the link
    /// </summary>
    public static (ushort Psm, bool Secure)? DecodeInfo(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4 || data[0] != Version)
            return null;

        var psm = BinaryPrimitives.ReadUInt16LittleEndian(data[1..]);
        return psm == 0 ? null : (psm, data[3] == 1);
    }


    public static byte[] Frame(BleLinkFrameKind kind, uint channel, ReadOnlySpan<byte> body)
    {
        var frame = new byte[HeaderSize + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)(1 + 4 + body.Length));
        frame[4] = (byte)kind;
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(5), channel);
        body.CopyTo(frame.AsSpan(HeaderSize));
        return frame;
    }
}


/// <summary>
/// One L2CAP channel to a device, split into logical channels - one per hub connection, each the message pipe of a
/// <see cref="WebSocketPeerConnection"/>. Clients open channels; the host accepts them. Frames are written whole and in
/// order by one writer; the byte stream is reassembled into frames however the radio cuts it up.
/// </summary>
internal sealed class BleLink : IDisposable
{
    readonly L2CapChannel l2cap;
    readonly bool isHost;
    readonly int maxFrameSize;
    readonly ILogger? logger;
    readonly Action<BleLinkChannel>? accepted;
    readonly object gate = new();
    readonly Dictionary<uint, BleLinkChannel> channels = new();
    readonly Channel<(byte[] Frame, TaskCompletionSource? Sent)> outgoing = Channel.CreateUnbounded<(byte[], TaskCompletionSource?)>(new UnboundedChannelOptions { SingleReader = true });
    readonly CancellationTokenSource lifetime = new();
    readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly IDisposable subscription;
    byte[] buffer = new byte[4096];
    int buffered;
    uint nextChannel;
    int disposed;


    /// <param name="remoteName">The device at the other end, for logs</param>
    /// <param name="l2cap">The L2CAP channel the link runs over - disposed with the link</param>
    /// <param name="maxFrameSize">The largest frame accepted; a longer one closes the link</param>
    /// <param name="logger">Where the link logs</param>
    /// <param name="accepted">The host's handler for each channel a client opens - null on the client</param>
    public BleLink(string remoteName, L2CapChannel l2cap, int maxFrameSize, ILogger? logger, Action<BleLinkChannel>? accepted = null)
    {
        this.RemoteName = remoteName;
        this.l2cap = l2cap;
        this.isHost = accepted != null;
        this.maxFrameSize = maxFrameSize;
        this.logger = logger;
        this.accepted = accepted;
        _ = Task.Run(this.SendLoop);

        // subscribed last: data can arrive straight away
        this.subscription = l2cap.DataReceived.Subscribe(
            this.OnData,
            ex =>
            {
                this.logger?.LogDebug(ex, "L2CAP link to {Peer} failed", this.RemoteName);
                this.Dispose();
            },
            this.Dispose
        );
    }


    /// <summary>
    /// The device at the other end - the central's id on the host, the peripheral's on the client
    /// </summary>
    public string RemoteName { get; }

    public bool IsClosed => Volatile.Read(ref this.disposed) == 1;

    /// <summary>
    /// Completes when the link is over - the L2CAP channel closed, failed, or was disposed
    /// </summary>
    public Task Closed => this.closed.Task;

    internal int ChannelCount
    {
        get
        {
            lock (this.gate)
                return this.channels.Count;
        }
    }


    /// <summary>
    /// A new logical channel to the host (client side)
    /// </summary>
    public BleLinkChannel Open()
    {
        if (this.isHost)
            throw new InvalidOperationException("The host accepts channels; it doesn't open them");

        BleLinkChannel channel;
        lock (this.gate)
        {
            if (this.IsClosed)
                throw new HubDisconnectedException("The Bluetooth link has closed");

            channel = new BleLinkChannel(this, ++this.nextChannel);
            this.channels[channel.Id] = channel;
        }
        this.Enqueue(BleLinkProtocol.Frame(BleLinkFrameKind.Open, channel.Id, [BleLinkProtocol.Version]), null);
        return channel;
    }


    internal async ValueTask Send(uint channel, ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
    {
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        this.Enqueue(BleLinkProtocol.Frame(BleLinkFrameKind.Message, channel, message.Span), sent);
        await sent.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }


    /// <summary>
    /// The channel closed on this side: the other side hears it, unless the link is already gone
    /// </summary>
    internal void CloseChannel(BleLinkChannel channel)
    {
        bool removed;
        lock (this.gate)
            removed = this.channels.Remove(channel.Id);

        if (removed && !this.IsClosed)
            this.Enqueue(BleLinkProtocol.Frame(BleLinkFrameKind.Close, channel.Id, []), null);
    }


    void Enqueue(byte[] frame, TaskCompletionSource? sent)
    {
        if (!this.outgoing.Writer.TryWrite((frame, sent)))
            sent?.TrySetException(new HubDisconnectedException("The Bluetooth link has closed"));
    }


    async Task SendLoop()
    {
        try
        {
            await foreach (var (frame, sent) in this.outgoing.Reader.ReadAllAsync(this.lifetime.Token).ConfigureAwait(false))
            {
                try
                {
                    await this.l2cap.Write(frame).ToTask(this.lifetime.Token).ConfigureAwait(false);
                    sent?.TrySetResult();
                }
                catch
                {
                    sent?.TrySetException(new HubDisconnectedException("The Bluetooth link has closed"));
                    throw;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            this.logger?.LogDebug(ex, "L2CAP link write to {Peer} failed", this.RemoteName);
        }
        finally
        {
            this.outgoing.Writer.TryComplete();
            while (this.outgoing.Reader.TryRead(out var left))
                left.Sent?.TrySetException(new HubDisconnectedException("The Bluetooth link has closed"));

            this.Dispose();
        }
    }


    // the radio's chunks, in order, one at a time
    void OnData(byte[] data)
    {
        if (this.IsClosed)
            return;

        if (this.buffered + data.Length > this.buffer.Length)
            Array.Resize(ref this.buffer, Math.Max(this.buffer.Length * 2, this.buffered + data.Length));

        data.CopyTo(this.buffer, this.buffered);
        this.buffered += data.Length;

        var offset = 0;
        var open = true;
        while (open && this.buffered - offset >= 4)
        {
            var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(this.buffer.AsSpan(offset));
            if (length < 5 || length > this.maxFrameSize)
            {
                this.logger?.LogWarning("Closing the L2CAP link to {Peer}: a frame of {Length} bytes", this.RemoteName, length);
                open = false;
            }
            else if (this.buffered - offset - 4 < length)
            {
                break;
            }
            else
            {
                var kind = (BleLinkFrameKind)this.buffer[offset + 4];
                var channel = BinaryPrimitives.ReadUInt32LittleEndian(this.buffer.AsSpan(offset + 5));
                var body = this.buffer.AsSpan(offset + BleLinkProtocol.HeaderSize, length - 5).ToArray();
                offset += 4 + length;
                this.Dispatch(kind, channel, body);
            }
        }

        if (!open)
        {
            this.Dispose();
            return;
        }

        // what's left of a frame that hasn't fully arrived moves to the front
        this.buffer.AsSpan(offset, this.buffered - offset).CopyTo(this.buffer);
        this.buffered -= offset;
    }


    void Dispatch(BleLinkFrameKind kind, uint id, byte[] body)
    {
        BleLinkChannel? channel;
        switch (kind)
        {
            case BleLinkFrameKind.Open when this.isHost:
                this.Accept(id, body);
                break;

            case BleLinkFrameKind.Message:
                lock (this.gate)
                    this.channels.TryGetValue(id, out channel);

                // a channel this side has already closed - its late messages go nowhere
                channel?.Deliver(body);
                break;

            case BleLinkFrameKind.Close:
                lock (this.gate)
                    this.channels.Remove(id, out channel);

                channel?.RemoteClosed();
                break;

            default:
                this.logger?.LogDebug("Ignoring L2CAP link frame {Kind} from {Peer}", kind, this.RemoteName);
                break;
        }
    }


    void Accept(uint id, byte[] body)
    {
        if (body.Length < 1 || body[0] != BleLinkProtocol.Version)
        {
            this.logger?.LogWarning("Refused an L2CAP link channel from {Peer}: link version {Version}, expected {Expected}", this.RemoteName, body.Length > 0 ? body[0] : 0, BleLinkProtocol.Version);
            this.Enqueue(BleLinkProtocol.Frame(BleLinkFrameKind.Close, id, []), null);
            return;
        }

        BleLinkChannel channel;
        lock (this.gate)
        {
            // the same id again replaces it - the client only reuses an id once its channel is gone
            if (this.channels.Remove(id, out var stale))
                stale.RemoteClosed();

            channel = new BleLinkChannel(this, id);
            this.channels[id] = channel;
        }

        try
        {
            this.accepted!(channel);
        }
        catch (Exception ex)
        {
            this.logger?.LogWarning(ex, "Could not take an L2CAP link channel from {Peer}", this.RemoteName);
            this.CloseChannel(channel);
        }
    }


    public void Dispose()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) == 1)
            return;

        this.outgoing.Writer.TryComplete();
        List<BleLinkChannel> open;
        lock (this.gate)
        {
            open = this.channels.Values.ToList();
            this.channels.Clear();
        }
        foreach (var channel in open)
            channel.RemoteClosed();

        // what is queued (a channel's Close) gets a moment to go out before the channel is let go
        _ = Task.Run(async () =>
        {
            await Task.Delay(250).ConfigureAwait(false);
            this.lifetime.Cancel();
            this.subscription?.Dispose();
            try
            {
                this.l2cap.Dispose();
            }
            catch (Exception ex)
            {
                this.logger?.LogDebug(ex, "L2CAP link to {Peer} did not close cleanly", this.RemoteName);
            }
            this.closed.TrySetResult();
        });
    }
}


/// <summary>
/// One logical channel of a <see cref="BleLink"/> - the message pipe under one hub connection's
/// <see cref="WebSocketPeerConnection"/>
/// </summary>
internal sealed class BleLinkChannel(BleLink link, uint id) : IWebSocketFrames
{
    readonly Channel<byte[]> incoming = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    int closed;

    public uint Id => id;
    public BleLink Link => link;
    public bool IsClosed => Volatile.Read(ref this.closed) == 1;

    /// <summary>
    /// Raised once when the channel is over, from either side or with the link
    /// </summary>
    public event Action? Ended;


    public ValueTask Send(ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
    {
        if (this.IsClosed)
            throw new HubDisconnectedException("The Bluetooth link channel has closed");

        return link.Send(id, message, cancellationToken);
    }


    public async ValueTask<byte[]?> Receive(CancellationToken cancellationToken)
    {
        try
        {
            return await this.incoming.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            return null;
        }
    }


    public ValueTask Close(CancellationToken cancellationToken)
    {
        if (this.End())
            link.CloseChannel(this);

        return ValueTask.CompletedTask;
    }


    internal void Deliver(byte[] message) => this.incoming.Writer.TryWrite(message);

    internal void RemoteClosed() => this.End();


    bool End()
    {
        if (Interlocked.Exchange(ref this.closed, 1) == 1)
            return false;

        // what already arrived is still read; Receive returns null after it
        this.incoming.Writer.TryComplete();
        this.Ended?.Invoke();
        return true;
    }
}
