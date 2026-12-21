using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs;

/// <summary>
/// One neighbour: an ordinary hub connection, this node the client (<see cref="OutboundMeshLink"/>) or the host
/// (<see cref="InboundMeshLink"/>). Envelopes queue per link - a slow BLE hop never holds up a fast Wi-Fi one - and go out
/// in order, a few in flight at once.
/// </summary>
internal abstract class MeshLink
{
    const int QueueSize = 1024;
    const int LiveQueueSize = 32;
    const int LiveInARow = 4;
    const int InFlight = 16;

    readonly Channel<MeshEnvelope> queue = Channel.CreateBounded<MeshEnvelope>(
        new BoundedChannelOptions(QueueSize) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    // media is only worth something fresh: a short line of its own, ahead of the rest
    readonly Channel<MeshEnvelope> live = Channel.CreateBounded<MeshEnvelope>(
        new BoundedChannelOptions(LiveQueueSize) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    readonly AsyncSignal waiting = new();
    readonly SemaphoreSlim window = new(InFlight, InFlight);
    readonly CancellationTokenSource closing = new();
    int liveSent;


    protected MeshLink(string nodeId, string dialer, DateTimeOffset linkedAt)
    {
        this.NodeId = nodeId;
        this.Dialer = dialer;
        this.LinkedAt = linkedAt;
    }


    public string NodeId { get; }

    /// <summary>
    /// The node id of the side that connected - between two links to one neighbour, the one the lower id dialed stays
    /// </summary>
    public string Dialer { get; }

    public DateTimeOffset LinkedAt { get; }
    public int RemoteNeighbors { get; set; }
    public abstract bool Dialed { get; }
    public ILogger? Logger { get; init; }


    public void Enqueue(MeshEnvelope envelope)
    {
        (envelope.Kind == MeshKind.LanePacket ? this.live : this.queue).Writer.TryWrite(envelope);
        this.waiting.Set();
    }


    public void StartPump() => _ = this.Pump();


    async Task Pump()
    {
        try
        {
            while (true)
            {
                // the room first and the message after it: while there is none, newer media takes the place of older
                await this.window.WaitAsync(this.closing.Token).ConfigureAwait(false);
                _ = this.SendOne(await this.Next().ConfigureAwait(false));
            }
        }
        catch (OperationCanceledException)
        {
            // closed
        }
    }


    async ValueTask<MeshEnvelope> Next()
    {
        MeshEnvelope? next;
        while (!this.TryNext(out next))
        {
            this.closing.Token.ThrowIfCancellationRequested();
            await this.waiting.Wait().ConfigureAwait(false);
        }
        return next;
    }


    // media goes first, but a link too slow for all of it still has to get the rest across
    bool TryNext([NotNullWhen(true)] out MeshEnvelope? next)
    {
        if (this.liveSent < LiveInARow && this.live.Reader.TryRead(out next))
        {
            this.liveSent++;
            return true;
        }
        this.liveSent = 0;
        return this.queue.Reader.TryRead(out next) || this.live.Reader.TryRead(out next);
    }


    async Task SendOne(MeshEnvelope envelope)
    {
        try
        {
            await this.Send(envelope).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // a dropped hop: other paths and retries carry it, and the link's close takes the neighbour away
            this.Logger?.LogDebug(ex, "Sending to {Node} failed", this.NodeId);
        }
        finally
        {
            this.window.Release();
        }
    }


    protected abstract Task Send(MeshEnvelope envelope);

    /// <summary>
    /// Ends the hub connection
    /// </summary>
    protected abstract Task Disconnect(string reason);


    public async Task Close(string reason)
    {
        this.StopPump();
        try
        {
            await this.Disconnect(reason).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.Logger?.LogDebug(ex, "Closing the link to {Node}", this.NodeId);
        }
    }


    public void StopPump()
    {
        this.queue.Writer.TryComplete();
        this.live.Writer.TryComplete();
        if (!this.closing.IsCancellationRequested)
            this.closing.Cancel();
        this.waiting.Set();
    }
}


internal sealed class OutboundMeshLink(string nodeId, string dialer, DateTimeOffset linkedAt, IUniversalHubClient<IMeshLink> client)
    : MeshLink(nodeId, dialer, linkedAt)
{
    public IUniversalHubClient<IMeshLink> Client => client;
    public override bool Dialed => true;
    protected override Task Send(MeshEnvelope envelope) => client.Hub.Forward(envelope);
    protected override Task Disconnect(string reason) => client.Disconnect();
}


internal sealed class InboundMeshLink(string nodeId, string dialer, DateTimeOffset linkedAt, string connectionId, IHubContext<MeshLinkHub> hub)
    : MeshLink(nodeId, dialer, linkedAt)
{
    public string ConnectionId => connectionId;
    public override bool Dialed => false;
    protected override Task Send(MeshEnvelope envelope) => hub.Clients.Client(connectionId).Relayed(envelope);
    protected override Task Disconnect(string reason) => hub.Disconnect(connectionId, reason);
}


/// <summary>
/// The mesh's link hub: what a neighbour that connected to this node calls. Everything goes straight to the node.
/// </summary>
internal sealed class MeshLinkHub(MeshRuntime node) : UniversalHub<IMeshLink>
{
    public Task<MeshHello> Hello(MeshHello hello) => Task.FromResult(node.InboundHello(this.Connection, hello));

    public Task<MeshJoinResult> Join(MeshJoin join)
    {
        var result = node.InboundJoin(this.Connection, join);
        if (!result.Accepted)
            this.Context.Abort(result.Reason);
        return Task.FromResult(result);
    }

    public Task Forward(MeshEnvelope envelope)
    {
        node.InboundForward(this.Connection, envelope);
        return Task.CompletedTask;
    }

    public override Task OnDisconnectedAsync(HubConnection connection, HubDisconnect disconnect)
    {
        node.InboundClosed(connection);
        return Task.CompletedTask;
    }
}
