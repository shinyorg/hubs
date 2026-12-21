using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Shiny.UniversalHubs;

public static class MeshExtensions
{
    /// <summary>
    /// Makes this device a node of the mesh named <paramref name="name"/>. Resolve <see cref="IMesh"/> and call Start.
    /// <code>
    /// services.AddUniversalServer(server => server
    ///     .Mesh&lt;IChat, ChatNode&gt;("meshdemo", mesh => mesh
    ///         .UseHttp()
    ///         .UseMultipeer()
    ///         .UseBluetoothLE()));
    /// </code>
    /// </summary>
    /// <typeparam name="TContract">The [MeshContract] interface: what nodes can call on each other</typeparam>
    /// <typeparam name="TNode">What this device does when others call it</typeparam>
    /// <param name="server">The universal server being set up</param>
    /// <param name="name">The mesh's name, the same on every node. Transports name themselves after it, so keep it short.</param>
    /// <param name="configure">The transports, at least one, and anything else</param>
    public static UniversalServerBuilder Mesh<TContract, TNode>(this UniversalServerBuilder server, string name, Action<MeshBuilder> configure)
        where TContract : class
        where TNode : MeshNode<TContract>
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(configure);
        UniversalServerExtensions.ValidateHubName(name);
        if (server.Hubs.Any(x => x.HubType == typeof(MeshLinkHub)))
            throw new InvalidOperationException("A universal server can be part of one mesh only");

        var mesh = new MeshBuilder(server, name, MeshDispatchers.Get(typeof(TNode)));
        configure(mesh);
        mesh.Validate();

        server.AddHub<MeshLinkHub>(name, hub =>
        {
            foreach (var (host, _) in mesh.Transports)
                host(hub);
            // neighbours are counted and chosen by the node, which needs room to hear out one more before it decides
            // nodes prove who they are at Hello / Join, and the mesh limits its own work
            hub.MaxClients(null).MaxConcurrentCalls(null).AllowAnyone();
            hub.Serializer(MeshHubSerializer.Instance);
            hub.Options.IsInternal = true;
        });
        server.ServiceActions.Add(services =>
        {
            services.AddUniversalHubClientFactory<IMeshLink>(name, o =>
            {
                foreach (var (_, client) in mesh.Transports)
                    client(o);
                o.AutomaticReconnect = false;   // a dropped link is dropped; the node links up again when it sees the neighbour
                o.Serializer(MeshHubSerializer.Instance);
            });
            foreach (var register in mesh.Registrations)
                register(services);

            services.AddSingleton(mesh.Settings);
            services.AddSingleton<MeshRuntime>();
            services.AddSingleton<IMesh>(sp => sp.GetRequiredService<MeshRuntime>());
        });
        return server;
    }
}


/// <summary>
/// Sets up a node. Each transport is added once and covers both ways: others connect to this node over it, and this node to them.
/// </summary>
public sealed class MeshBuilder : ITwoWayTransportBuilder
{
    internal MeshBuilder(UniversalServerBuilder server, string name, IMeshDispatcher dispatcher)
    {
        this.Server = server;
        this.Settings = new MeshSettings(name, dispatcher);
    }

    internal MeshSettings Settings { get; }
    internal List<(Action<UniversalHubBuilder> Host, Action<UniversalHubClientOptions> Client)> Transports { get; } = new();
    internal List<Action<IServiceCollection>> Registrations { get; } = new();

    /// <summary>
    /// The mesh's name
    /// </summary>
    public string Name => this.Settings.Name;

    /// <summary>
    /// The universal server this node is part of
    /// </summary>
    public UniversalServerBuilder Server { get; }


    /// <summary>
    /// For transports to add themselves with - call their UseHttp, UseBluetoothLE and so on
    /// </summary>
    public void AddTransport(Action<UniversalHubBuilder> host, Action<UniversalHubClientOptions> client)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(client);
        this.Transports.Add((host, client));
    }


    public MeshBuilder Configure(Action<MeshOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(this.Settings.Options);
        return this;
    }


    /// <summary>
    /// What messages are written with, in the whole mesh: every node needs the same one, and two with different ones don't
    /// link. The app's own <see cref="IHubSerializer"/> unless given, and that is JSON.
    /// </summary>
    public MeshBuilder Serializer(IHubSerializer serializer)
    {
        ArgumentNullException.ThrowIfNull(serializer);
        this.Settings.Serializer = serializer;
        return this;
    }


    /// <summary>
    /// This node's key pair, for an app that keeps it itself. Without it the node makes one the first time and keeps it in the
    /// app's <see cref="IHubKeyStore"/>, or a file in the app's data folder when there is none.
    /// </summary>
    public MeshBuilder Identity(MeshIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        this.Settings.Identity = identity;
        return this;
    }


    /// <summary>
    /// Decides whose messages to believe - see <see cref="IMeshTrust"/>. Without it every author whose signature checks
    /// out is believed.
    /// </summary>
    public MeshBuilder Trust<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TTrust>()
        where TTrust : class, IMeshTrust
    {
        this.Registrations.Add(s => s.TryAddSingleton<TTrust>());
        return this.Trust(sp => sp.GetRequiredService<TTrust>());
    }


    /// <summary>
    /// Decides whose messages to believe with what <paramref name="create"/> makes, once
    /// </summary>
    public MeshBuilder Trust(Func<IServiceProvider, IMeshTrust> create)
    {
        ArgumentNullException.ThrowIfNull(create);
        this.Settings.Trust = create;
        return this;
    }


    /// <summary>
    /// Decides whose messages to believe with a function
    /// </summary>
    public MeshBuilder Trust(Func<string, ReadOnlyMemory<byte>, CancellationToken, ValueTask<bool>> trust)
    {
        ArgumentNullException.ThrowIfNull(trust);
        var instance = new FuncTrust(trust);
        return this.Trust(_ => instance);
    }


    internal void Validate()
    {
        if (this.Transports.Count == 0)
            throw new InvalidOperationException("The mesh needs a transport - UseHttp(), UseBluetoothLE(), UseMultipeer() or UseNearby()");
        this.Settings.Options.Validate();
    }


    sealed class FuncTrust(Func<string, ReadOnlyMemory<byte>, CancellationToken, ValueTask<bool>> trust) : IMeshTrust
    {
        public ValueTask<bool> TrustOrigin(string nodeId, ReadOnlyMemory<byte> publicKey, CancellationToken cancellationToken)
            => trust(nodeId, publicKey, cancellationToken);
    }
}


internal sealed class MeshSettings(string name, IMeshDispatcher dispatcher)
{
    public string Name { get; } = name;
    public IMeshDispatcher Dispatcher { get; } = dispatcher;
    public MeshOptions Options { get; } = new();
    public MeshIdentity? Identity { get; set; }
    public IHubSerializer? Serializer { get; set; }
    public Func<IServiceProvider, IMeshTrust>? Trust { get; set; }
}
