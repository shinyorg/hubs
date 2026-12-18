using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;

namespace Shiny.UniversalHubs;

/// <summary>
/// Media channels across hops: opened with a request, then packets that follow the route (flooding only while there is
/// none), never acked or stored
/// </summary>
internal sealed partial class MeshNode
{
    readonly ConcurrentDictionary<string, MeshMediaChannel> media = new();

    public event EventHandler<MeshMediaChannelEventArgs>? MediaChannelOpened;


    public async Task<IHubMediaChannel> OpenMediaChannel(string nodeId, CancellationToken cancellationToken = default)
    {
        this.EnsureRunning();
        this.ValidateTarget(nodeId);

        var maxPacketSize = this.settings.MediaMaxPacketSize ?? 16 * 1024;
        var channel = new MeshMediaChannel(this, nodeId, Guid.NewGuid().ToString("N"), maxPacketSize);
        // listening before the other end can send
        this.media[channel.Id] = channel;
        try
        {
            var open = JsonSerializer.SerializeToUtf8Bytes(new MeshMediaOpenWire(channel.Id, maxPacketSize), MeshJsonContext.Default.MeshMediaOpenWire);
            var answer = await this.AskSystem(nodeId, MeshProtocol.MediaOpenTopic, open, cancellationToken).ConfigureAwait(false);
            if (!answer.Accepted)
                throw new MeshRequestException($"{nodeId} didn't open a media channel: {answer.Reason}", null);
        }
        catch
        {
            this.media.TryRemove(channel.Id, out _);
            channel.Ended();
            throw;
        }
        return channel;
    }


    MeshAnswer OnMediaOpen(MeshEnvelope request)
    {
        var own = this.settings.MediaMaxPacketSize;
        var open = JsonSerializer.Deserialize(request.Payload, MeshJsonContext.Default.MeshMediaOpenWire);
        if (own is null)
            return new MeshAnswer(false, "This node takes no media channels");
        if (open is not { ChannelId: not null } || open.MaxPacketSize > own)
            return new MeshAnswer(false, $"Packets of up to {own} bytes only");

        var channel = new MeshMediaChannel(this, request.Origin, open.ChannelId, open.MaxPacketSize);
        if (this.media.TryAdd(channel.Id, channel))
        {
            var args = new MeshMediaChannelEventArgs(request.Origin, channel);
            _ = Task.Run(() => this.MediaChannelOpened?.Invoke(this, args));
        }
        return new MeshAnswer(true, null);
    }


    internal void SendMediaPacket(MeshMediaChannel channel, ReadOnlyMemory<byte> packet, long sequence)
    {
        if (this.IsRunning)
            this.SendOwn(this.NewEnvelope(MeshKind.MediaPacket, channel.NodeId, null, channel.Id, sequence, packet.ToArray(), this.DefaultTtl));
    }


    void ReceiveMedia(MeshEnvelope envelope)
    {
        if (envelope.Correlation is { } id && this.media.TryGetValue(id, out var channel) && channel.NodeId == envelope.Origin)
            channel.Arrived(envelope.Payload);
    }


    internal void CloseMediaChannel(MeshMediaChannel channel)
    {
        if (this.media.TryRemove(channel.Id, out _))
            this.SendAndForget(channel.NodeId, MeshProtocol.MediaCloseTopic, JsonSerializer.SerializeToUtf8Bytes(channel.Id, MeshJsonContext.Default.String));
        channel.Ended();
    }


    void RemoteClosedMedia(MeshEnvelope envelope)
    {
        var id = JsonSerializer.Deserialize(envelope.Payload, MeshJsonContext.Default.String);
        if (id != null && this.media.TryGetValue(id, out var channel) && channel.NodeId == envelope.Origin && this.media.TryRemove(id, out _))
            channel.Ended();
    }


    void CloseAllMedia()
    {
        foreach (var id in this.media.Keys.ToList())
        {
            if (this.media.TryRemove(id, out var channel))
                channel.Ended();
        }
    }
}


/// <summary>
/// A packet pipe to another node, across however many hops - best effort
/// </summary>
internal sealed class MeshMediaChannel(MeshNode node, string nodeId, string id, int maxPacketSize) : IHubMediaChannel
{
    readonly Channel<ReadOnlyMemory<byte>> inbox = Channel.CreateBounded<ReadOnlyMemory<byte>>(
        new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    long sequence;

    public string Id => id;
    public string NodeId => nodeId;

    /// <summary>
    /// The other node's id
    /// </summary>
    public string? ConnectionId => nodeId;

    public int MaxPacketSize => maxPacketSize;
    public bool IsOpen => !this.completion.Task.IsCompleted;
    public Task Completion => this.completion.Task;


    public ValueTask Send(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default)
    {
        if (!this.IsOpen)
            throw new HubDisconnectedException("The media channel is closed");
        if (packet.Length > maxPacketSize)
            throw new ArgumentException($"A packet is {maxPacketSize} bytes at most", nameof(packet));

        node.SendMediaPacket(this, packet, Interlocked.Increment(ref this.sequence));
        return ValueTask.CompletedTask;
    }


    public async IAsyncEnumerable<ReadOnlyMemory<byte>> Receive([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var packet in this.inbox.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            yield return packet;
    }


    internal void Arrived(byte[] packet)
    {
        if (packet.Length <= maxPacketSize)
            this.inbox.Writer.TryWrite(packet);
    }


    internal void Ended()
    {
        this.inbox.Writer.TryComplete();
        this.completion.TrySetResult();
    }


    public ValueTask DisposeAsync()
    {
        if (this.IsOpen)
            node.CloseMediaChannel(this);
        return ValueTask.CompletedTask;
    }
}
