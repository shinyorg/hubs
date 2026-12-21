using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Shiny.UniversalHubs;

[EditorBrowsable(EditorBrowsableState.Never)]
public enum HubMethodKind
{
    NotFound,
    Invoke,
    Stream
}


/// <summary>
/// Implemented by the source generator for every hub - maps method names to typed calls without reflection
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IHubDispatcher
{
    Type HubType { get; }
    Type ContractType { get; }
    HubMethodKind GetMethodKind(string method);

    /// <summary>
    /// Whether one of the method's arguments is a stream - it then counts as one
    /// </summary>
    bool TakesStream(string method) => false;

    /// <summary>
    /// What the hub asks of who calls the method, from [HubRequires]
    /// </summary>
    IReadOnlyList<HubRequirement> Requires(string method) => [];

    /// <summary>
    /// Whether any method requires something, and whether that takes an IHubAuthorizer
    /// </summary>
    bool HasRequirements => false;
    bool NeedsAuthorizer => false;

    /// <summary>
    /// The contract's methods, events and client calls - what a transport may number
    /// </summary>
    IReadOnlyList<string> Names => [];
    Task<byte[]?> Invoke(object hub, string method, HubArgumentReader args, IHubSerializer serializer, CancellationToken cancellationToken);
    IAsyncEnumerable<byte[]> Stream(object hub, string method, HubArgumentReader args, IHubSerializer serializer, CancellationToken cancellationToken);
}


[EditorBrowsable(EditorBrowsableState.Never)]
public abstract class HubDispatcher<THub, TContract> : IHubDispatcher, IHubFactory<THub> where THub : class where TContract : class
{
    public Type HubType => typeof(THub);
    public Type ContractType => typeof(TContract);

    /// <summary>
    /// A new hub, its constructor filled from <paramref name="services"/> - a generated constructor call, no reflection
    /// </summary>
    public virtual THub Create(IServiceProvider services) => throw new InvalidOperationException($"{typeof(THub).Name} has no public constructor");

    public abstract HubMethodKind GetMethodKind(string method);
    public virtual bool TakesStream(string method) => false;
    public virtual IReadOnlyList<HubRequirement> Requires(string method) => [];
    public virtual bool HasRequirements => false;
    public virtual bool NeedsAuthorizer => false;
    public virtual IReadOnlyList<string> Names => [];
    public abstract Task<byte[]?> Invoke(THub hub, string method, HubArgumentReader args, IHubSerializer serializer, CancellationToken cancellationToken);
    public abstract IAsyncEnumerable<byte[]> Stream(THub hub, string method, HubArgumentReader args, IHubSerializer serializer, CancellationToken cancellationToken);

    Task<byte[]?> IHubDispatcher.Invoke(object hub, string method, HubArgumentReader args, IHubSerializer serializer, CancellationToken cancellationToken)
        => this.Invoke((THub)hub, method, args, serializer, cancellationToken);

    IAsyncEnumerable<byte[]> IHubDispatcher.Stream(object hub, string method, HubArgumentReader args, IHubSerializer serializer, CancellationToken cancellationToken)
        => this.Stream((THub)hub, method, args, serializer, cancellationToken);

    protected HubException MethodNotFound(string method) => new($"{typeof(THub).Name} has no method '{method}'");

    protected static async IAsyncEnumerable<byte[]> SerializeStream<T>(IAsyncEnumerable<T> source, IHubSerializer serializer, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var item in source.WithCancellation(cancellationToken).ConfigureAwait(false))
            yield return serializer.Serialize(item);
    }
}


/// <summary>
/// Creates a hub without reflection - implemented by its generated dispatcher
/// </summary>
internal interface IHubFactory<out THub> where THub : class
{
    THub Create(IServiceProvider services);
}


[EditorBrowsable(EditorBrowsableState.Never)]
public static class HubDispatchers
{
    static readonly ConcurrentDictionary<Type, IHubDispatcher> dispatchers = new();

    public static void Register(IHubDispatcher dispatcher) => dispatchers[dispatcher.HubType] = dispatcher;

    /// <summary>
    /// A new <typeparamref name="THub"/> by its generated constructor call
    /// </summary>
    internal static THub Create<THub>(IServiceProvider services) where THub : class
        => ((IHubFactory<THub>)Get(typeof(THub))).Create(services);


    internal static IHubDispatcher Get(Type hubType)
    {
        if (dispatchers.TryGetValue(hubType, out var dispatcher))
            return dispatcher;

        // the generated registration is a module initializer - make sure the hub's assembly has run it
        RuntimeHelpers.RunModuleConstructor(hubType.Module.ModuleHandle);
        if (dispatchers.TryGetValue(hubType, out dispatcher))
            return dispatcher;

        throw new InvalidOperationException(
            $"No generated dispatcher for {hubType.FullName}. It must derive from UniversalHub<TContract> where TContract is an interface " +
            "marked [UniversalHubContract], and the Shiny.UniversalHubs source generator must run on its project (check for SUH diagnostics)."
        );
    }
}
