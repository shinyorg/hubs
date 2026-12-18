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
    const int InFlight = 16;

    readonly Channel<MeshEnvelope> queue = Channel.CreateBounded<MeshEnvelope>(
        new BoundedChannelOptions(QueueSize) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    readonly SemaphoreSlim window = new(InFlight, InFlight);
    readonly CancellationTokenSource closing = new();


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


    public void Enqueue(MeshEnvelope envelope) => this.queue.Writer.TryWrite(envelope);


    public void StartPump() => _ = this.Pump();


    async Task Pump()
    {
        try
        {
            await foreach (var envelope in this.queue.Reader.ReadAllAsync(this.closing.Token).ConfigureAwait(false))
            {
                await this.window.WaitAsync(this.closing.Token).ConfigureAwait(false);
                _ = this.SendOne(envelope);
            }
        }
        catch (OperationCanceledException)
        {
            // closed
        }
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
        if (!this.closing.IsCancellationRequested)
            this.closing.Cancel();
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
internal sealed class MeshLinkHub(MeshNode node) : UniversalHub<IMeshLink>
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
