namespace Shiny.UniversalHubs;

/// <summary>
/// This device's place in the mesh. Every node hosts the mesh's link hub and connects to a few neighbours' (each link is
/// an ordinary hub connection over BLE, Multipeer, Nearby or HTTP), and messages hop from neighbour to neighbour.
/// Every message is signed by its author: a relay can drop one, never forge or change it.
/// </summary>
public interface IMesh
{
    /// <summary>
    /// This node's id (<see cref="MeshIdentity.NodeId"/>). Known once the mesh has started, or from the beginning with an
    /// identity of your own (<c>mesh.Identity(...)</c>).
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
    /// Every other node. It has <typeparamref name="T"/>'s methods that can be broadcast. Nobody confirms a broadcast, but it is
    /// kept: a node that links up later (after a split, say) still gets it. Each node gets an author's broadcasts in order.
    /// <code>
    /// await mesh.All&lt;IChat&gt;().Post("Hi everyone");
    /// </code>
    /// </summary>
    MeshAll<T> All<T>() where T : class;

    /// <summary>
    /// One node, by its id. Calls are encrypted for it, and retried until it has them or
    /// <see cref="MeshOptions.DeliveryTimeout"/> is up - then they fail with a <see cref="MeshDeliveryException"/>. A method that
    /// returns Task is done once the node has the message. One that returns a value, or carries a file or media, waits for the
    /// node's method, and fails with a <see cref="MeshRequestException"/> when that does.
    /// <code>
    /// var pong = await mesh.Node&lt;IChat&gt;(nodeId).Ping();
    /// </code>
    /// </summary>
    T Node<T>(string nodeId) where T : class;
}


/// <summary>
/// Decides whose messages to believe - checked once per author (and again after <see cref="MeshOptions.TrustLifetime"/>),
/// before any of its messages is delivered or relayed. Who may be a neighbour is the universal server's acceptor.
/// </summary>
public interface IMeshTrust
{
    ValueTask<bool> TrustOrigin(string nodeId, ReadOnlyMemory<byte> publicKey, CancellationToken cancellationToken);
}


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


/// <summary>
/// A message or call never reached its node in time, or the node went away during it
/// </summary>
public class MeshDeliveryException(string nodeId, string message) : HubException(message)
{
    public string NodeId { get; } = nodeId;
}


/// <summary>
/// The called node's method failed, or it has no such method
/// </summary>
public class MeshRequestException(string message, string? remoteErrorType) : HubException(message)
{
    /// <summary>
    /// The full name of the exception the handler threw; null when the node refused the request itself
    /// </summary>
    public string? RemoteErrorType { get; } = remoteErrorType;
}
