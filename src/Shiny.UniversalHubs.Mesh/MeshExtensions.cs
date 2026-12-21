using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs;

public static class MeshExtensions
{
    /// <summary>
    /// Makes this device a node of the mesh named <paramref name="name"/>: it hosts the mesh's link hub (the hub name is
    /// <paramref name="name"/>) and links up with neighbours hosting it too.
    /// Resolve <see cref="IMesh"/> and call Start.
    /// <code>
    /// services.AddUniversalServer(server => server
    ///     .Multipeer("fieldnet")
    ///     .Mesh("fieldnet", identity, mesh => mesh
    ///         .Hub(hub => hub.UseMultipeer().UseBluetoothLE(ServiceUuid, MeshCharacteristicUuid))
    ///         .Links(o => o.UseMultipeer("fieldnet").UseBluetoothLE(ServiceUuid, MeshCharacteristicUuid))
    ///         .Topic&lt;ChatPost, FieldChat&gt;("chat", FieldJson.Default.ChatPost)));
    /// </code>
    /// </summary>
    /// <param name="server">The universal server being set up</param>
    /// <param name="name">The mesh's name - its link hub's name on every transport</param>
    /// <param name="identity">This node's key pair - keep it across launches (<see cref="MeshIdentity.LoadOrCreate"/>)</param>
    /// <param name="configure">The link hub's transports, how to dial neighbours, topics, requests, files and media</param>
    public static UniversalServerBuilder Mesh(this UniversalServerBuilder server, string name, MeshIdentity identity, Action<MeshBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(configure);
        UniversalServerExtensions.ValidateHubName(name);
        if (server.Hubs.Any(x => x.HubType == typeof(MeshLinkHub)))
            throw new InvalidOperationException("A universal server can be part of one mesh only");

        var mesh = new MeshBuilder(name, identity);
        configure(mesh);
        mesh.Validate();

        server.AddHub<MeshLinkHub>(name, hub =>
        {
            mesh.HubConfiguration!(hub);
            // neighbours are counted and chosen by the node, which needs room to hear out one more before it decides
            // nodes prove who they are at Hello / Join, and the mesh limits its own work
            hub.MaxClients(null).MaxConcurrentCalls(null).AllowAnyone();
            hub.Serializer(MeshHubSerializer.Instance);
        });
        server.ServiceActions.Add(services =>
        {
            services.AddUniversalHubClientFactory<IMeshLink>(name, o =>
            {
                mesh.LinkConfiguration!(o);
                o.AutomaticReconnect = false;   // a dropped link is dropped; the node links up again when it sees the neighbour
                o.Serializer(MeshHubSerializer.Instance);
            });
            foreach (var register in mesh.Registrations)
                register(services);

            services.AddSingleton(mesh.Settings);
            services.AddSingleton<MeshNode>();
            services.AddSingleton<IMesh>(sp => sp.GetRequiredService<MeshNode>());
        });
        return server;
    }
}


/// <summary>
/// Sets up a node: the link hub's transports, how it dials neighbours, and its topics, requests, files and media
/// </summary>
public sealed class MeshBuilder
{
    internal MeshBuilder(string name, MeshIdentity identity)
        => this.Settings = new MeshSettings(name, identity);

    internal MeshSettings Settings { get; }
    internal Action<UniversalHubBuilder>? HubConfiguration { get; private set; }
    internal Action<UniversalHubClientOptions>? LinkConfiguration { get; private set; }
    internal List<Action<IServiceCollection>> Registrations { get; } = new();


    /// <summary>
    /// The transports the link hub is served over - neighbours connect to this node through them
    /// (<c>hub => hub.UseMultipeer().UseNearby().UseBluetoothLE(...)</c>)
    /// </summary>
    public MeshBuilder Hub(Action<UniversalHubBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        this.HubConfiguration = configure;
        return this;
    }


    /// <summary>
    /// The transports this node finds neighbours and connects to them over - the client side of
    /// <see cref="Hub"/>'s (<c>o => o.UseMultipeer("fieldnet").UseNearby("com.acme.fieldnet")</c>)
    /// </summary>
    public MeshBuilder Links(Action<UniversalHubClientOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        this.LinkConfiguration = configure;
        return this;
    }


    public MeshBuilder Configure(Action<MeshOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(this.Settings.Options);
        return this;
    }


    /// <summary>
    /// A message topic this node sends and handles. <typeparamref name="THandler"/> is resolved from DI (registered as a
    /// singleton when it isn't already).
    /// </summary>
    /// <param name="name">The topic's name - the same on every node</param>
    /// <param name="typeInfo">The message type's source generated JSON metadata</param>
    /// <param name="ttl">How many links this topic's messages may cross - DefaultTtl when null</param>
    public MeshBuilder Topic<T, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] THandler>(
        string name,
        JsonTypeInfo<T> typeInfo,
        int? ttl = null
    ) where THandler : class, IMeshHandler<T>
    {
        this.Registrations.Add(s => s.TryAddSingleton<THandler>());
        return this.AddTopic(new MeshTopic<T>(name, typeInfo, ToTtl(ttl), sp => sp.GetRequiredService<THandler>()));
    }


    /// <summary>
    /// A message topic this node only sends - messages of it that reach this node are relayed but not handled
    /// </summary>
    public MeshBuilder Topic<T>(string name, JsonTypeInfo<T> typeInfo, int? ttl = null)
        => this.AddTopic(new MeshTopic<T>(name, typeInfo, ToTtl(ttl), null));


    /// <summary>
    /// A request topic this node asks and answers (<see cref="IMesh.Ask{TRequest, TResult}"/>)
    /// </summary>
    public MeshBuilder Request<TRequest, TResult, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] THandler>(
        string name,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResult> resultInfo
    ) where THandler : class, IMeshRequestHandler<TRequest, TResult>
    {
        this.Registrations.Add(s => s.TryAddSingleton<THandler>());
        return this.AddRequest(new MeshRequestTopic<TRequest, TResult>(name, requestInfo, resultInfo, sp => sp.GetRequiredService<THandler>()));
    }


    /// <summary>
    /// A request topic this node only asks
    /// </summary>
    public MeshBuilder Request<TRequest, TResult>(string name, JsonTypeInfo<TRequest> requestInfo, JsonTypeInfo<TResult> resultInfo)
        => this.AddRequest(new MeshRequestTopic<TRequest, TResult>(name, requestInfo, resultInfo, null));


    /// <summary>
    /// Takes files other nodes send (<see cref="IMesh.SendFile"/>) into <paramref name="directory"/>, as
    /// <typeparamref name="THandler"/> decides. Without it, every file offered is refused. Sending needs nothing.
    /// </summary>
    public MeshBuilder Files<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] THandler>(string directory)
        where THandler : class, IMeshFileHandler
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (this.Settings.FilesDirectory != null)
            throw new InvalidOperationException("Files can only be set up once");

        this.Settings.FilesDirectory = directory;
        this.Settings.FileHandler = sp => sp.GetRequiredService<THandler>();
        this.Registrations.Add(s => s.TryAddSingleton<THandler>());
        return this;
    }


    /// <summary>
    /// Lets other nodes open media channels to this one (<see cref="IMesh.MediaChannelOpened"/>). Opening one needs
    /// nothing. <paramref name="maxPacketSize"/> is the largest packet either end may send.
    /// </summary>
    public MeshBuilder MediaChannels(int maxPacketSize = 16 * 1024)
    {
        if (maxPacketSize is < 64 or > 128 * 1024)
            throw new ArgumentOutOfRangeException(nameof(maxPacketSize), "A mesh media packet is 64 bytes - 128 KB");

        this.Settings.MediaMaxPacketSize = maxPacketSize;
        return this;
    }


    /// <summary>
    /// Decides whose messages to believe - see <see cref="IMeshTrust"/>. Without it every author whose signature checks
    /// out is believed.
    /// </summary>
    public MeshBuilder Trust<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TTrust>()
        where TTrust : class, IMeshTrust
    {
        this.Settings.Trust = sp => sp.GetRequiredService<TTrust>();
        this.Registrations.Add(s => s.TryAddSingleton<TTrust>());
        return this;
    }


    /// <summary>
    /// Decides whose messages to believe with a function
    /// </summary>
    public MeshBuilder Trust(Func<string, ReadOnlyMemory<byte>, CancellationToken, ValueTask<bool>> trust)
    {
        ArgumentNullException.ThrowIfNull(trust);
        var instance = new FuncTrust(trust);
        this.Settings.Trust = _ => instance;
        return this;
    }


    MeshBuilder AddTopic(MeshTopic topic)
    {
        this.ValidateName(topic.Name);
        if (this.Settings.Topics.Any(x => x.Type == topic.Type))
            throw new InvalidOperationException($"{topic.Type.Name} already has a topic - a type can carry one topic only");

        this.Settings.Topics.Add(topic);
        return this;
    }


    MeshBuilder AddRequest(MeshRequestTopic topic)
    {
        this.ValidateName(topic.Name);
        if (this.Settings.Requests.Any(x => x.RequestType == topic.RequestType))
            throw new InvalidOperationException($"{topic.RequestType.Name} already has a request topic - a type can carry one only");

        this.Settings.Requests.Add(topic);
        return this;
    }


    void ValidateName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.StartsWith(MeshProtocol.SystemTopicPrefix, StringComparison.Ordinal))
            throw new ArgumentException($"Topics starting with '{MeshProtocol.SystemTopicPrefix}' are the mesh's own", nameof(name));
        if (this.Settings.Topics.Any(x => x.Name == name) || this.Settings.Requests.Any(x => x.Name == name))
            throw new InvalidOperationException($"The topic '{name}' is already registered");
    }


    static byte? ToTtl(int? ttl)
    {
        if (ttl is < 1 or > 255)
            throw new ArgumentOutOfRangeException(nameof(ttl), "A topic's Ttl is 1-255");
        return (byte?)ttl;
    }


    internal void Validate()
    {
        if (this.HubConfiguration is null)
            throw new InvalidOperationException("The mesh needs Hub(...): the transports its link hub is served over");
        if (this.LinkConfiguration is null)
            throw new InvalidOperationException("The mesh needs Links(...): the transports it connects to neighbours over");
        this.Settings.Options.Validate();
    }


    sealed class FuncTrust(Func<string, ReadOnlyMemory<byte>, CancellationToken, ValueTask<bool>> trust) : IMeshTrust
    {
        public ValueTask<bool> TrustOrigin(string nodeId, ReadOnlyMemory<byte> publicKey, CancellationToken cancellationToken)
            => trust(nodeId, publicKey, cancellationToken);
    }
}


internal sealed class MeshSettings(string name, MeshIdentity identity)
{
    public string Name { get; } = name;
    public MeshIdentity Identity { get; } = identity;
    public MeshOptions Options { get; } = new();
    public List<MeshTopic> Topics { get; } = new();
    public List<MeshRequestTopic> Requests { get; } = new();
    public string? FilesDirectory { get; set; }
    public Func<IServiceProvider, IMeshFileHandler>? FileHandler { get; set; }
    public int? MediaMaxPacketSize { get; set; }
    public Func<IServiceProvider, IMeshTrust>? Trust { get; set; }
}
