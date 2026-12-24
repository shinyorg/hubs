using System.Reactive.Disposables;
using System.Reactive.Linq;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs;

/// <summary>
/// A hub client that reaches its host over whichever of its transports can - Bluetooth LE, HTTP, Multipeer, Nearby or your
/// own. Everything from IHubProxy works the same on any of them - the generated proxy
/// (<see cref="IHubProxy{TContract}.Hub"/>), events, Disconnected and the file methods.
/// </summary>
public interface IUniversalHubClient<out TContract> : IHubProxy<TContract> where TContract : class
{
    /// <summary>
    /// Every transport this client has, in priority order - supported here or not (<see cref="IHubClientTransport.IsSupported"/>)
    /// </summary>
    IReadOnlyList<IHubClientTransport> Transports { get; }

    /// <summary>
    /// The transport carrying the current connection, null while disconnected
    /// </summary>
    IHubClientTransport? Transport { get; }

    /// <summary>
    /// The host's clock as this client sees it, with the round trip and its jitter. Measured with a small ping about once a
    /// second while connected, from the first time this is used.
    /// </summary>
    HubClock Clock { get; }

    /// <summary>
    /// Whether <paramref name="transport"/> (a client transport type this client has) may be used - every transport is,
    /// until <see cref="SetEnabled"/> turns it off
    /// </summary>
    bool IsEnabled(Type transport);

    /// <summary>
    /// Turns a transport on or off while the app runs - to test each one on its own, or to let the user pick. A disabled
    /// transport leaves running discoveries (the hosts it saw lose it) and is never connected over. Disabling the
    /// transport the connection is on disconnects it.
    /// </summary>
    Task SetEnabled(Type transport, bool enabled);

    /// <summary>
    /// A transport was enabled or disabled
    /// </summary>
    event EventHandler? EnabledChanged;

    /// <summary>
    /// Watches for hosts over every transport at once. A host seen several ways is one <see cref="HubHostInfo"/>, raised
    /// again whenever any side changes. Dispose the subscription to stop. A transport that can't scan (Bluetooth off, no
    /// Wi-Fi) is skipped; the others keep going.
    /// </summary>
    IObservable<HubHostInfo> DiscoverAll();

    /// <summary>
    /// Watches for hosts over <paramref name="transports"/> only - client transport types this client has
    /// </summary>
    IObservable<HubHostInfo> DiscoverAll(IEnumerable<Type> transports);

    /// <summary>
    /// Connects over the first transport the host is seen on, in priority order (<see cref="HubConnectOptions.Prefer{TTransport}"/>
    /// first), falling back to the next when one fails. A host refusing the client (full, ValidateClient) is not retried,
    /// unless <see cref="HubConnectOptions.KeepTrying"/> says to.
    /// <para>
    /// Safe to call from anywhere, as often as you like. Connected to <paramref name="host"/> (same <see cref="HubHostInfo.Key"/>)
    /// or on the way there - another Connect, a resume, KeepConnected's tries - it waits for that and returns once connected,
    /// rather than connecting twice. A Connect to another host replaces one still under way, which throws
    /// <see cref="OperationCanceledException"/>; a connection already made to another host is never dropped for it
    /// (<see cref="InvalidOperationException"/>: disconnect first). Once Disconnect is called, no Connect from before it
    /// succeeds, even one that had just connected.
    /// </para>
    /// </summary>
    Task Connect(HubHostInfo host, HubConnectOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns once the client is Connected: at once if it is, otherwise when the connect, resume or KeepConnected try
    /// under way gets there. Throws <see cref="HubDisconnectedException"/> when the client is Disconnected with nothing
    /// trying, or everything trying stops without connecting.
    /// </summary>
    Task WaitForConnected(CancellationToken cancellationToken = default);
}


public static class UniversalHubClientTransportExtensions
{
    /// <summary>
    /// Whether <typeparamref name="TTransport"/> may be used
    /// </summary>
    public static bool IsEnabled<TTransport>(this IUniversalHubClient<object> client) where TTransport : IHubClientTransport
        => client.IsEnabled(typeof(TTransport));

    /// <summary>
    /// Turns <typeparamref name="TTransport"/> back on
    /// </summary>
    public static Task Enable<TTransport>(this IUniversalHubClient<object> client) where TTransport : IHubClientTransport
        => client.SetEnabled(typeof(TTransport), true);

    /// <summary>
    /// Turns <typeparamref name="TTransport"/> off - see <see cref="IUniversalHubClient{TContract}.SetEnabled"/>
    /// </summary>
    public static Task Disable<TTransport>(this IUniversalHubClient<object> client) where TTransport : IHubClientTransport
        => client.SetEnabled(typeof(TTransport), false);

    /// <summary>
    /// Uses <typeparamref name="TTransport"/> and turns every other transport off
    /// </summary>
    public static async Task Solo<TTransport>(this IUniversalHubClient<object> client) where TTransport : IHubClientTransport
    {
        await client.SetEnabled(typeof(TTransport), true).ConfigureAwait(false);
        foreach (var other in client.Transports.Where(x => x.GetType() != typeof(TTransport)))
            await client.SetEnabled(other.GetType(), false).ConfigureAwait(false);
    }
}


internal static class UniversalHubClientErrors
{
    // HubProxy reports a refusal (full, ValidateClient, not running) this way on every transport
    public static bool IsRefusal(Exception ex)
        => ex is HubPairingException || ex is HubException && ex.Message.StartsWith("Host refused", StringComparison.Ordinal);

    // the app disconnected (or disposed the client) while connecting - not a reason to try the next transport
    public static bool IsAppDisconnect(Exception ex)
        => ex is HubDisconnectedException { Disconnect.Reason: HubDisconnectReason.ClientDisconnect };

    // the host turned the sign-in down (HubRuntime's two refusals, at a connect or a resume): trying again with the same
    // token changes nothing
    public static bool IsSignInRefusal(string? message)
        => message != null
           && (message.Contains(HubRuntime.NotSignedIn, StringComparison.Ordinal) || message.Contains(HubRuntime.SignInFirst, StringComparison.Ordinal));
}


/// <summary>
/// The waits between KeepConnected's tries - the first, and the longest it doubles to (tests shorten them)
/// </summary>
internal static class KeepConnectedDelays
{
    public static TimeSpan First { get; set; } = TimeSpan.FromSeconds(1);
    public static TimeSpan Max { get; set; } = TimeSpan.FromSeconds(30);
}


internal sealed class UniversalHubClient<TContract> : IUniversalHubClient<TContract>, IDisposable, IAsyncDisposable where TContract : class
{
    readonly IHubProxy<TContract> inner;
    readonly HubProxy client;
    readonly Lazy<IReadOnlyList<IHubClientTransport>> transports;
    readonly UniversalHubClientOptions options;
    readonly ILogger? logger;
    readonly Func<string?> localHostId;
    readonly HashSet<Type> disabled = new();
    readonly object reconnectGate = new();
    IHubClientTransport? connectedThrough;

    // KeepConnected: what the live connection was made with (set once an app's Connect has connected), what the app's
    // Connect under way asks for, and the loop getting back to keepTo, if one runs
    KeepTarget? keepTo;
    KeepTarget? pending;
    CancellationTokenSource? reconnecting;
    Task reconnectLoop = Task.CompletedTask;
    volatile bool disposed;

    // the app's Connect under way - one at a time: a later one to another host replaces it, one to the same host waits for it
    AppConnect? connecting;
    // the host the current (or last) connection was made to
    HubHostInfo? connectedTo;
    HubDisconnect? lastDisconnect;
    // completed (and replaced) whenever the client may have connected or stopped trying - what WaitForConnected waits on
    TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // a class, so an app's Connect knows its own among later ones
    sealed record KeepTarget(HubHostInfo Host, HubConnectOptions? Options);

    enum AppConnectEnd { None, Replaced, Disconnected }

    sealed class AppConnect(HubHostInfo host, CancellationToken cancellationToken)
    {
        int ended;
        public HubHostInfo Host { get; } = host;
        public CancellationTokenSource Stop { get; } = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public AppConnectEnd Ended => (AppConnectEnd)Volatile.Read(ref this.ended);

        // not under the client's gate: a cancel runs continuations inline
        public void End(AppConnectEnd why)
        {
            Interlocked.CompareExchange(ref this.ended, (int)why, (int)AppConnectEnd.None);
            try
            {
                this.Stop.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // it finished as it was ended
            }
        }
    }


    /// <param name="transports">Creates the client's transports, in priority order</param>
    /// <param name="localHostId">The HostId of the server this app runs, if it runs one - discovery leaves it out</param>
    public UniversalHubClient(
        IHubProxy<TContract> inner,
        UniversalHubClientOptions options,
        Func<IReadOnlyList<IHubClientTransport>> transports,
        ILoggerFactory? loggerFactory = null,
        Func<string?>? localHostId = null
    )
    {
        this.inner = inner;
        this.localHostId = localHostId ?? (() => null);
        this.client = (HubProxy)(object)inner;
        this.client.DescribeTransport = () => Volatile.Read(ref this.connectedThrough)?.DisplayName;
        this.transports = new(transports);
        this.options = options;
        this.logger = loggerFactory?.CreateLogger<UniversalHubClient<TContract>>();
        this.client.LatencyInterval = options.LatencyInterval;
        if (options.KeepConnected)
        {
            // before the app's own handlers: a connection is kept before anything it does can end it
            this.inner.Connected += this.OnConnected;
            this.inner.Disconnected += this.OnDisconnected;
        }

        // after KeepConnected's handlers, so a waiter woken by a drop already sees the tries it started. Only a change to
        // Connected wakes waiters: a drop is seen through Disconnected, a failed try when its Connect or loop ends.
        this.inner.StatusChanged += (_, e) =>
        {
            if (e.Status == HubClientStatus.Connected)
                this.Pulse();
        };
        this.inner.Disconnected += (_, disconnect) =>
        {
            Volatile.Write(ref this.lastDisconnect, disconnect);
            this.Pulse();
        };
    }


    public IReadOnlyList<IHubClientTransport> Transports => this.transports.Value;

    IReadOnlyList<Type> Priority => this.Transports.Select(x => x.GetType()).ToList();

    public IHubClientTransport? Transport => this.inner.Status is HubClientStatus.Connected or HubClientStatus.Reconnecting
        ? this.connectedThrough
        : null;


    public event EventHandler? EnabledChanged;

    public bool IsEnabled(Type transport)
    {
        this.Validate(transport);
        lock (this.disabled)
            return !this.disabled.Contains(transport);
    }


    public async Task SetEnabled(Type transport, bool enabled)
    {
        this.Validate(transport);
        bool changed;
        lock (this.disabled)
            changed = enabled ? this.disabled.Remove(transport) : this.disabled.Add(transport);

        if (!changed)
            return;

        this.logger?.LogInformation("{Transport} {State}", transport.Name, enabled ? "enabled" : "disabled");
        this.EnabledChanged?.Invoke(this, EventArgs.Empty);

        if (!enabled && this.Transport?.GetType() == transport)
        {
            await this.inner.Disconnect().ConfigureAwait(false);
            // KeepConnected carries on over the transports left (or the one, once it is turned back on)
            if (this.options.KeepConnected)
                this.StartReconnecting(new HubDisconnect(HubDisconnectReason.ClientDisconnect, $"{transport.Name} was turned off"));
        }
    }


    void Validate(Type transport)
    {
        ArgumentNullException.ThrowIfNull(transport);
        if (!this.Transports.Any(x => x.GetType() == transport))
            throw new ArgumentException($"{transport.Name} is not a transport this hub client has", nameof(transport));
    }


    public IObservable<HubHostInfo> DiscoverAll() => this.Discover(this.Transports);

    public IObservable<HubHostInfo> DiscoverAll(IEnumerable<Type> transports)
    {
        ArgumentNullException.ThrowIfNull(transports);
        var wanted = transports.ToList();
        var unknown = wanted.FirstOrDefault(t => !this.Transports.Any(x => x.GetType() == t));
        if (unknown != null)
            throw new ArgumentException($"{unknown.Name} is not a transport this hub client has", nameof(transports));

        return this.Discover(this.Transports.Where(x => wanted.Contains(x.GetType())).ToList());
    }


    IObservable<HubHostInfo> Discover(IReadOnlyList<IHubClientTransport> transports) => Observable.Create<HubHostInfo>(observer =>
    {
        var hosts = new Dictionary<string, HubHostInfo>(StringComparer.OrdinalIgnoreCase);
        var scans = new Dictionary<IHubClientTransport, IDisposable>();
        var gate = new object();
        var priority = this.Priority;
        var context = new HubClientContext(this.client, new HubHandshakeOptions());
        var local = this.localHostId();
        var disposed = false;

        void Publish(string name, HubHostInfo updated)
        {
            if (updated.Transports.Count == 0)
                hosts.Remove(name);
            else
                hosts[name] = updated;
            observer.OnNext(updated);
        }

        void Update(IHubClientTransport transport, HubHostSighting seen)
        {
            lock (gate)
            {
                // a scan that was stopped may still report on its way out
                if (!scans.ContainsKey(transport))
                    return;

                // this app's own server, heard over Wi-Fi, Multipeer or Nearby - known by its HostId, never by its name,
                // which another device can share. BLE carries no HostId, but a device doesn't hear its own advertisement.
                if (seen.HostId != null && seen.HostId == local)
                    return;

                // gone from a host that was never listed (this app's own, left out above): nothing to take away
                if (seen.Endpoint == null && !hosts.ContainsKey(seen.Name))
                    return;

                var current = hosts.TryGetValue(seen.Name, out var existing) ? existing : new HubHostInfo(seen.Name, seen.Name, null);
                var updated = current.With(transport.GetType(), seen.Endpoint, priority);
                if (seen.HostId != null)
                    updated = updated with { HostId = seen.HostId };

                Publish(seen.Name, updated);
            }
        }

        // under the gate: scan over what is enabled, stop what isn't - the hosts a stopped scan saw lose it
        void Sync()
        {
            if (disposed)
                return;

            foreach (var transport in transports.Where(x => x.IsSupported))
            {
                var enabled = this.IsEnabled(transport.GetType());
                if (enabled && !scans.ContainsKey(transport))
                {
                    try
                    {
                        scans[transport] = Disposable.Empty;
                        scans[transport] = transport.Discover(context).Subscribe(
                            seen => Update(transport, seen),
                            ex => this.logger?.LogWarning(ex, "{Transport} discovery stopped", transport.DisplayName)
                        );
                    }
                    catch (Exception ex)
                    {
                        this.logger?.LogWarning(ex, "{Transport} discovery is unavailable", transport.DisplayName);
                    }
                }
                else if (!enabled && scans.Remove(transport, out var scan))
                {
                    scan.Dispose();
                    var type = transport.GetType();
                    foreach (var host in hosts.Values.Where(x => x.Endpoints.ContainsKey(type)).ToList())
                        Publish(host.Key, host.With(type, null, priority));
                }
            }
        }

        void OnEnabledChanged(object? sender, EventArgs e)
        {
            lock (gate)
                Sync();
        }

        lock (gate)
            Sync();
        this.EnabledChanged += OnEnabledChanged;

        return () =>
        {
            this.EnabledChanged -= OnEnabledChanged;
            lock (gate)
            {
                disposed = true;
                foreach (var scan in scans.Values)
                    scan.Dispose();
                scans.Clear();
            }
        };
    });


    public async Task Connect(HubHostInfo host, HubConnectOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        ObjectDisposedException.ThrowIf(this.disposed, this);
        var keepTrying = options?.KeepTrying == true;

        // connected to this host, or on the way there: wait for that rather than connect twice. Only when it ends without
        // connecting does a connect that keeps trying go on with its own.
        if (this.IsHeadingTo(host))
        {
            if (await this.Settle(cancellationToken).ConfigureAwait(false))
                return;

            if (!keepTrying)
                throw new HubDisconnectedException($"Could not connect to {host.Name}", Volatile.Read(ref this.lastDisconnect));
        }
        await this.ConnectAsApp(host, options, keepTrying, cancellationToken).ConfigureAwait(false);
    }


    public async Task WaitForConnected(CancellationToken cancellationToken = default)
    {
        if (!await this.Settle(cancellationToken).ConfigureAwait(false))
            throw new HubDisconnectedException("The client is not connected, and nothing is connecting it", Volatile.Read(ref this.lastDisconnect));
    }


    // true once Connected, false once nothing is trying to get there
    async Task<bool> Settle(CancellationToken cancellationToken)
    {
        while (true)
        {
            // taken before looking, so a change after the look completes it
            var next = Volatile.Read(ref this.changed).Task;
            if (this.inner.Status == HubClientStatus.Connected)
                return true;

            if (!this.IsTrying)
                return false;

            await next.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }


    bool IsTrying
    {
        get
        {
            lock (this.reconnectGate)
                return this.connecting != null || this.reconnecting != null || this.inner.Status is HubClientStatus.Connecting or HubClientStatus.Reconnecting;
        }
    }


    // connected to the host, or something under way is getting there: the app's connect, a resume, KeepConnected's tries
    bool IsHeadingTo(HubHostInfo host)
    {
        lock (this.reconnectGate)
        {
            if (this.connecting is { } app)
                return SameHost(app.Host, host);

            if (this.reconnecting != null && this.keepTo is { } keep)
                return SameHost(keep.Host, host);

            return this.inner.Status != HubClientStatus.Disconnected && this.connectedTo is { } to && SameHost(to, host);
        }
    }


    // discovery keys hosts by name, an address by its URL - neither cares about case
    static bool SameHost(HubHostInfo a, HubHostInfo b) => String.Equals(a.Key, b.Key, StringComparison.OrdinalIgnoreCase);


    void Pulse()
        => Interlocked.Exchange(ref this.changed, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();


    async Task ConnectAsApp(HubHostInfo host, HubConnectOptions? options, bool keepTrying, CancellationToken cancellationToken)
    {
        var mine = new AppConnect(host, cancellationToken);
        AppConnect? previous;
        lock (this.reconnectGate)
        {
            if (this.disposed)
            {
                mine.Stop.Dispose();
                throw new ObjectDisposedException(this.GetType().FullName);
            }
            previous = this.connecting;
            this.connecting = mine;
        }

        try
        {
            // the connect before this one gives way, and is gone (a connection it made let go) before this one starts
            if (previous != null)
            {
                previous.End(AppConnectEnd.Replaced);
                await previous.Done.Task.ConfigureAwait(false);
            }

            // the app's own connect ends whatever KeepConnected was getting back to: a try still under way is waited
            // for, and a connection it made anyway is let go, so this connect finds the client Disconnected
            var (stopped, wasTrying) = this.StopReconnecting();
            await stopped.ConfigureAwait(false);
            if (wasTrying && this.inner.Status != HubClientStatus.Disconnected)
                await this.inner.Disconnect().ConfigureAwait(false);

            // kept once it connects (OnConnected); a connect refused for being already connected changes nothing, and
            // one that fails keeps nothing
            var target = new KeepTarget(host, options);
            if (this.options.KeepConnected)
            {
                lock (this.reconnectGate)
                {
                    if (this.inner.Status == HubClientStatus.Disconnected)
                    {
                        this.keepTo = null;
                        this.pending = target;
                    }
                }
            }

            try
            {
                await this.ConnectTrying(host, options, keepTrying, mine.Stop.Token).ConfigureAwait(false);

                // replaced or disconnected just as it connected: the connection goes, and so does this connect
                if (mine.Ended != AppConnectEnd.None)
                {
                    await this.inner.Disconnect().ConfigureAwait(false);
                    throw Ended(mine.Ended);
                }
            }
            catch (Exception ex) when (mine.Ended != AppConnectEnd.None && ex is not HubDisconnectedException { Disconnect.Reason: HubDisconnectReason.ClientDisconnect } || mine.Ended == AppConnectEnd.Replaced)
            {
                throw Ended(mine.Ended);
            }
            finally
            {
                lock (this.reconnectGate)
                {
                    if (ReferenceEquals(this.pending, target))
                        this.pending = null;
                }
            }
        }
        finally
        {
            lock (this.reconnectGate)
            {
                if (ReferenceEquals(this.connecting, mine))
                    this.connecting = null;
            }
            mine.Done.TrySetResult();
            mine.Stop.Dispose();
            this.Pulse();
        }
    }


    static Exception Ended(AppConnectEnd why) => why == AppConnectEnd.Replaced
        ? new OperationCanceledException("Another Connect replaced this one")
        : new HubDisconnectedException("The client disconnected while connecting", new HubDisconnect(HubDisconnectReason.ClientDisconnect));


    // ConnectCore, and with KeepTrying again and again (KeepConnected's waits) until it connects or is stopped
    async Task ConnectTrying(HubHostInfo host, HubConnectOptions? options, bool keepTrying, CancellationToken cancellationToken)
    {
        var delay = KeepConnectedDelays.First;
        var attempts = 0;
        var done = false;
        while (!done)
        {
            attempts++;
            try
            {
                await this.ConnectCore(host, options, cancellationToken).ConfigureAwait(false);
                done = true;
                if (attempts > 1)
                    this.logger?.LogInformation("Connected to {Host} after {Attempts} tries", host.Name, attempts);
            }
            catch (Exception ex) when (keepTrying && !cancellationToken.IsCancellationRequested && this.WorthTryingAgain(ex))
            {
                this.logger?.LogInformation("Could not connect to {Host} (try {Attempt}): {Error}", host.Name, attempts, ex.Message);
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                delay = delay * 2 > KeepConnectedDelays.Max ? KeepConnectedDelays.Max : delay * 2;
            }
            catch (Exception ex) when (cancellationToken.IsCancellationRequested && ex is not OperationCanceledException)
            {
                // stopped in the middle of a try: a transport may wrap the cancel in its own error ("Could not connect"),
                // but a canceled connect says so - whether it was stopped between tries or during one
                throw new OperationCanceledException("The connect was canceled", ex, cancellationToken);
            }
        }
    }


    // a refusal too (a hub stopped for now, or full), as KeepConnected does - but not what needs a person (pairing, a
    // sign-in turned down), the app's own disconnect, or a client already connected some other way
    bool WorthTryingAgain(Exception ex)
        => ex is not (HubPairingException or InvalidOperationException or OperationCanceledException or ObjectDisposedException)
           && !UniversalHubClientErrors.IsSignInRefusal(ex.Message)
           && !UniversalHubClientErrors.IsAppDisconnect(ex)
           && this.inner.Status == HubClientStatus.Disconnected;


    async Task ConnectCore(HubHostInfo host, HubConnectOptions? options, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(this.disposed, this);
        options ??= new HubConnectOptions();

        // already connected (or connecting) - say so, rather than trying every transport and failing each the same way
        if (this.inner.Status != HubClientStatus.Disconnected)
            throw new InvalidOperationException($"Client is already {this.inner.Status}");

        var handshake = options.ToHandshake() with { AutomaticReconnect = this.options.AutomaticReconnect, Tokens = this.options.Tokens, Pairing = this.options.PairingSettings is { } pairing ? new HubPairingSide(pairing, this.client.Services.Pairings!()) : null };
        var serializers = this.options.ResolveSerializers(this.client.Services.Serializers);
        var order = options
            .Order(this.Transports)
            .Where(x => x.IsSupported && this.IsEnabled(x.GetType()) && host.Endpoints.ContainsKey(x.GetType()))
            .ToList();

        var errors = new List<Exception>();
        foreach (var transport in order)
        {
            // set before the attempt, so the proxy's Connected handlers already see it - and put back when it fails, so
            // Transport never names a transport that isn't carrying the connection
            var previous = Interlocked.Exchange(ref this.connectedThrough, transport);
            Volatile.Write(ref this.connectedTo, host);
            try
            {
                var context = new HubClientContext(this.client, handshake with { Serializers = serializers.For(transport.GetType()) });
                await transport.Connect(context, host, cancellationToken).ConfigureAwait(false);
                this.logger?.LogInformation("Connected to {Host} over {Transport}", host.Name, transport.DisplayName);
                return;
            }
            catch (Exception ex) when (UniversalHubClientErrors.IsRefusal(ex) || UniversalHubClientErrors.IsAppDisconnect(ex) || cancellationToken.IsCancellationRequested)
            {
                Interlocked.CompareExchange(ref this.connectedThrough, previous, transport);
                throw;
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref this.connectedThrough, previous, transport);
                this.logger?.LogInformation(ex, "Could not reach {Host} over {Transport}", host.Name, transport.DisplayName);
                errors.Add(ex);
            }
        }

        throw errors.Count switch
        {
            0 => new HubException(
                $"{host.Name} is not reachable over any transport this client may use - seen over "
                + (host.Transports.Count == 0 ? "nothing" : String.Join(", ", host.Transports.Select(x => this.Transports.FirstOrDefault(t => t.GetType() == x)?.DisplayName ?? x.Name)))
            ),
            1 => errors[0],
            _ => new HubException($"Could not reach {host.Name}: {String.Join("; ", errors.Select(x => x.Message))}", new AggregateException(errors))
        };
    }


    // ---- IHubProxy<TContract> ----

    public TContract Hub => this.inner.Hub;
    public HubClock Clock => this.client.Clock;
    internal HubProxy Proxy => this.client;
    public HubClientStatus Status => this.inner.Status;
    public string? HostName => this.inner.HostName;
    public string? ClientName => this.inner.ClientName;

    public event EventHandler<HubStatusChangedEventArgs>? StatusChanged
    {
        add => this.inner.StatusChanged += value;
        remove => this.inner.StatusChanged -= value;
    }

    public event EventHandler? Connected
    {
        add => this.inner.Connected += value;
        remove => this.inner.Connected -= value;
    }

    public event EventHandler<HubDisconnect>? Disconnected
    {
        add => this.inner.Disconnected += value;
        remove => this.inner.Disconnected -= value;
    }

    public event EventHandler<string?>? HostRenamed
    {
        add => this.inner.HostRenamed += value;
        remove => this.inner.HostRenamed -= value;
    }

    public async Task Disconnect()
    {
        AppConnect? under;
        lock (this.reconnectGate)
        {
            this.keepTo = null;
            under = this.connecting;
        }
        // a Connect under way fails, even one that has just connected
        under?.End(AppConnectEnd.Disconnected);
        var (stopped, _) = this.StopReconnecting();
        await stopped.ConfigureAwait(false);
        await this.inner.Disconnect().ConfigureAwait(false);
        this.Pulse();
    }


    // the container is going: no more tries, and the connection goes with it
    public void Dispose()
    {
        this.EndKeeping();
        ((IDisposable)this.client).Dispose();
    }


    // as Dispose, once a try under way has seen it is over - so nothing of it outlives the container
    public async ValueTask DisposeAsync()
    {
        var stopped = this.EndKeeping();
        try
        {
            await stopped.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            this.logger?.LogDebug("A try to connect again was still running at dispose");
        }
        ((IDisposable)this.client).Dispose();
    }


    Task EndKeeping()
    {
        AppConnect? under;
        lock (this.reconnectGate)
        {
            this.disposed = true;
            this.keepTo = null;
            this.pending = null;
            under = this.connecting;
        }
        under?.End(AppConnectEnd.Disconnected);
        var stopped = this.StopReconnecting().Stopped;
        this.Pulse();
        return stopped;
    }


    // ---- KeepConnected ----

    // the app's Connect has connected: this is what to get back to. The loop's own connections change nothing.
    void OnConnected(object? sender, EventArgs e)
    {
        lock (this.reconnectGate)
        {
            if (this.pending != null)
            {
                this.keepTo = this.pending;
                this.pending = null;
            }
        }
    }


    // a connection that was up has ended: get back to its host, unless it was let go on purpose. Not while the app's own
    // Connect is under way (it may have started from this very connection's StatusChanged), nor once disposed.
    void OnDisconnected(object? sender, HubDisconnect disconnect)
    {
        // a resume refused for the sign-in comes back as the drop it followed: its message says what it was
        if (WorthReconnecting(disconnect.Reason) && !UniversalHubClientErrors.IsSignInRefusal(disconnect.Message))
            this.StartReconnecting(disconnect);
    }


    void StartReconnecting(HubDisconnect lost)
    {
        CancellationTokenSource? previous;
        lock (this.reconnectGate)
        {
            if (this.disposed || this.pending != null || this.keepTo is not { } keep)
                return;

            // the last loop has finished: this Disconnected is its own connection's
            previous = this.reconnecting;
            var cts = new CancellationTokenSource();
            this.reconnecting = cts;
            this.reconnectLoop = this.Reconnect(keep.Host, keep.Options, lost, cts);
        }
        // outside the gate: what a cancel runs inline may need HubProxy's own lock, which raises Connected under it
        previous?.Cancel();
    }


    // the app left, the host let this client go, or its sign-in ran out: connecting again would only be refused or unwanted
    static bool WorthReconnecting(HubDisconnectReason reason) => reason is
        HubDisconnectReason.ClientTimeout
        or HubDisconnectReason.ServerShutdown
        or HubDisconnectReason.ConnectionFailed
        or HubDisconnectReason.TooSlow;


    // the loop that was running, to wait for, and whether there was one. Not under the gate: a cancel runs continuations
    // inline, and those may need HubProxy's own lock, which raises Connected (and so takes this gate) under it.
    (Task Stopped, bool WasRunning) StopReconnecting()
    {
        CancellationTokenSource? cts;
        Task loop;
        lock (this.reconnectGate)
        {
            cts = this.reconnecting;
            this.reconnecting = null;
            loop = this.reconnectLoop;
        }
        cts?.Cancel();
        return (loop, cts != null);
    }


    async Task Reconnect(HubHostInfo host, HubConnectOptions? options, HubDisconnect lost, CancellationTokenSource cts)
    {
        // started under the gate: the rest runs outside it
        await Task.Yield();
        this.logger?.LogInformation("Lost {Host} ({Reason}) - connecting again", host.Name, lost);
        var delay = KeepConnectedDelays.First;
        var attempts = 0;
        var done = false;
        try
        {
            while (!done && !cts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(delay, cts.Token).ConfigureAwait(false);
                    attempts++;
                    await this.ConnectCore(host, options, cts.Token).ConfigureAwait(false);
                    this.logger?.LogInformation("Connected to {Host} again after {Attempts} tries", host.Name, attempts);
                    done = true;
                    // stopped just as it connected: the app's Disconnect or Connect lets the connection go (Connect
                    // checks again once this has ended, for a stop that came later still)
                    if (cts.IsCancellationRequested)
                        await this.inner.Disconnect().ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                    // the app disconnected or connected itself
                    done = true;
                }
                catch (Exception ex) when (ex is HubPairingException || UniversalHubClientErrors.IsSignInRefusal(ex.Message) || UniversalHubClientErrors.IsAppDisconnect(ex) || this.inner.Status != HubClientStatus.Disconnected)
                {
                    // pairing or signing in needs a person, or the client is connecting / connected some other way (a
                    // failed try leaves it Disconnected)
                    this.logger?.LogWarning(ex, "Stopped connecting to {Host} again", host.Name);
                    done = true;
                }
                catch (Exception ex)
                {
                    // a refusal too: a hub stopped for now, or full, takes the client once it is back
                    this.logger?.LogInformation("Could not connect to {Host} again (try {Attempt}): {Error}", host.Name, attempts, ex.Message);
                    delay = delay * 2 > KeepConnectedDelays.Max ? KeepConnectedDelays.Max : delay * 2;
                }
            }
        }
        finally
        {
            // not disposed: a stop may still cancel it, and without a timer it holds nothing
            lock (this.reconnectGate)
            {
                if (ReferenceEquals(this.reconnecting, cts))
                    this.reconnecting = null;
            }
            this.Pulse();
        }
    }

    public Task Rename(string? name, CancellationToken cancellationToken = default) => this.inner.Rename(name, cancellationToken);

    public bool CanMeasureLatency => this.inner.CanMeasureLatency;
    public TimeSpan? Latency => this.inner.Latency;
    public event EventHandler<TimeSpan>? LatencyChanged
    {
        add => this.inner.LatencyChanged += value;
        remove => this.inner.LatencyChanged -= value;
    }
    public Task<TimeSpan> MeasureLatency(CancellationToken cancellationToken = default) => this.inner.MeasureLatency(cancellationToken);
    public Task<int?> ReadSignalStrength(CancellationToken cancellationToken = default) => this.inner.ReadSignalStrength(cancellationToken);
}
