using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Shiny.UniversalHubs.Protocol;

namespace Shiny.UniversalHubs;

public static partial class UniversalServerExtensions
{
    /// <summary>
    /// Registers a hub server: every hub it serves and the transports each one is served over, in one call. A hub is the
    /// same hub on every transport - its clients share Clients, Groups, MaxClients and ValidateClient. Start and stop it
    /// with <see cref="IUniversalHubHost"/> (or one hub with IHubContext&lt;THub&gt;).
    /// <code>
    /// services.AddUniversalServer(server => server
    ///     .Configure(o => o.LocalName = "Allan's iPad")
    ///     .AddHub&lt;GameHub&gt;("game", hub => hub
    ///         .MaxClients(6)
    ///         .UseBluetoothLE(ServiceUuid, GameCharacteristicUuid)
    ///         .UseHttp("_game._tcp")));
    /// </code>
    /// </summary>
    public static IServiceCollection AddUniversalServer(this IServiceCollection services, Action<UniversalServerBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        if (services.Any(x => x.ServiceType == typeof(UniversalServerMarker)))
            throw new InvalidOperationException("AddUniversalServer can only be called once - add every hub inside it");
        services.AddSingleton<UniversalServerMarker>();

        var server = new UniversalServerBuilder();
        configure(server);
        server.Validate();

        services.AddHubCore();
        foreach (var c in server.ProtocolActions)
            services.ConfigureHubProtocol(c);

        var options = new UniversalServerOptions();
        foreach (var c in server.ServerActions)
            c(options);
        services.AddSingleton(options);

        foreach (var hub in server.Hubs)
            hub.Register(services);

        services.TryAddSingleton<IHubMediaRooms>(sp => new HubMediaRooms(sp.GetService<ILogger<HubMediaRooms>>()));
        services.TryAddSingleton<UniversalHubHost>();
        services.TryAddSingleton<IUniversalHubHost>(sp => sp.GetRequiredService<UniversalHubHost>());

        if (server.DynamicHubs != null)
        {
            services.AddSingleton(server.DynamicHubs);
            services.TryAddSingleton<DynamicHubRegistry>();
            services.TryAddSingleton<IDynamicHubs>(sp => sp.GetRequiredService<DynamicHubRegistry>());
        }

        if (server.AcceptorRegistration != null)
            server.AcceptorRegistration(services);
        if (server.AuthenticatorRegistration != null)
            server.AuthenticatorRegistration(services);
        if (server.PairingSettings != null)
            services.AddSingleton(server.PairingSettings);
        if (server.AuthorizerRegistration != null)
            server.AuthorizerRegistration(services);
        options.Filters.AddRange(server.Filters);

        // closed by default: nobody finds out from a method that anyone could call
        var asking = services.Any(x => x.ServiceType == typeof(IHubAuthorizer)) ? null : server.Hubs.FirstOrDefault(x => HubDispatchers.Get(x.HubType).NeedsAuthorizer);
        if (asking != null)
            throw new InvalidOperationException($"{asking.HubType.Name} asks for permissions with [HubRequires] and nothing decides who has them - set up server.Authorize(...)");

        foreach (var setup in server.TransportSetups.Values)
            setup(services, server);

        // registrations add-on transports make once the server is set up
        foreach (var c in server.ServiceActions)
            c(services);

        return services;
    }


    /// <summary>
    /// A hub's name: how clients ask for it on every transport, so it travels in URLs and advertisements
    /// </summary>
    internal static void ValidateHubName(string name)
    {
        if (String.IsNullOrWhiteSpace(name) || !HubName().IsMatch(name))
            throw new ArgumentException($"'{name}' is not a valid hub name - use 1 to 64 letters, digits, '.', '_' or '-', starting with a letter or digit", nameof(name));
    }


    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")]
    private static partial Regex HubName();
}


/// <summary>
/// Sets up a hub server: its own settings, the hubs it serves, and the transports they use
/// </summary>
public sealed class UniversalServerBuilder
{
    readonly Dictionary<Type, List<object>> configurations = new();

    internal UniversalServerBuilder() { }

    internal List<Action<UniversalServerOptions>> ServerActions { get; } = new();
    internal List<Action<HubProtocolOptions>> ProtocolActions { get; } = new();
    internal List<UniversalHubBuilder> Hubs { get; } = new();
    internal DynamicHubOptions? DynamicHubs { get; private set; }
    internal Action<IServiceCollection>? AcceptorRegistration { get; private set; }
    internal Action<IServiceCollection>? AuthenticatorRegistration { get; private set; }
    internal HubPairingSettings? PairingSettings { get; private set; }

    /// <summary>
    /// Each transport the hubs use, by its type, and how it registers itself
    /// </summary>
    internal Dictionary<Type, Action<IServiceCollection, UniversalServerBuilder>> TransportSetups { get; } = new();

    /// <summary>
    /// The options of the transports set up once for the whole server, for <see cref="ITwoWayTransportBuilder"/> to share
    /// </summary>
    internal Dictionary<Type, object> TransportOptions { get; } = new();

    /// <summary>
    /// Registrations an add-on transport makes once the server is set up
    /// </summary>
    internal List<Action<IServiceCollection>> ServiceActions { get; } = new();


    /// <summary>
    /// The server's own settings, shared by every hub and transport: LocalName, HostId, resume, limits
    /// </summary>
    public UniversalServerBuilder Configure(Action<UniversalServerOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        this.ServerActions.Add(configure);
        return this;
    }


    /// <summary>
    /// Protocol limits (payload size, timeouts) - app-wide, so a client in the same app gets them too
    /// </summary>
    public UniversalServerBuilder Protocol(Action<HubProtocolOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        this.ProtocolActions.Add(configure);
        return this;
    }


    /// <summary>
    /// Serves <typeparamref name="THub"/> - a <see cref="UniversalHub{TContract}"/> - over
    /// the transports <paramref name="configure"/> picks (UseBluetoothLE, UseHttp, UseMultipeer, UseNearby; at least one)
    /// </summary>
    /// <param name="name">
    /// The hub's name - how clients ask for it on every transport, so they register the same one. 1 to 64 letters, digits,
    /// '.', '_' or '-'.
    /// </param>
    /// <param name="configure">This hub's rules and transports</param>
    public UniversalServerBuilder AddHub<THub>(
        string name,
        Action<UniversalHubBuilder> configure
    ) where THub : class
    {
        UniversalServerExtensions.ValidateHubName(name);
        ArgumentNullException.ThrowIfNull(configure);
        if (this.Hubs.Any(x => x.HubType == typeof(THub)))
            throw new InvalidOperationException($"{typeof(THub).Name} is already added");
        if (this.Hubs.Any(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"A hub named {name} is already added - each hub needs its own name");

        var hub = new UniversalHubBuilder(this, name, typeof(THub), services =>
        {
            // the generated constructor call - the container never constructs a hub by reflection
            services.AddTransient<THub>(static sp => HubDispatchers.Create<THub>(sp));
            services.AddSingleton<IHubContext<THub>>(sp =>
            {
                var host = sp.GetRequiredService<UniversalHubHost>();
                return new HubContext<THub>(() => host.Get(typeof(THub)).Runtime, host);
            });
        });
        configure(hub);
        this.Hubs.Add(hub);
        return this;
    }


    /// <summary>
    /// The app's say over who gets in, on every transport and every hub: called before a session exists - the HTTP request
    /// before its upgrade, the Multipeer invitation, the Nearby connection request, the BLE handshake - with what that
    /// transport can vouch for. Accept with the identity the app decided on (it becomes HostProperties) or refuse.
    /// ValidateClient still runs afterwards. Without an acceptor every transport accepts as before.
    /// <code>
    /// server.Accept(async (ctx, ct) =&gt; ctx.Nearby() is { } nearby
    ///     ? await ConfirmDigits(nearby.AuthenticationDigits, ct) ? HubAcceptResult.Accept() : HubAcceptResult.Reject("Declined")
    ///     : HubAcceptResult.Accept());
    /// </code>
    /// </summary>
    public UniversalServerBuilder Accept(Func<HubAcceptContext, CancellationToken, ValueTask<HubAcceptResult>> accept)
    {
        ArgumentNullException.ThrowIfNull(accept);
        this.SetAcceptor(services => services.AddSingleton<IHubAcceptor>(new DelegateHubAcceptor(accept)));
        return this;
    }


    /// <summary>
    /// The app's say over who gets in (see <see cref="Accept(Func{HubAcceptContext, CancellationToken, ValueTask{HubAcceptResult}})"/>),
    /// as a class the container creates once - so it can take services (a device store, a pairing UI)
    /// </summary>
    public UniversalServerBuilder Accept<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TAcceptor>()
        where TAcceptor : class, IHubAcceptor
    {
        this.SetAcceptor(services => services.AddSingleton<IHubAcceptor, TAcceptor>());
        return this;
    }


    /// <summary>
    /// The app's say over who gets in, created once by <paramref name="create"/> - no reflection in the container
    /// </summary>
    public UniversalServerBuilder Accept(Func<IServiceProvider, IHubAcceptor> create)
    {
        ArgumentNullException.ThrowIfNull(create);
        this.SetAcceptor(services => services.AddSingleton(create));
        return this;
    }


    /// <summary>
    /// Turns a client's access token (<c>o.AccessToken(...)</c>) into a user, on every transport: the hub sees it as
    /// <c>Context.User</c>. Return null to refuse the client. A <c>ClaimsPrincipal</c> will do; return a
    /// <see cref="HubSignIn"/> to say when it expires, unless its <c>exp</c> claim does.
    /// <code>
    /// server.Authenticate(async (token, ct) =&gt; await tokens.Validate(token, ct))
    /// </code>
    /// Clients without a token still get in, with no user, unless the hub says <c>RequireUser()</c>.
    /// </summary>
    public UniversalServerBuilder Authenticate(Func<string, CancellationToken, Task<HubSignIn?>> authenticate)
    {
        ArgumentNullException.ThrowIfNull(authenticate);
        return this.Authenticate(_ => new DelegateHubAuthenticator(authenticate));
    }


    /// <summary>
    /// Turns access tokens into users (see <see cref="Authenticate(Func{string, CancellationToken, Task{HubSignIn}})"/>), as a
    /// class the container creates once - so it can take services
    /// </summary>
    public UniversalServerBuilder Authenticate<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TAuthenticator>()
        where TAuthenticator : class, IHubAuthenticator
    {
        this.SetAuthenticator(services => services.AddSingleton<IHubAuthenticator, TAuthenticator>());
        return this;
    }


    /// <summary>
    /// Turns access tokens into users, created once by <paramref name="create"/> - no reflection in the container
    /// </summary>
    public UniversalServerBuilder Authenticate(Func<IServiceProvider, IHubAuthenticator> create)
    {
        ArgumentNullException.ThrowIfNull(create);
        this.SetAuthenticator(services => services.AddSingleton(create));
        return this;
    }


    /// <summary>
    /// Lets clients that pair (<c>o.Pairing(...)</c>) in, over an encrypted link on every transport. The first time, both
    /// people compare a short code; after that the devices recognize each other. The hub sees who it is as
    /// <c>Context.User</c>. Clients that don't pair still get into hubs without <c>RequirePairing()</c>. Needs an
    /// <see cref="IHubKeyStore"/> in the container.
    /// <code>
    /// server.Pairing(p =&gt; p.Confirm((device, code, ct) =&gt; ui.Ask($"Does {device} show {code}?", ct)))
    /// </code>
    /// </summary>
    public UniversalServerBuilder Pairing(Action<HubPairingBuilder> configure)
    {
        if (this.PairingSettings != null)
            throw new InvalidOperationException("Pairing is set up already - a device pairs once, for every hub");

        this.PairingSettings = HubPairingBuilder.Build(configure);
        return this;
    }


    /// <summary>
    /// Runs a filter around the calls and streams of every hub (see <see cref="IHubFilter"/>), created once by the container
    /// </summary>
    public UniversalServerBuilder Filter<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TFilter>() where TFilter : class, IHubFilter
    {
        this.ServiceActions.Add(static services => services.TryAddSingleton<TFilter>());
        return this.Filter(static sp => sp.GetRequiredService<TFilter>());
    }


    /// <summary>
    /// Runs a filter around every hub's calls and streams, created once by <paramref name="create"/> - no reflection in the container
    /// </summary>
    public UniversalServerBuilder Filter(Func<IServiceProvider, IHubFilter> create)
    {
        ArgumentNullException.ThrowIfNull(create);
        this.Filters.Add(new HubFilterRegistration(create));
        return this;
    }


    /// <summary>
    /// Runs a function around every hub's calls and streams
    /// </summary>
    public UniversalServerBuilder Filter(Func<HubFilterContext, HubFilterDelegate, ValueTask> filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var instance = new DelegateHubFilter(filter);
        return this.Filter(_ => instance);
    }


    internal List<HubFilterRegistration> Filters { get; } = new();
    internal Action<IServiceCollection>? AuthorizerRegistration { get; private set; }


    /// <summary>
    /// Decides who has the permissions hub methods ask for with <c>[HubRequires("...")]</c>, as a class the container creates once
    /// </summary>
    public UniversalServerBuilder Authorize<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TAuthorizer>()
        where TAuthorizer : class, IHubAuthorizer
        => this.SetAuthorizer(services => services.AddSingleton<IHubAuthorizer, TAuthorizer>());


    /// <summary>
    /// Decides who has the permissions hub methods ask for, created once by <paramref name="create"/> - no reflection in the container
    /// </summary>
    public UniversalServerBuilder Authorize(Func<IServiceProvider, IHubAuthorizer> create)
    {
        ArgumentNullException.ThrowIfNull(create);
        return this.SetAuthorizer(services => services.AddSingleton(create));
    }


    /// <summary>
    /// Decides who has the permissions hub methods ask for with a function
    /// <code>
    /// server.Authorize((call, permission, ct) =&gt; roles.Has(call.Client.UserId, permission))
    /// </code>
    /// </summary>
    public UniversalServerBuilder Authorize(Func<HubFilterContext, string, CancellationToken, ValueTask<bool>> isAllowed)
    {
        ArgumentNullException.ThrowIfNull(isAllowed);
        return this.SetAuthorizer(services => services.AddSingleton<IHubAuthorizer>(new DelegateHubAuthorizer(isAllowed)));
    }


    UniversalServerBuilder SetAuthorizer(Action<IServiceCollection> register)
    {
        if (this.AuthorizerRegistration != null)
            throw new InvalidOperationException("A universal server has one authorizer - tell hubs apart in it (HubFilterContext.Hub)");

        this.AuthorizerRegistration = register;
        return this;
    }


    void SetAuthenticator(Action<IServiceCollection> register)
    {
        if (this.AuthenticatorRegistration != null)
            throw new InvalidOperationException("A universal server has one authenticator - tell different kinds of token apart in it");

        this.AuthenticatorRegistration = register;
    }


    void SetAcceptor(Action<IServiceCollection> register)
    {
        if (this.AcceptorRegistration != null)
            throw new InvalidOperationException("A universal server has one acceptor - decide every transport and hub in it (HubAcceptContext.Transport, .Hub)");

        this.AcceptorRegistration = register;
    }


    /// <summary>
    /// Lets hubs be defined while the app runs - by a downloaded web app, say - through <see cref="IDynamicHubs"/>. They
    /// are served over every transport this server has set up, and the server may start with no compiled hubs at all.
    /// How many there may be is fixed here; what each transport lets them use is set on that transport (eg.
    /// HttpTransportOptions.DynamicServiceTypes).
    /// </summary>
    public UniversalServerBuilder AllowDynamicHubs(Action<DynamicHubOptions>? configure = null)
    {
        var options = this.DynamicHubs ?? new DynamicHubOptions();
        configure?.Invoke(options);
        if (options.MaxHubs < 1)
            throw new InvalidOperationException("MaxHubs must be at least 1");

        this.DynamicHubs = options;
        return this;
    }


    /// <summary>
    /// Sets up a transport of your own on the server: <typeparamref name="TTransport"/> is created by DI, once, however
    /// many hubs use it. Hubs pick it with <see cref="UniversalHubBuilder.UseTransport{TTransport}"/>, which sets it up
    /// too - call this for a server that only has dynamic hubs, which are served over every transport set up here.
    /// </summary>
    public UniversalServerBuilder AddTransport<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TTransport>()
        where TTransport : class, IHubTransport
    {
        // a first-party transport's own setup (server.BluetoothLE, UseHttp, ...) wins over this one
        this.TransportSetups.TryAdd(typeof(TTransport), static (services, _) =>
        {
            services.TryAddSingleton<TTransport>();
            services.AddSingleton<IHubTransport>(sp => sp.GetRequiredService<TTransport>());
        });
        return this;
    }


    /// <summary>
    /// Sets up a transport with its own registration - once, however many hubs use it. Replaces a plain
    /// <see cref="AddTransport{TTransport}"/> setup of the same type.
    /// </summary>
    internal void SetUpTransport<TTransport>(Action<IServiceCollection, UniversalServerBuilder> setup) where TTransport : IHubTransport
        => this.TransportSetups[typeof(TTransport)] = setup;


    internal bool IsSetUp<TTransport>() where TTransport : IHubTransport => this.TransportSetups.ContainsKey(typeof(TTransport));


    /// <summary>
    /// Keeps a transport's settings for when it registers itself
    /// </summary>
    internal void Configure<TTransport, T>(Action<T> configure) where TTransport : IHubTransport
    {
        if (!this.configurations.TryGetValue(typeof(TTransport), out var list))
            this.configurations[typeof(TTransport)] = list = new();

        list.Add(configure);
    }


    internal IEnumerable<Action<T>> GetConfigurations<TTransport, T>() where TTransport : IHubTransport
        => this.configurations.TryGetValue(typeof(TTransport), out var list) ? list.OfType<Action<T>>() : [];


    /// <summary>
    /// Registration mistakes throw here, at registration
    /// </summary>
    internal void Validate()
    {
        if (this.Hubs.Count == 0 && this.DynamicHubs == null)
            throw new InvalidOperationException("A universal server needs at least one hub - call AddHub (or AllowDynamicHubs to add them while the app runs)");

        var bare = this.Hubs.FirstOrDefault(x => x.Transports.Count == 0);
        if (bare != null)
            throw new InvalidOperationException($"{bare.Name} isn't served over any transport - call UseBluetoothLE, UseHttp, UseMultipeer, UseNearby or UseTransport on it");

        var unpaired = this.PairingSettings == null ? this.Hubs.FirstOrDefault(x => x.Options.RequirePairing) : null;
        if (unpaired != null)
            throw new InvalidOperationException($"{unpaired.Name} only takes paired devices, and this server can't pair - set up server.Pairing(...)");

        if (this.DynamicHubs == null)
        {
            var unused = this.TransportSetups.Keys.FirstOrDefault(t => !this.Hubs.Any(x => x.Transports.Contains(t)));
            if (unused != null)
                throw new InvalidOperationException($"{unused.Name} is set up but no hub is served over it - add it to a hub");
        }
        else if (this.TransportSetups.Count == 0)
        {
            throw new InvalidOperationException("Dynamic hubs need at least one transport set up on the server");
        }
    }
}


/// <summary>
/// Sets up one hub: its rules and the transports it is served over
/// </summary>
public sealed class UniversalHubBuilder
{
    readonly Action<IServiceCollection> register;
    readonly Dictionary<Type, object> settings = new();


    internal UniversalHubBuilder(UniversalServerBuilder server, string name, Type hubType, Action<IServiceCollection> register)
    {
        this.Server = server;
        this.Name = name;
        this.HubType = hubType;
        this.register = register;
    }


    /// <summary>
    /// The hub's name - how clients ask for it on every transport
    /// </summary>
    public string Name { get; }

    internal UniversalServerBuilder Server { get; }
    internal Type HubType { get; }
    internal HashSet<Type> Transports { get; } = new();
    internal HubOptions Options { get; } = new();
    internal IHubSerializer? HubSerializer { get; private set; }


    /// <summary>
    /// The serializer this hub's calls, results and pushes use, instead of the app's IHubSerializer. A client without it
    /// falls back to the app's, then to JSON.
    /// </summary>
    public UniversalHubBuilder Serializer(IHubSerializer serializer)
    {
        ArgumentNullException.ThrowIfNull(serializer);
        this.HubSerializer = serializer;
        return this;
    }


    internal Dictionary<Type, IHubSerializer> TransportSerializers { get; } = new();

    /// <summary>
    /// The serializer this hub uses over one transport - a compact one over Bluetooth, say. A client that has it too uses
    /// it; any other falls back to the hub's, the app's, then JSON.
    /// </summary>
    public UniversalHubBuilder Serializer<TTransport>(IHubSerializer serializer) where TTransport : class, IHubTransport
    {
        ArgumentNullException.ThrowIfNull(serializer);
        this.TransportSerializers[typeof(TTransport)] = serializer;
        return this;
    }


    internal Dictionary<Type, int> Compression { get; } = new();

    /// <summary>
    /// Compresses calls, results and pushes of at least <paramref name="minSize"/> bytes over one transport, both ways, when
    /// it makes them smaller. Off unless set. Files and media never are. Don't use it for a hub that sends a secret together
    /// with text a stranger chose: the size of the result can give the secret away.
    /// </summary>
    public UniversalHubBuilder Compress<TTransport>(int minSize = HubCompression.DefaultMinSize) where TTransport : class, IHubTransport
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(minSize, 1);
        this.Compression[typeof(TTransport)] = minSize;
        return this;
    }


    /// <summary>
    /// The most clients connected at once, counted across every transport - 8 unless set, null for no limit
    /// </summary>
    public UniversalHubBuilder MaxClients(int? maxClients)
    {
        if (maxClients < 1)
            throw new ArgumentOutOfRangeException(nameof(maxClients), "MaxClients must be at least 1, or null for no limit");

        this.Options.MaxClients = maxClients;
        return this;
    }


    /// <summary>
    /// A gate for incoming clients, on every transport - return a rejection reason to refuse, or null to accept. It runs
    /// before GetUserId and OnConnectedAsync, and sees the client's handshake <c>Properties</c> (eg. a token) and the
    /// <c>HostProperties</c> the host app attached when it accepted the connection. It also sees a connected client's new
    /// name when it renames itself.
    /// </summary>
    public UniversalHubBuilder ValidateClient(Func<HandshakeInfo, string?> validate)
    {
        ArgumentNullException.ThrowIfNull(validate);
        this.Options.ValidateClient = validate;
        return this;
    }


    /// <summary>
    /// How many calls one client may have running at once - 16 unless set, null for no limit. The next
    /// <paramref name="waiting"/> wait their turn, in the order they were made; past that a call fails with
    /// HubRemoteException.TooManyCalls. Streams have their own limit (<see cref="MaxConcurrentStreams"/>).
    /// </summary>
    public UniversalHubBuilder MaxConcurrentCalls(int? max, int waiting = 64)
    {
        if (max < 1)
            throw new ArgumentOutOfRangeException(nameof(max), "MaxConcurrentCalls must be at least 1, or null for no limit");
        ArgumentOutOfRangeException.ThrowIfNegative(waiting);

        this.Options.MaxConcurrentCalls = max;
        this.Options.MaxWaitingCalls = waiting;
        return this;
    }


    /// <summary>
    /// How many calls, one-way calls and streams one client may send each second (<see cref="HubOptions.MaxMessagesPerSecond"/>)
    /// </summary>
    public UniversalHubBuilder MaxMessagesPerSecond(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        this.Options.MaxMessagesPerSecond = limit;
        return this;
    }


    /// <summary>
    /// The largest <see cref="HubFile"/> a client may send, null for no limit - 100 MB unless set. A method can refuse a
    /// smaller one itself: throw before reading it.
    /// </summary>
    public UniversalHubBuilder Files(long? maxSize)
    {
        if (maxSize < 1)
            throw new ArgumentOutOfRangeException(nameof(maxSize), "Files need room for at least a byte - or null for no limit");

        this.Options.MaxFileSize = maxSize;
        return this;
    }


    /// <summary>
    /// The largest <see cref="HubMedia"/> packet (64 KB unless set, at most 1 MB), and how much media one client may have
    /// open at once (4 unless set)
    /// </summary>
    public UniversalHubBuilder Media(int maxPacketSize = HubLaneLimits.DefaultMaxPacketSize, int maxOpen = HubLaneLimits.DefaultMaxMedia)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPacketSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxPacketSize, HubLaneLimits.None.MaxPacketSize);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxOpen, 0);
        this.Options.MaxMediaPacketSize = maxPacketSize;
        this.Options.MaxOpenMedia = maxOpen;
        return this;
    }


    /// <summary>
    /// How many streams one client may have running at once - 16 unless set, null for no limit
    /// </summary>
    public UniversalHubBuilder MaxConcurrentStreams(int? max)
    {
        if (max < 1)
            throw new ArgumentOutOfRangeException(nameof(max), "MaxConcurrentStreams must be at least 1, or null for no limit");

        this.Options.MaxConcurrentStreams = max;
        return this;
    }


    /// <summary>
    /// Runs each client's calls one at a time, in the order it made them - without it, calls sent back to back overlap and
    /// can finish in any order. Streams still run beside them. A method must not wait for something that needs another
    /// call from the same client (a client call whose handler calls the hub back): that call waits for the method.
    /// </summary>
    public UniversalHubBuilder CallsInOrder() => this.MaxConcurrentCalls(1, this.Options.MaxWaitingCalls);


    /// <summary>
    /// Sends clients the type and message of every exception a method throws. Without it only a HubException's message is
    /// sent; anything else becomes "The call failed" with an id that is in the host's log. For development only.
    /// </summary>
    public UniversalHubBuilder DetailedErrors(bool enabled = true)
    {
        this.Options.DetailedErrors = enabled;
        return this;
    }


    /// <summary>
    /// Logs a warning for each call of this hub that runs longer than <paramref name="threshold"/> - its method, transport
    /// and how long it took - and counts it in <c>shiny.hubs.call.slow</c>. Takes the place of the server's
    /// <see cref="UniversalServerOptions.SlowCallThreshold"/>; <see cref="TimeSpan.Zero"/> turns it off for this hub.
    /// Streams aren't counted: they run as long as they are read.
    /// </summary>
    public UniversalHubBuilder SlowCalls(TimeSpan threshold)
    {
        if (threshold < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(threshold), "SlowCalls must not be negative");

        this.Options.SlowCalls = threshold;
        return this;
    }


    /// <summary>
    /// Runs a filter around the calls and streams of this hub (see <see cref="IHubFilter"/>), created once by the container
    /// </summary>
    public UniversalHubBuilder Filter<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TFilter>() where TFilter : class, IHubFilter
    {
        this.Server.ServiceActions.Add(static services => services.TryAddSingleton<TFilter>());
        return this.Filter(static sp => sp.GetRequiredService<TFilter>());
    }


    /// <summary>
    /// Runs a filter around this hub's calls and streams, created once by <paramref name="create"/> - no reflection in the container
    /// </summary>
    public UniversalHubBuilder Filter(Func<IServiceProvider, IHubFilter> create)
    {
        ArgumentNullException.ThrowIfNull(create);
        this.Options.Filters.Add(new HubFilterRegistration(create));
        return this;
    }


    /// <summary>
    /// Runs a function around this hub's calls and streams
    /// </summary>
    public UniversalHubBuilder Filter(Func<HubFilterContext, HubFilterDelegate, ValueTask> filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var instance = new DelegateHubFilter(filter);
        return this.Filter(_ => instance);
    }


    /// <summary>
    /// Refuses clients nobody is signed in on: no access token the server's <c>Authenticate</c> took, and no login on the
    /// HTTP request. In the hub, <c>Context.User</c> is then never null.
    /// </summary>
    public UniversalHubBuilder RequireUser()
    {
        this.Options.RequireUser = true;
        return this;
    }


    /// <summary>
    /// Refuses clients whose device isn't paired with this one (<see cref="UniversalServerBuilder.Pairing"/>), so everything
    /// to and from the hub is encrypted on every transport
    /// </summary>
    public UniversalHubBuilder RequirePairing()
    {
        this.Options.RequirePairing = true;
        return this;
    }


    /// <summary>
    /// Says the hub is meant to be open to anyone who can reach it. A hub with no acceptor and no ValidateClient logs a
    /// warning when it starts; this silences it.
    /// </summary>
    public UniversalHubBuilder AllowAnyone()
    {
        this.Options.AllowAnyone = true;
        return this;
    }


    /// <summary>
    /// Serves the hub over a transport of your own, setting it up on the server too (<see cref="UniversalServerBuilder.AddTransport{TTransport}"/>).
    /// </summary>
    /// <param name="settings">
    /// What the transport needs to know about this hub - it reads it back with <see cref="IHubBinding.GetSettings{T}"/>,
    /// by this object's type
    /// </param>
    public UniversalHubBuilder UseTransport<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TTransport>(object? settings = null)
        where TTransport : class, IHubTransport
    {
        this.Use<TTransport>(settings);
        this.Server.AddTransport<TTransport>();
        return this;
    }


    /// <summary>
    /// Serves the hub over <typeparamref name="TTransport"/>, with what that transport needs to know about it - the caller
    /// sets the transport up
    /// </summary>
    internal void Use<TTransport>(object? transportSettings) where TTransport : IHubTransport
    {
        if (!this.Transports.Add(typeof(TTransport)))
            throw new InvalidOperationException($"{this.Name} is already served over {typeof(TTransport).Name}");

        if (transportSettings != null)
            this.settings[transportSettings.GetType()] = transportSettings;
    }


    internal T? GetSettings<T>() where T : class => this.settings.TryGetValue(typeof(T), out var value) ? (T)value : null;

    internal void Register(IServiceCollection services)
    {
        if (this.TransportSerializers.Keys.FirstOrDefault(x => !this.Transports.Contains(x)) is { } unused)
            throw new InvalidOperationException($"{this.Name} has a serializer for {unused.Name} but isn't served over it");
        if (this.Compression.Keys.FirstOrDefault(x => !this.Transports.Contains(x)) is { } unserved)
            throw new InvalidOperationException($"{this.Name} compresses over {unserved.Name} but isn't served over it");

        if (this.HubType.IsAssignableTo(typeof(IHubWithInstances)) && this.Options.CreateInstances == null)
            throw new InvalidOperationException($"{this.HubType.Name} is a game - add it with AddGame");

        this.register(services);
        services.AddSingleton(new HubRegistration(this.HubType, this.Name, this.Options, this.Transports.ToHashSet(), new Dictionary<Type, object>(this.settings), this.HubSerializer, this.TransportSerializers, this.Compression));
    }
}


internal sealed class UniversalServerMarker;
