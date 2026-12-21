using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Shiny.UniversalHubs;

/// <summary>
/// Every other node: <c>mesh.All&lt;IChat&gt;().Post("Hi")</c>. It has the contract's methods that can be broadcast, written by the
/// source generator.
/// </summary>
public sealed class MeshAll<TContract> where TContract : class
{
    readonly MeshRuntime mesh;

    internal MeshAll(MeshRuntime mesh) => this.mesh = mesh;

    /// <summary>For generated code</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public HubArgumentWriter CreateArguments() => new(this.mesh.Serializer);

    /// <summary>For generated code</summary>
    /// <param name="maxHops">0 for <see cref="MeshOptions.DefaultTtl"/></param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public Task SendCore(string method, HubArgumentWriter arguments, int maxHops = 0, bool catchUp = true, CancellationToken cancellationToken = default)
        => this.mesh.Broadcast(method, arguments, maxHops, catchUp, cancellationToken);
}


/// <summary>
/// One node to call, for its generated proxy
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class MeshTarget
{
    internal MeshTarget(MeshRuntime mesh, string nodeId)
    {
        this.Mesh = mesh;
        this.NodeId = nodeId;
    }

    internal MeshRuntime Mesh { get; }
    public string NodeId { get; }
}


/// <summary>
/// Base of the generated proxies: a contract's methods, called on one node
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public abstract class MeshProxy(MeshTarget target)
{
    MeshRuntime Mesh => target.Mesh;

    protected HubArgumentWriter CreateArguments() => new(this.Mesh.Serializer);

    /// <summary>
    /// A message: done once the node has it
    /// </summary>
    protected Task SendCore(string method, HubArgumentWriter arguments, CancellationToken cancellationToken)
        => this.Mesh.SendDirect(target.NodeId, method, arguments, cancellationToken);

    /// <summary>
    /// A call that carries a file or media: done once the node's method is
    /// </summary>
    protected Task CallVoidCore(string method, HubArgumentWriter arguments, CancellationToken cancellationToken)
        => this.Mesh.Call(target.NodeId, method, arguments, false, static (_, _) => true, cancellationToken);

    protected Task<T> CallCore<T>(string method, HubArgumentWriter arguments, CancellationToken cancellationToken)
    {
        var serializer = this.Mesh.Serializer;
        return this.Mesh.Call(target.NodeId, method, arguments, false, (result, _) => serializer.Deserialize<T>(result.Span), cancellationToken);
    }

    protected Task<HubFile?> CallFileCore(string method, HubArgumentWriter arguments, CancellationToken cancellationToken)
        => this.Mesh.Call(target.NodeId, method, arguments, true, static (result, lanes) => HubLaneHandle.Read(result) is { } x ? HubFile.Receive(lanes!, x) : null, cancellationToken);

    protected Task<HubMedia?> CallMediaCore(string method, HubArgumentWriter arguments, CancellationToken cancellationToken)
        => this.Mesh.Call(target.NodeId, method, arguments, true, static (result, lanes) => HubLaneHandle.Read(result) is { } x ? HubMedia.Join(lanes!, x) : null, cancellationToken);
}


/// <summary>
/// The generated proxies, by contract
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class MeshProxies
{
    static readonly ConcurrentDictionary<Type, Func<MeshTarget, object>> factories = new();

    public static void Register<TContract>(Func<MeshTarget, TContract> create) where TContract : class
        => factories[typeof(TContract)] = create;

    internal static TContract Create<TContract>(MeshTarget target) where TContract : class
    {
        if (!factories.TryGetValue(typeof(TContract), out var create))
        {
            // the generated registration is a module initializer, in the contract's assembly or the node's
            RuntimeHelpers.RunModuleConstructor(typeof(TContract).Module.ModuleHandle);
            if (!factories.TryGetValue(typeof(TContract), out create))
                throw new InvalidOperationException($"No generated mesh proxy for {typeof(TContract).FullName} - mark it [MeshContract], and check the build for SUH diagnostics");
        }
        return (TContract)create(target);
    }
}


/// <summary>
/// Implemented by the source generator for every node: maps method names to typed calls without reflection
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IMeshDispatcher
{
    Type ContractType { get; }

    /// <summary>
    /// Whether a broadcast of the method is taken: [MeshDirect] ones, and those only one node can answer, aren't
    /// </summary>
    bool CanBroadcast(string method);
    object Create(IServiceProvider services);
    Task<byte[]?> Invoke(object node, string method, HubArgumentReader args, IHubSerializer serializer, CancellationToken cancellationToken);
}


[EditorBrowsable(EditorBrowsableState.Never)]
public abstract class MeshDispatcher<TNode, TContract> : IMeshDispatcher where TNode : MeshNode<TContract> where TContract : class
{
    public Type ContractType => typeof(TContract);
    public abstract bool CanBroadcast(string method);

    /// <summary>
    /// A new node, its constructor filled from <paramref name="services"/> - a generated constructor call, no reflection
    /// </summary>
    public virtual TNode Create(IServiceProvider services) => throw new InvalidOperationException($"{typeof(TNode).Name} has no public constructor");
    public abstract Task<byte[]?> Invoke(TNode node, string method, HubArgumentReader args, IHubSerializer serializer, CancellationToken cancellationToken);

    object IMeshDispatcher.Create(IServiceProvider services) => this.Create(services);
    Task<byte[]?> IMeshDispatcher.Invoke(object node, string method, HubArgumentReader args, IHubSerializer serializer, CancellationToken cancellationToken)
        => this.Invoke((TNode)node, method, args, serializer, cancellationToken);

    protected HubException MethodNotFound(string method) => new($"{typeof(TNode).Name} has no method '{method}'");
}


[EditorBrowsable(EditorBrowsableState.Never)]
public static class MeshDispatchers
{
    static readonly ConcurrentDictionary<Type, IMeshDispatcher> dispatchers = new();

    public static void Register<TNode, TContract>(MeshDispatcher<TNode, TContract> dispatcher) where TNode : MeshNode<TContract> where TContract : class
        => dispatchers[typeof(TNode)] = dispatcher;

    internal static IMeshDispatcher Get(Type nodeType)
    {
        if (dispatchers.TryGetValue(nodeType, out var dispatcher))
            return dispatcher;

        // the generated registration is a module initializer - make sure the node's assembly has run it
        RuntimeHelpers.RunModuleConstructor(nodeType.Module.ModuleHandle);
        return dispatchers.TryGetValue(nodeType, out dispatcher)
            ? dispatcher
            : throw new InvalidOperationException(
                $"No generated dispatcher for {nodeType.FullName}. It must derive from MeshNode<TContract>, where TContract is an interface marked " +
                "[MeshContract], and the project must reference Shiny.UniversalHubs, which carries the source generator (check for SUH diagnostics)."
            );
    }
}
