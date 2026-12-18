namespace Shiny.UniversalHubs;

/// <summary>
/// This device's place in the mesh. Every node hosts the mesh's link hub and connects to a few neighbours' (each link is
/// an ordinary hub connection over BLE, Multipeer, Nearby or HTTP), and messages hop from neighbour to neighbour.
/// Every message is signed by its author: a relay can drop one, never forge or change it.
/// </summary>
public interface IMesh
{
    /// <summary>
    /// This node's id (<see cref="MeshIdentity.NodeId"/>)
    /// </summary>
    string NodeId { get; }

    bool IsRunning { get; }

    /// <summary>
    /// Starts the link hub on its transports, then finds and links up with neighbours
    /// </summary>
    Task Start(CancellationToken cancellationToken = default);

    /// <summary>
    /// Drops every link and stops the link hub. What is waiting for an ack or a reply fails.
    /// </summary>
    Task Stop();

    /// <summary>
    /// The nodes linked to this one right now
    /// </summary>
    IReadOnlyList<MeshNeighbor> Neighbors { get; }

    /// <summary>
    /// A link opened or closed
    /// </summary>
    event EventHandler? NeighborsChanged;

    /// <summary>
    /// The nodes heard from lately - directly or through others - and the way to each
    /// </summary>
    IReadOnlyList<MeshNodeInfo> Nodes { get; }

    /// <summary>
    /// Sends <paramref name="body"/> to every node within its topic's Ttl. Best effort, but kept: a node that links up
    /// later (after a split, say) catches up on what it missed while it is still stored. Each node gets each author's
    /// broadcasts in the order they were sent. Completes once handed to the neighbours.
    /// </summary>
    Task Broadcast<T>(T body, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends <paramref name="body"/> to one node and completes when it acks - along the route learned from its traffic,
    /// flooding when there is none or the route fails. Retried until <see cref="MeshOptions.DeliveryTimeout"/>, then
    /// <see cref="MeshDeliveryException"/>. The node gets each author's direct messages in order.
    /// </summary>
    Task SendTo<T>(string nodeId, T body, CancellationToken cancellationToken = default);

    /// <summary>
    /// Asks one node and returns its answer - the request topic registered for <typeparamref name="TRequest"/>, which
    /// must answer <typeparamref name="TResult"/>. Retried like <see cref="SendTo{T}"/>; a node asked twice answers once.
    /// A handler that throws fails the call with <see cref="MeshRequestException"/>.
    /// </summary>
    Task<TResult> Ask<TRequest, TResult>(string nodeId, TRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends a file to one node, piece by piece across the hops, every piece acked. The node's
    /// <see cref="IMeshFileHandler"/> decides whether it takes it; the result comes once it has checked the file's hash.
    /// </summary>
    Task<MeshFileTransferResult> SendFile(
        string nodeId,
        string filePath,
        string? remoteFileName = null,
        IProgress<HubTransferProgress>? progress = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Opens a packet pipe to one node across the hops - best effort, like UDP: packets can be lost and, rarely, come out
    /// of order. The node must allow media channels (<c>mesh.MediaChannels()</c>). Dispose it to close both ends.
    /// </summary>
    Task<IHubMediaChannel> OpenMediaChannel(string nodeId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Another node opened a media channel to this one
    /// </summary>
    event EventHandler<MeshMediaChannelEventArgs>? MediaChannelOpened;
}


/// <summary>
/// Handles one message topic: <c>mesh.Topic&lt;T, THandler&gt;(...)</c>. Messages are handed over one at a time, each
/// author's in order.
/// </summary>
public interface IMeshHandler<T>
{
    Task OnMessage(MeshMessage<T> message, CancellationToken cancellationToken);
}


/// <summary>
/// Answers one request topic: <c>mesh.Request&lt;TRequest, TResult, THandler&gt;(...)</c>. Requests run concurrently.
/// </summary>
public interface IMeshRequestHandler<TRequest, TResult>
{
    Task<TResult> OnRequest(MeshMessage<TRequest> request, CancellationToken cancellationToken);
}


/// <summary>
/// Takes files other nodes send: <c>mesh.Files&lt;THandler&gt;(directory)</c>
/// </summary>
public interface IMeshFileHandler
{
    /// <summary>
    /// Whether to take the file - before any of it is sent
    /// </summary>
    ValueTask<bool> Accept(MeshFileOffer offer, CancellationToken cancellationToken);

    /// <summary>
    /// The whole file arrived and matched its hash; it is at <see cref="MeshReceivedFile.FilePath"/>, the app's to keep or move
    /// </summary>
    Task Received(MeshReceivedFile file, CancellationToken cancellationToken);
}


/// <summary>
/// Decides whose messages to believe - checked once per author (and again after <see cref="MeshOptions.TrustLifetime"/>),
/// before any of its messages is delivered or relayed. Who may be a neighbour is the universal server's acceptor.
/// </summary>
public interface IMeshTrust
{
    ValueTask<bool> TrustOrigin(string nodeId, ReadOnlyMemory<byte> publicKey, CancellationToken cancellationToken);
}


/// <param name="Body">The message</param>
/// <param name="From">The author's node id - signed, whoever relayed it</param>
/// <param name="Sequence">The author's count: in order per author, with gaps where a message never arrived</param>
/// <param name="Hops">How many links it crossed - 1 from a neighbour</param>
/// <param name="Sent">When the author sent it, by the author's clock</param>
/// <param name="IsBroadcast">Sent to everyone rather than to this node</param>
public sealed record MeshMessage<T>(T Body, string From, long Sequence, int Hops, DateTimeOffset Sent, bool IsBroadcast);

/// <param name="NodeId">The neighbour's node id</param>
/// <param name="Dialed">This node connected to it, rather than it to this one</param>
/// <param name="Neighbors">How many neighbours it has</param>
/// <param name="LinkedAt">When the link opened</param>
public sealed record MeshNeighbor(string NodeId, bool Dialed, int Neighbors, DateTimeOffset LinkedAt);

/// <param name="NodeId">The node's id</param>
/// <param name="Via">The neighbour messages to it go through - the node itself when it is a neighbour</param>
/// <param name="Hops">Links between here and there</param>
/// <param name="LastHeard">When its traffic last came through</param>
public sealed record MeshNodeInfo(string NodeId, string Via, int Hops, DateTimeOffset LastHeard);

public sealed record MeshFileOffer(string From, string FileName, long Size);

/// <param name="From">The sending node's id</param>
/// <param name="FileName">Its name, made safe for this device</param>
/// <param name="FilePath">Where the file is now: in the files directory, under its name (made unique)</param>
/// <param name="Size">Its size in bytes</param>
public sealed record MeshReceivedFile(string From, string FileName, string FilePath, long Size);

public sealed record MeshFileTransferResult(string NodeId, string FileName, long Size, TimeSpan Elapsed);

public sealed record MeshMediaChannelEventArgs(string NodeId, IHubMediaChannel Channel);


/// <summary>
/// A message, request or file never reached its node in time
/// </summary>
public class MeshDeliveryException(string nodeId, string message) : HubException(message)
{
    public string NodeId { get; } = nodeId;
}


/// <summary>
/// The asked node's handler failed, or the node had none for the request
/// </summary>
public class MeshRequestException(string message, string? remoteErrorType) : HubException(message)
{
    /// <summary>
    /// The full name of the exception the handler threw; null when the node refused the request itself
    /// </summary>
    public string? RemoteErrorType { get; } = remoteErrorType;
}
