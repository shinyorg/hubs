using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs;

/// <summary>
/// Starts and stops hosting. Every hub at once (<see cref="Start"/> / <see cref="Stop"/>), or one hub at a time
/// (<see cref="StartHub{THub}"/> / <see cref="StopHub{THub}"/>) - an always-on hub beside one that only runs on demand.
/// Either way a hub is the same hub on every transport it is served over: its clients share Clients, Groups, MaxClients and
/// IHubContext.
/// </summary>
public interface IUniversalHubHost
{
    /// <summary>
    /// Every transport set up on this server, supported here or not (<see cref="IHubTransport.IsSupported"/>)
    /// </summary>
    IReadOnlyList<IHubTransport> Transports { get; }

    /// <summary>
    /// The transports at least one hub is accepting clients on
    /// </summary>
    IReadOnlyList<IHubTransport> RunningTransports { get; }

    /// <summary>
    /// The addresses the HTTP server listens on while any hub is hosted over HTTP
    /// </summary>
    IReadOnlyList<string> ListenUrls { get; }

    /// <summary>
    /// Starts every hub on every transport it was set up with. A transport that can't start (Bluetooth off, no network,
    /// not this platform) is skipped as long as another one starts - the result says which did. Throws when none could.
    /// </summary>
    Task<IReadOnlyList<IHubTransport>> Start(CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts every hub on <paramref name="transports"/> only (each hub only on those it was set up with) - the types of
    /// transports set up on this server. See <see cref="Start(CancellationToken)"/>.
    /// </summary>
    Task<IReadOnlyList<IHubTransport>> Start(IEnumerable<Type> transports, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stops every hub on every transport. Connected clients are told why (<see cref="HubDisconnectReason.ServerShutdown"/>).
    /// </summary>
    Task Stop(string? reason = null);

    /// <summary>
    /// Stops every hub on <paramref name="transports"/> only; their clients on those transports are told why. A hub left
    /// running on another transport keeps its other clients.
    /// </summary>
    Task Stop(IEnumerable<Type> transports, string? reason = null);

    /// <summary>
    /// Starts only <typeparamref name="THub"/>, like <see cref="Start(CancellationToken)"/>
    /// </summary>
    Task<IReadOnlyList<IHubTransport>> StartHub<THub>(CancellationToken cancellationToken = default) where THub : class;

    /// <summary>
    /// Starts only <typeparamref name="THub"/> on <paramref name="transports"/> only
    /// </summary>
    Task<IReadOnlyList<IHubTransport>> StartHub<THub>(IEnumerable<Type> transports, CancellationToken cancellationToken = default) where THub : class;

    /// <summary>
    /// Stops only <typeparamref name="THub"/> on every transport; its clients are told why
    /// </summary>
    Task StopHub<THub>(string? reason = null) where THub : class;

    /// <summary>
    /// Stops only <typeparamref name="THub"/> on <paramref name="transports"/> only
    /// </summary>
    Task StopHub<THub>(IEnumerable<Type> transports, string? reason = null) where THub : class;

    /// <summary>
    /// The transports <typeparamref name="THub"/> is accepting clients on
    /// </summary>
    IReadOnlyList<IHubTransport> GetRunningTransports<THub>() where THub : class;

    /// <summary>
    /// A hub started or stopped on a transport - <see cref="RunningTransports"/> may have changed
    /// </summary>
    event EventHandler? RunningChanged;

    /// <summary>
    /// Changes the host's name without stopping anything: sets <see cref="UniversalServerOptions.LocalName"/>, re-advertises
    /// under it on the transports that advertise, and tells every connected client (<see cref="IHubConnection.HostRenamed"/>).
    /// </summary>
    Task Rename(string? localName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Every connection <paramref name="device"/> has to this host's hubs (<see cref="HubConnectedClient.Device"/>): the same
    /// proven id, or the same radio
    /// <code>
    /// var hubs = host.ConnectionsOf(this.Context.Device).Select(x =&gt; x.Hub);
    /// </code>
    /// </summary>
    IReadOnlyList<HubDeviceConnection> ConnectionsOf(HubDevice? device) => [];

    /// <summary>
    /// Runs the app's acceptor (<see cref="IHubAcceptor"/>) for a peer that wants in, with its timeout - for a transport of
    /// your own to call before it sets up a session, the way the first-party transports do. Accepted when the app has none.
    /// Put the accepted <see cref="HubAcceptResult.HostProperties"/> on the handshake (<c>HandshakeInfo.HostProperties</c>).
    /// </summary>
    Task<HubAcceptResult> Accept(HubAcceptContext context, CancellationToken cancellationToken = default)
        => Task.FromResult(HubAcceptResult.Accepted);

    /// <summary>
    /// A file finished moving, over any transport
    /// </summary>
    [Obsolete("Take or return a HubFile in a hub method, and await its Completion instead. Goes in the next major version.")]
    event EventHandler<HubFileTransferredEventArgs>? FileTransferred;

    /// <summary>
    /// Progress of a file moving over L2CAP
    /// </summary>
    [Obsolete("Take or return a HubFile in a hub method, and use its Progress instead. Goes in the next major version.")]
    event EventHandler<HubFileProgressEventArgs>? FileTransferProgress;
}


public static class UniversalHubHostExtensions
{
    /// <summary>
    /// Starts every hub set up with <typeparamref name="TTransport"/> on it
    /// </summary>
    public static Task<IReadOnlyList<IHubTransport>> Start<TTransport>(this IUniversalHubHost host, CancellationToken cancellationToken = default)
        where TTransport : IHubTransport
        => host.Start([typeof(TTransport)], cancellationToken);

    /// <summary>
    /// Stops every hub on <typeparamref name="TTransport"/>
    /// </summary>
    public static Task Stop<TTransport>(this IUniversalHubHost host, string? reason = null) where TTransport : IHubTransport
        => host.Stop([typeof(TTransport)], reason);

    /// <summary>
    /// Starts <typeparamref name="THub"/> on <typeparamref name="TTransport"/>
    /// </summary>
    public static Task<IReadOnlyList<IHubTransport>> StartHub<THub, TTransport>(this IUniversalHubHost host, CancellationToken cancellationToken = default)
        where THub : class
        where TTransport : IHubTransport
        => host.StartHub<THub>([typeof(TTransport)], cancellationToken);

    /// <summary>
    /// Stops <typeparamref name="THub"/> on <typeparamref name="TTransport"/>
    /// </summary>
    public static Task StopHub<THub, TTransport>(this IUniversalHubHost host, string? reason = null)
        where THub : class
        where TTransport : IHubTransport
        => host.StopHub<THub>([typeof(TTransport)], reason);

    /// <summary>
    /// Whether any hub is accepting clients on <typeparamref name="TTransport"/>
    /// </summary>
    public static bool IsRunning<TTransport>(this IUniversalHubHost host) where TTransport : IHubTransport
        => host.RunningTransports.Any(x => x.GetType() == typeof(TTransport));

    /// <summary>
    /// The transport of type <typeparamref name="TTransport"/> (exactly - a transport's type is its identity), null when it
    /// isn't set up on this server
    /// </summary>
    public static TTransport? GetTransport<TTransport>(this IUniversalHubHost host) where TTransport : class, IHubTransport
        => (TTransport?)host.Transports.FirstOrDefault(x => x.GetType() == typeof(TTransport));
}


/// <summary>
/// A transport that listens on addresses - HTTP
/// </summary>
internal interface IListeningTransport
{
    IReadOnlyList<string> ListenUrls { get; }
}


internal sealed class UniversalHubHost : IUniversalHubHost
{
    readonly IServiceProvider services;
    readonly UniversalServerOptions options;
    readonly HubProtocolOptions protocolOptions;
    readonly IHubSerializer serializer;
    readonly ILoggerFactory? loggerFactory;
    readonly ILogger? logger;
    readonly SemaphoreSlim gate = new(1, 1);
    readonly List<HubEntry> compiled = new();
    readonly ConcurrentDictionary<HubEntry, byte> warnedOpen = new();
    readonly ConcurrentDictionary<string, HubEntry> dynamic = new(StringComparer.OrdinalIgnoreCase);
    readonly object dynamicGate = new();


    public UniversalHubHost(
        IServiceProvider services,
        UniversalServerOptions options,
        HubProtocolOptions protocolOptions,
        IHubSerializer serializer,
        IEnumerable<HubRegistration> registrations,
        ILoggerFactory? loggerFactory = null
    )
    {
        this.services = services;
        this.options = options;
        this.protocolOptions = protocolOptions;
        this.serializer = serializer;
        this.loggerFactory = loggerFactory;
        this.logger = loggerFactory?.CreateLogger<UniversalHubHost>();

        foreach (var reg in registrations)
        {
            var runtime = this.CreateRuntime(new HubDefinition(reg.HubType, reg.Key, reg.Options), HubDispatchers.Get(reg.HubType), reg.HubType.Name, null, new HubSerializers(
                [reg.Serializer, this.serializer, this.Json()],
                reg.TransportSerializers
            ), reg.Compression);
            this.compiled.Add(new HubEntry(reg.Key, reg.HubType.Name, reg.HubType, reg.Transports, reg.Settings, runtime));
        }
    }


    public UniversalServerOptions Options => this.options;

    /// <summary>
    /// The app's acceptor, as the transports run it
    /// </summary>
    public HubAcceptance Acceptance => this.acceptance ??= new HubAcceptance(
        this.services.GetService<IHubAcceptor>(),
        this.options,
        this.loggerFactory?.CreateLogger<HubAcceptance>()
    );
    HubAcceptance? acceptance;

    public Task<HubAcceptResult> Accept(HubAcceptContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        return this.Acceptance.Accept(context, cancellationToken);
    }
    public bool HasAuthorizer => this.services.GetService<IHubAuthorizer>() != null;
    public bool FilesEnabled => this.options.FileTransfers != null;

    /// <summary>
    /// The media channels' packet limit, null when they're off (<see cref="UniversalServerOptions.EnableMediaChannels"/>)
    /// </summary>
    public int? MediaMaxPacketSize => this.options.MediaChannels?.MaxPacketSize;
    public string? HostName => this.options.LocalName;
    public string HostId => this.options.HostId;

    /// <summary>
    /// Every hub: the compiled ones, then any dynamic hubs added while the app runs
    /// </summary>
    public IReadOnlyList<HubEntry> Hubs => this.compiled.Concat(this.dynamic.Values).ToList();

    /// <summary>
    /// Every transport set up on this server
    /// </summary>
    public IReadOnlyList<IHubTransport> Transports => this.transports ??= this.services.GetServices<IHubTransport>().ToList();
    IReadOnlyList<IHubTransport>? transports;

    public IReadOnlyList<IHubTransport> RunningTransports
    {
        get
        {
            var hubs = this.Hubs;
            return this.Transports.Where(x => hubs.Any(x.IsRunning)).ToList();
        }
    }

    public IReadOnlyList<string> ListenUrls => this.Transports.OfType<IListeningTransport>().FirstOrDefault()?.ListenUrls ?? [];

    public event EventHandler<HubFileTransferredEventArgs>? FileTransferred;
    public event EventHandler<HubFileProgressEventArgs>? FileTransferProgress;
    public event EventHandler? RunningChanged;

    /// <summary>
    /// A client left its hub, on any transport - transports drop what they issued it (file and media tokens)
    /// </summary>
    public event Action<string>? ClientGone;


    public HubEntry Get(Type hubType)
        => this.compiled.FirstOrDefault(x => x.HubType == hubType)
           ?? throw new InvalidOperationException($"{hubType.Name} is not registered - add it with AddUniversalServer(server => server.AddHub<{hubType.Name}>(...))");

    public HubEntry? FindByKey(string? key)
        => key == null ? null : this.Hubs.FirstOrDefault(x => x.Key.Equals(key, StringComparison.OrdinalIgnoreCase));


    public Task<IReadOnlyList<IHubTransport>> Start(CancellationToken cancellationToken = default)
        => this.StartAll(null, cancellationToken);

    public Task<IReadOnlyList<IHubTransport>> Start(IEnumerable<Type> transports, CancellationToken cancellationToken = default)
        => this.StartAll(this.Resolve(transports), cancellationToken);

    Task<IReadOnlyList<IHubTransport>> StartAll(IReadOnlyList<IHubTransport>? transports, CancellationToken cancellationToken)
    {
        var hubs = this.Hubs;
        if (hubs.Count == 0)
            throw new InvalidOperationException("No hubs to start - add them with AddUniversalServer, or add dynamic hubs first");

        return this.StartHubs(hubs, transports, cancellationToken);
    }

    public Task Stop(string? reason = null)
        => this.StopHubs(this.Hubs, null, new HubDisconnect(HubDisconnectReason.ServerShutdown, reason));

    public Task Stop(IEnumerable<Type> transports, string? reason = null)
        => this.StopHubs(this.Hubs, this.Resolve(transports), new HubDisconnect(HubDisconnectReason.ServerShutdown, reason));

    public Task<IReadOnlyList<IHubTransport>> StartHub<THub>(CancellationToken cancellationToken = default) where THub : class
        => this.StartHubs([this.Get(typeof(THub))], null, cancellationToken);

    public Task<IReadOnlyList<IHubTransport>> StartHub<THub>(IEnumerable<Type> transports, CancellationToken cancellationToken = default) where THub : class
        => this.StartHubs([this.Get(typeof(THub))], this.Resolve(transports), cancellationToken);

    public Task StopHub<THub>(string? reason = null) where THub : class
        => this.StopHubs([this.Get(typeof(THub))], null, new HubDisconnect(HubDisconnectReason.ServerShutdown, reason ?? "Hub stopped"));

    public Task StopHub<THub>(IEnumerable<Type> transports, string? reason = null) where THub : class
        => this.StopHubs([this.Get(typeof(THub))], this.Resolve(transports), new HubDisconnect(HubDisconnectReason.ServerShutdown, reason ?? "Hub stopped"));

    public IReadOnlyList<IHubTransport> GetRunningTransports<THub>() where THub : class => this.RunningOn(this.Get(typeof(THub)));


    public IReadOnlyList<IHubTransport> RunningOn(IHubBinding hub) => this.Transports.Where(x => x.IsRunning(hub)).ToList();


    /// <summary>
    /// The transports set up on this server of the requested types - asking for one that isn't is a mistake
    /// </summary>
    public IReadOnlyList<IHubTransport> Resolve(IEnumerable<Type> types)
    {
        ArgumentNullException.ThrowIfNull(types);
        var wanted = types.Distinct().ToList();
        if (wanted.Count == 0)
            throw new ArgumentException("Pick at least one transport", nameof(types));

        var missing = wanted.FirstOrDefault(t => !this.Transports.Any(x => x.GetType() == t));
        if (missing != null)
            throw new ArgumentException($"{missing.Name} is not a transport set up on this server", nameof(types));

        return this.Transports.Where(x => wanted.Contains(x.GetType())).ToList();
    }


    /// <param name="transports">The transports to start on - null for every one</param>
    public async Task<IReadOnlyList<IHubTransport>> StartHubs(IReadOnlyList<HubEntry> hubs, IReadOnlyList<IHubTransport>? transports, CancellationToken cancellationToken)
    {
        var asked = transports ?? this.Transports;
        await this.gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var errors = new List<Exception>();
            var toStart = asked
                .Select(x => (Transport: x, Hubs: hubs.Where(h => h.UsesTransport(x) && !x.IsRunning(h)).ToList<IHubBinding>()))
                .Where(x => x.Hubs.Count > 0);

            foreach (var (transport, stopped) in toStart)
            {
                if (transport.IsSupported)
                {
                    try
                    {
                        await transport.Start(stopped, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // a transport this platform doesn't have is expected, not a problem
                        if (ex is PlatformNotSupportedException)
                            this.logger?.LogDebug("{Transport} hosting is not available here: {Message}", transport.DisplayName, ex.Message);
                        else
                            this.logger?.LogWarning(ex, "{Transport} hosting did not start", transport.DisplayName);
                        errors.Add(ex);
                    }
                }
                else
                {
                    this.logger?.LogDebug("{Transport} hosting is not available here", transport.DisplayName);
                    errors.Add(new PlatformNotSupportedException($"{transport.DisplayName} is not available on this device"));
                }
            }
            this.UpdateRunning(hubs);
            this.WarnAboutOpenHubs(hubs);

            var running = asked.Where(x => hubs.Any(x.IsRunning)).ToList();
            if (running.Count == 0)
            {
                throw errors.Count switch
                {
                    // eg. Multipeer alone, when no hub was set up with it
                    0 => new InvalidOperationException($"None of {String.Join(", ", asked.Select(x => x.DisplayName))} is set up for these hubs"),
                    1 => errors[0],
                    _ => new AggregateException("No transport could start", errors)
                };
            }
            return running;
        }
        finally
        {
            this.gate.Release();
            this.RunningChanged?.Invoke(this, EventArgs.Empty);
        }
    }


    /// <param name="transports">The transports to stop on - null for every one</param>
    public async Task StopHubs(IReadOnlyList<HubEntry> hubs, IReadOnlyList<IHubTransport>? transports, HubDisconnect disconnect)
    {
        await this.gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var toStop = (transports ?? this.Transports)
                .Select(x => (Transport: x, Hubs: hubs.Where(x.IsRunning).ToList<IHubBinding>()))
                .Where(x => x.Hubs.Count > 0);

            foreach (var (transport, running) in toStop)
            {
                try
                {
                    await transport.Stop(running, disconnect).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    this.logger?.LogWarning(ex, "{Transport} hosting did not stop cleanly", transport.DisplayName);
                }
            }
            this.UpdateRunning(hubs);

            // a hub running nowhere keeps nobody - anyone a transport didn't account for goes too
            foreach (var hub in hubs.Where(x => !x.Runtime.IsRunning))
                await hub.Runtime.DisconnectAll(disconnect).ConfigureAwait(false);
        }
        finally
        {
            this.gate.Release();
            this.RunningChanged?.Invoke(this, EventArgs.Empty);
        }
    }


    // a hub anyone nearby can use is fine for a party game and a surprise for everything else
    /// <summary>
    /// How this host pairs - null when it doesn't
    /// </summary>
    internal HubPairingSide? Pairing => this.pairing ??= this.services.GetService<HubPairingSettings>() is { } settings
        ? new HubPairingSide(settings, this.services.GetRequiredService<HubPairings>())
        : null;
    HubPairingSide? pairing;


    void WarnAboutOpenHubs(IEnumerable<HubEntry> hubs)
    {
        if (this.Acceptance.Enabled)
            return;

        foreach (var hub in hubs.Where(x => x.Runtime.IsRunning && x.Runtime.Registration.Options is { ValidateClient: null, AllowAnyone: false, RequireUser: false, RequirePairing: false } && this.warnedOpen.TryAdd(x, 0)))
            this.logger?.LogWarning("Anyone who can reach {Hub} can use it: it has no acceptor (server.Accept), no ValidateClient, no RequireUser and no RequirePairing. Add one, or say it is meant to be open with hub.AllowAnyone()", hub.Name);
    }


    // IHubContext.IsRunning and the runtime's own check: running on any transport
    void UpdateRunning(IEnumerable<HubEntry> hubs)
    {
        foreach (var hub in hubs)
            hub.Runtime.IsRunning = this.Transports.Any(x => x.IsRunning(hub));
    }


    public IReadOnlyList<HubDeviceConnection> ConnectionsOf(HubDevice? device) => device == null
        ? []
        : this.Hubs
            .Where(x => !x.Runtime.Registration.Options.IsInternal)
            .SelectMany(hub => hub.Runtime.Clients.Where(x => device.IsSameAs(x.Device)).Select(x => new HubDeviceConnection(hub.Key, hub.HubType, x)))
            .ToList();


    public async Task Rename(string? localName, CancellationToken cancellationToken = default)
    {
        await this.gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (String.Equals(this.options.LocalName, localName, StringComparison.Ordinal))
                return;

            this.options.LocalName = localName;
            foreach (var transport in this.Transports)
            {
                try
                {
                    await transport.HostRenamed(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    this.logger?.LogWarning(ex, "{Transport} could not re-advertise under the new name", transport.DisplayName);
                }
            }

            // every hub, running or not - clients are told on whichever transport they're on
            await Task.WhenAll(this.Hubs.Select(x => x.Runtime.SetHostName(localName, cancellationToken))).ConfigureAwait(false);
            this.logger?.LogInformation("Host renamed to '{Name}'", localName);
        }
        finally
        {
            this.gate.Release();
        }
    }


    // ---- dynamic hubs ----

    /// <summary>
    /// Adds a hub while the app runs. It doesn't start until asked.
    /// </summary>
    public HubEntry AddDynamic(string key, string name, HubOptions options, IHubHandler handler, IReadOnlySet<Type> transports, IReadOnlyDictionary<Type, object> settings)
    {
        lock (this.dynamicGate)
        {
            if (this.FindByKey(key) != null)
                throw new InvalidOperationException($"A hub named {key} already exists");

            var runtime = this.CreateRuntime(
                new HubDefinition(typeof(HandlerHub), key, options),
                new HandlerDispatcher(handler),
                name,
                () => new HandlerHub(handler),
                // dynamic hubs are JSON: their handlers see each value exactly as the caller wrote it
                new HubSerializers([this.Json()])
            );
            var entry = new HubEntry(key, name, null, transports, settings, runtime);
            this.dynamic[key] = entry;
            this.logger?.LogInformation("Added hub {Hub}", name);
            return entry;
        }
    }


    /// <summary>
    /// Stops a dynamic hub on every transport, disconnects anyone left, and forgets it
    /// </summary>
    public async Task RemoveDynamic(HubEntry entry, string? reason)
    {
        var disconnect = new HubDisconnect(HubDisconnectReason.ServerShutdown, reason ?? "Hub removed");
        await this.StopHubs([entry], null, disconnect).ConfigureAwait(false);
        await entry.Runtime.DisconnectAll(disconnect).ConfigureAwait(false);
        this.dynamic.TryRemove(new KeyValuePair<string, HubEntry>(entry.Key, entry));
        this.logger?.LogInformation("Removed hub {Hub}", entry.Name);
    }


    // ---- what the transports report ----

    internal void OnFileTransferred(HubFileTransferredEventArgs args) => this.FileTransferred?.Invoke(this, args);
    internal void OnFileProgress(HubFileProgressEventArgs args) => this.FileTransferProgress?.Invoke(this, args);


    JsonHubSerializer Json() => this.serializer as JsonHubSerializer ?? new JsonHubSerializer(this.services.GetService<ISerializer>());


    HubFilters? CreateFilters(HubOptions hub, IHubDispatcher dispatcher)
    {
        var added = hub.IsInternal ? [] : this.options.Filters.Concat(hub.Filters).ToList();
        var requires = dispatcher.HasRequirements || hub.Requirements.Count > 0;
        if (added.Count == 0 && !requires)
            return null;

        // a dynamic hub's handler may not care about upper and lower case, so its requirements don't either
        IReadOnlyList<HubRequirement> Requires(string method) => hub.Requirements.Count == 0
            ? dispatcher.Requires(method)
            : hub.Requirements.Where(x => x.Method == null || x.Method.Equals(method, StringComparison.OrdinalIgnoreCase)).Select(x => x.Requirement).ToList();

        return new HubFilters(() =>
        {
            var filters = added.Select(x => x.Get(this.services)).ToList();
            if (requires)
                filters.Insert(0, new HubPermissionFilter(Requires, () => this.services.GetService<IHubAuthorizer>()));
            return filters;
        });
    }


    HubRuntime CreateRuntime(HubDefinition registration, IHubDispatcher dispatcher, string name, Func<object>? createHub, HubSerializers serializers, IReadOnlyDictionary<Type, int>? compression = null)
    {
        var runtime = new HubRuntime(
            registration,
            dispatcher,
            this.services,
            this.protocolOptions,
            serializers.For(null)[0],
            this.loggerFactory?.CreateLogger($"Shiny.UniversalHubs.{name}"),
            name,
            createHub,
            serializers
        )
        {
            HostName = this.options.LocalName,
            Filters = this.CreateFilters(registration.Options, dispatcher),
            Compression = compression ?? new Dictionary<Type, int>(),
            ResumeWindow = registration.Options.ResumeWindow ?? this.options.ResumeWindow,
            ResumeBufferSize = this.options.ResumeBufferSize,
            GetUserId = this.options.GetUserId,
            Authenticator = this.services.GetService<IHubAuthenticator>(),
            AuthenticateTimeout = this.options.AcceptTimeout,
            ClientCallTimeout = this.options.ClientCallTimeout
        };
        runtime.Instances = registration.Options.CreateInstances?.Invoke(runtime, this.services);
        runtime.ClientDisconnected += (_, e) =>
        {
            this.ClientGone?.Invoke(e.Client.Id);
        };
        return runtime;
    }
}
