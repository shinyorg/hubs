namespace Shiny.UniversalHubs;

/// <summary>
/// Base class for a node: what this device does when others call it. <typeparamref name="TContract"/> is the [MeshContract]
/// interface - implement its methods as public methods (a trailing CancellationToken is optional). A new instance is created,
/// in its own DI scope, for every message, so keep state in a singleton.
/// <code>
/// public class ChatNode(ChatStore store) : MeshNode&lt;IChat&gt;
/// {
///     public Task Post(string text) => store.AddPost(this.Context.NodeId, text);
/// }
/// </code>
/// </summary>
public abstract class MeshNode<TContract> : IMeshNodeInternal where TContract : class
{
    /// <summary>
    /// Who sent this message, and how
    /// </summary>
    public MeshCallerContext Context { get; private set; } = null!;

    /// <summary>
    /// The mesh this device is in
    /// </summary>
    public IMesh Mesh { get; private set; } = null!;

    /// <summary>
    /// The node that sent this message
    /// </summary>
    public TContract Sender => this.Node(this.Context.NodeId);

    /// <summary>
    /// Every other node
    /// </summary>
    public MeshAll<TContract> All => this.Mesh.All<TContract>();

    /// <summary>
    /// One node, by its id
    /// </summary>
    public TContract Node(string nodeId) => this.Mesh.Node<TContract>(nodeId);


    void IMeshNodeInternal.Initialize(MeshCallerContext context, IMesh mesh)
    {
        this.Context = context;
        this.Mesh = mesh;
    }
}


/// <summary>
/// Who sent a message, and how it got here
/// </summary>
/// <param name="NodeId">The author's node id - proven by its signature, whoever passed the message on</param>
/// <param name="Hops">How many links it crossed - 1 from a neighbour</param>
/// <param name="Sent">When the author sent it, by the author's clock</param>
/// <param name="IsBroadcast">Sent to every node rather than to this one. Only a direct message is encrypted.</param>
public sealed record MeshCallerContext(string NodeId, int Hops, DateTimeOffset Sent, bool IsBroadcast);


internal interface IMeshNodeInternal
{
    void Initialize(MeshCallerContext context, IMesh mesh);
}
