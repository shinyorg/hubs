using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Shiny.BluetoothLE;

namespace Shiny.UniversalHubs;

public static class BleClientExtensions
{
    /// <summary>
    /// Reaches the hub over Bluetooth LE: scans for hosts advertising <paramref name="serviceUuid"/> and connects to the
    /// hub's characteristic in it. On Android, iOS and Mac Catalyst it adds the BLE stack (AddBluetoothLE); on plain .NET,
    /// register an IBleManager yourself.
    /// </summary>
    /// <param name="serviceUuid">The GATT service the host gave the hub's UseBluetoothLE</param>
    /// <param name="characteristicUuid">The hub's characteristic, as the host set it</param>
    /// <param name="scanFor">
    /// The service to scan for when the hub's own isn't advertised (the host set advertise: false) - another service the
    /// host advertises. Null scans for <paramref name="serviceUuid"/>.
    /// </param>
    public static UniversalHubClientOptions UseBluetoothLE(this UniversalHubClientOptions options, string serviceUuid, string characteristicUuid, string? scanFor = null)
        => options.UseBluetoothLE(serviceUuid, characteristicUuid, _ => { }, scanFor);


    /// <summary>
    /// Adds the Bluetooth LE transport, with its client settings (<see cref="BleClientOptions"/>)
    /// </summary>
    public static UniversalHubClientOptions UseBluetoothLE(this UniversalHubClientOptions options, string serviceUuid, string characteristicUuid, Action<BleClientOptions> configure, string? scanFor = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(configure);
        var clientOptions = new BleClientOptions();
        configure(clientOptions);
        var service = BleUuid.Normalize(serviceUuid, nameof(serviceUuid));
        var characteristic = BleUuid.Normalize(characteristicUuid, nameof(characteristicUuid));
        var scan = scanFor == null ? service : BleUuid.Normalize(scanFor, nameof(scanFor));

        return options.UseTransport(
            sp => new BleClientTransport(
                service,
                characteristic,
                scan,
                sp.GetService<IBleManager>(),
                sp.GetRequiredService<BleConnectionTracker>(),
                sp.GetService<LocalHubAdvertisement>(),
                clientOptions
            ),
            AddBluetoothLE
        );
    }


    /// <summary>
    /// Hosts and connects over Bluetooth LE
    /// </summary>
    /// <param name="serviceUuid">The GATT service - made from the name unless given. An advertisement has room for one 128-bit one.</param>
    /// <param name="characteristicUuid">The hub's characteristic - made from the name unless given</param>
    public static T UseBluetoothLE<T>(this T builder, string? serviceUuid = null, string? characteristicUuid = null) where T : class, ITwoWayTransportBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        var service = serviceUuid ?? BleUuid.FromName(builder.Name);
        var characteristic = characteristicUuid ?? BleUuid.FromName(builder.Name + "/hub");
        builder.AddTransport(hub => hub.UseBluetoothLE(service, characteristic), client => client.UseBluetoothLE(service, characteristic));
        return builder;
    }


    static void AddBluetoothLE(IServiceCollection services)
    {
#if IOS || MACCATALYST
        // the platform BLE central stack - a no-op when the app already added it. Hubs are a foreground thing, so iOS isn't
        // asked to alert the user about connections and notifications while the app is in the background (Shiny's
        // defaults). Call AddBluetoothLE(config) before this to use your own AppleBleConfiguration.
        services.AddBluetoothLE(new AppleBleConfiguration
        {
            NotifyOnConnection = false,
            NotifyOnDisconnection = false,
            NotifyOnNotification = false
        });
#elif ANDROID
        // the platform BLE central stack - a no-op when the app already added it
        services.AddBluetoothLE();
#endif
        services.TryAddSingleton<BleConnectionTracker>();
        services.TryAddSingleton<LocalHubAdvertisement>();
    }
}


/// <summary>
/// A host seen over Bluetooth LE
/// </summary>
/// <param name="Peripheral">The host's peripheral</param>
/// <param name="Name">Its advertised local name, else the peripheral's name</param>
/// <param name="Rssi">Signal strength when it was last seen</param>
public sealed record BleHubEndpoint(IPeripheral Peripheral, string? Name, int Rssi) : HubEndpoint
{
    public string Id => this.Peripheral.Uuid;

    public override int? SignalStrength => this.Rssi;
}


/// <summary>
/// A hub client's BLE side: scans for the hub's service, and connects to its characteristic over GATT. Added with
/// <c>o.UseBluetoothLE(...)</c>.
/// </summary>
public sealed class BleClientTransport : IHubClientTransport
{
    readonly string serviceUuid;
    readonly string characteristicUuid;
    readonly string scanUuid;
    readonly IBleManager? ble;
    readonly BleConnectionTracker connections;
    readonly LocalHubAdvertisement? localAdvertisement;
    readonly BleClientOptions options;


    internal BleClientTransport(
        string serviceUuid,
        string characteristicUuid,
        string scanUuid,
        IBleManager? ble,
        BleConnectionTracker connections,
        LocalHubAdvertisement? localAdvertisement,
        BleClientOptions? options = null
    )
    {
        this.options = options ?? new();
        this.serviceUuid = serviceUuid;
        this.characteristicUuid = characteristicUuid;
        this.scanUuid = scanUuid;
        this.ble = ble;
        this.connections = connections;
        this.localAdvertisement = localAdvertisement;
    }


    public string DisplayName => "Bluetooth LE";
    public bool IsSupported => true;

    IBleManager Ble => ble ?? throw new InvalidOperationException("IBleManager is not registered - call AddBluetoothLE()");


    public IObservable<HubHostSighting> Discover(HubClientContext client) => Observable
        .FromAsync(() => this.Ble.RequestAccessAsync())
        .SelectMany(access => access == AccessState.Available
            ? this.SharedScan()
            : Observable.Throw<ScanResult>(new HubException($"Bluetooth is not available ({access})"))
        )
        // a scan on the device that is hosting can report the device's own advertisement - checked per result, since
        // this app's host can start or stop advertising mid-scan
        .Where(x => localAdvertisement?.IsLocal(this.scanUuid, x.AdvertisementData?.LocalName) != true)
        .Select(x =>
        {
            var found = new BleHubEndpoint(x.Peripheral, x.AdvertisementData?.LocalName ?? x.Peripheral.Name, x.Rssi);
            return new HubHostSighting(found.Name ?? found.Id, null, found);
        });


    // Shiny runs one scan at a time and throws on a second. Discoveries running at once - DiscoverAll twice, or two hub
    // clients on the same service (a chat and a game) - share one scan per manager and service, which starts with the
    // first and stops with the last.
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IBleManager, System.Collections.Concurrent.ConcurrentDictionary<string, SharedBleScan>> scans = new();

    IObservable<ScanResult> SharedScan()
    {
        var ble = this.Ble;
        return scans
            .GetValue(ble, _ => new())
            .GetOrAdd(this.scanUuid, uuid => new SharedBleScan(ble, uuid))
            .Observe();
    }

    // a connect stops the scan - the next discovery starts a new one rather than waiting on the stopped one
    static void ForgetScans(IBleManager ble)
    {
        if (scans.TryGetValue(ble, out var byService))
        {
            foreach (var scan in byService.Values)
                scan.Abandon();
        }
    }


    public async Task Connect(HubClientContext client, HubHostInfo host, CancellationToken cancellationToken)
    {
        var found = host.Endpoint<BleHubEndpoint>() ?? throw new HubException($"{host.Name} was not seen over Bluetooth LE");
        var ble = this.Ble;
        if (ble.IsScanning)
            ble.StopScan();
        ForgetScans(ble);

        // A scan started since this host was discovered drops it from the manager's cache (Shiny does that on Apple), and
        // the connection's events then go to the manager's new instance - connecting the old one waits forever. Connect
        // the manager's current instance for the same device.
        var peripheral = found.Peripheral;
        if (ble.GetKnownPeripheral(peripheral.Uuid) is { } current && !ReferenceEquals(current, peripheral))
        {
            client.Logger?.LogDebug("Using the current instance of {Peripheral} - the discovered one went stale", peripheral.Uuid);
            peripheral = current;
        }

        // the L2CAP link when the host offers it and this device can open one - GATT frames otherwise
        var onLink = this.options.L2CapLink && peripheral.IsL2CapAvailable()
            ? await this.TryOpenLink(peripheral, client, cancellationToken).ConfigureAwait(false)
            : null;

        // paired devices talk over a peer link whatever is under it
        var secureOnGatt = onLink == null && client.ConnectOptions.Pairing != null;
        if (secureOnGatt)
            onLink = await this.OpenPipe(peripheral, client, cancellationToken).ConfigureAwait(false);

        if (onLink != null)
        {
            try
            {
                await client.Connect(
                    events => new PeerHubTransport(
                        this.DisplayName,
                        onLink,
                        events,
                        client.HubName,
                        client.Logger,
                        // a resume comes back on the link - the host holds the connection as a link session
                        !client.ConnectOptions.AutomaticReconnect
                            ? null
                            : ct => secureOnGatt ? this.OpenPipe(peripheral, client, ct) : this.ReopenLink(peripheral, client, ct),
                        ct => ReadRssi(peripheral, ct)
                    ),
                    cancellationToken
                ).ConfigureAwait(false);
            }
            catch
            {
                onLink.Dispose();
                throw;
            }
            return;
        }

        await client.Connect(events =>
        {
            this.connections.Acquire(peripheral.Uuid);
            var link = new BleFrameLink(peripheral, this.serviceUuid, this.characteristicUuid, this.connections, client.Logger);
            return new FrameClientTransport(client.Client.Services.Options, link, events, client.Logger);
        }, cancellationToken).ConfigureAwait(false);
    }


    // This hub client's last pipe to each host. The host knows a link by the central alone, so a pipe opened while the last
    // one is still closing - a client that leaves and comes straight back - writes to the old link there (the new pairing
    // goes unanswered), and the old one's unsubscribe then ends the new link. GATT keeps one central's operations in order:
    // once the last pipe has unsubscribed, the host has let its link go before this pipe's first write.
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task> lastPipes = new(StringComparer.OrdinalIgnoreCase);

    internal static readonly TimeSpan PipeCloseWait = TimeSpan.FromSeconds(10);


    async Task<IPeerConnection> OpenPipe(IPeripheral peripheral, HubClientContext client, CancellationToken cancellationToken)
    {
        if (this.lastPipes.TryGetValue(peripheral.Uuid, out var last) && !last.IsCompleted)
        {
            client.Logger?.LogDebug("Waiting for the last link to {Peripheral} to close", peripheral.Uuid);
            try
            {
                await last.WaitAsync(PipeCloseWait, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                client.Logger?.LogDebug("The last link to {Peripheral} did not close in time", peripheral.Uuid);
            }
        }

        this.connections.Acquire(peripheral.Uuid);
        var link = new BleFrameLink(peripheral, this.serviceUuid, this.characteristicUuid, this.connections, client.Logger);
        var pipe = await FramePipe.Open(link, peripheral.Name ?? peripheral.Uuid, client.Client.Services.Options, client.Logger, cancellationToken).ConfigureAwait(false);
        this.lastPipes[peripheral.Uuid] = pipe.Finished;
        return pipe;
    }


    static async Task<int?> ReadRssi(IPeripheral peripheral, CancellationToken cancellationToken)
        => await peripheral.ReadRssi().Take(1).ToTask(cancellationToken).ConfigureAwait(false);


    // ---- the L2CAP link ----

    internal static readonly TimeSpan LinkOpenTimeout = TimeSpan.FromSeconds(15);


    async Task<IPeerConnection?> TryOpenLink(IPeripheral peripheral, HubClientContext client, CancellationToken cancellationToken)
    {
        try
        {
            return await this.OpenLink(peripheral, client, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            client.Logger?.LogWarning(ex, "The L2CAP link to {Peripheral} didn't open - using GATT frames", peripheral.Name ?? peripheral.Uuid);
            return null;
        }
    }


    async Task<IPeerConnection> ReopenLink(IPeripheral peripheral, HubClientContext client, CancellationToken cancellationToken)
        => await this.OpenLink(peripheral, client, cancellationToken).ConfigureAwait(false)
            ?? throw new HubException("The host no longer serves the L2CAP link");


    /// <summary>
    /// A channel of the device's L2CAP link - opening the link if no other hub client on the device has. Null when the host
    /// doesn't serve one (older, or with it off).
    /// </summary>
    async Task<IPeerConnection?> OpenLink(IPeripheral peripheral, HubClientContext client, CancellationToken cancellationToken)
    {
        // a reference to the connection for each channel, given back when the channel ends
        this.connections.Acquire(peripheral.Uuid);
        IPeerConnection? connection = null;
        try
        {
            await this.connections.Settled(peripheral.Uuid).WaitAsync(cancellationToken).ConfigureAwait(false);
            await peripheral.ConnectAsync(new ConnectionConfig(false), cancellationToken).ConfigureAwait(false);
            var info = await ReadLinkInfo(peripheral, this.serviceUuid, client.Logger, cancellationToken).ConfigureAwait(false);
            if (info is not { } where)
                return null;

            var maxFrame = BleLinkProtocol.MaxFrameSize(client.Client.Services.Options);
            var link = await this.connections
                .Link(peripheral.Uuid, () => OpenL2CapLink(peripheral, where.Psm, where.Secure, maxFrame, client.Logger))
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);

            var channel = link.Open();
            channel.Ended += () => this.LinkChannelEnded(peripheral, link, client.Logger);
            connection = new WebSocketPeerConnection(peripheral.Name ?? peripheral.Uuid, channel, client.Logger, maxMessageSize: maxFrame, isEncrypted: where.Secure, metrics: client.Metrics);
            client.Logger?.LogInformation("On the L2CAP link to {Peripheral} (PSM {Psm})", peripheral.Name ?? peripheral.Uuid, where.Psm);
            return connection;
        }
        finally
        {
            if (connection == null)
                this.connections.Release(peripheral.Uuid);
        }
    }


    static async Task<BleLink> OpenL2CapLink(IPeripheral peripheral, ushort psm, bool secure, int maxFrame, ILogger? logger)
    {
        // shared by every hub client on the device - one caller giving up mustn't cancel it for the others
        using var timeout = new CancellationTokenSource(LinkOpenTimeout);
        var l2cap = await peripheral.OpenL2CapChannelAsync(psm, secure, timeout.Token).ConfigureAwait(false);
        var link = new BleLink(peripheral.Uuid, l2cap, maxFrame, logger);

        // the radio link going takes the L2CAP link with it, whatever the channel itself reports
        var dropped = peripheral
            .WhenStatusChanged()
            .Where(x => x == ConnectionState.Disconnected)
            .Take(1)
            .Subscribe(_ => link.Dispose());
        _ = link.Closed.ContinueWith(_ => dropped.Dispose(), TaskScheduler.Default);
        return link;
    }


    static async Task<(ushort Psm, bool Secure)?> ReadLinkInfo(IPeripheral peripheral, string serviceUuid, ILogger? logger, CancellationToken cancellationToken)
    {
        try
        {
            var result = await peripheral
                .ReadCharacteristic(serviceUuid, BleLinkProtocol.CharacteristicUuid)
                .Take(1)
                .ToTask(cancellationToken)
                .ConfigureAwait(false);

            return result.Data is { } data ? BleLinkProtocol.DecodeInfo(data) : null;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // a host from before the link, or with it off
            logger?.LogDebug(ex, "{Peripheral} has no L2CAP link record", peripheral.Name ?? peripheral.Uuid);
            return null;
        }
    }


    // the last hub client on the device to leave on purpose disconnects; a link that dropped leaves the connection to the
    // resume that follows
    void LinkChannelEnded(IPeripheral peripheral, BleLink link, ILogger? logger)
    {
        if (link.IsClosed)
        {
            this.connections.Release(peripheral.Uuid);
            return;
        }

        this.connections.Release(peripheral.Uuid, async () =>
        {
            try
            {
                await peripheral.DisconnectAsync(timeout: TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger?.LogDebug(ex, "{Peripheral} did not disconnect cleanly", peripheral.Name ?? peripheral.Uuid);
            }
        });
    }
}


/// <summary>
/// Bluetooth LE client settings, given to <c>UseBluetoothLE(service, characteristic, o => ...)</c>
/// </summary>
public sealed class BleClientOptions
{
    /// <summary>
    /// Use the host's L2CAP link when it serves one (the default): every hub client on a device shares one L2CAP channel -
    /// calls, pushes, files and media at L2CAP speed - instead of GATT frames. Off, or with a host that doesn't serve it,
    /// or a device that can't open L2CAP channels, GATT frames are used.
    /// </summary>
    public bool L2CapLink { get; set; } = true;
}


/// <summary>
/// Several hub clients can share one BLE connection to a host - only the last one out disconnects
/// </summary>
internal sealed class BleConnectionTracker
{
    readonly Dictionary<string, int> counts = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, Task<BleLink>> links = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, Task> disconnecting = new(StringComparer.OrdinalIgnoreCase);


    /// <summary>
    /// The device's L2CAP link, shared by every hub client on it - <paramref name="open"/> runs when there's none open
    /// (or opening). It goes when it closes, or when the last hub client on the device leaves.
    /// </summary>
    public Task<BleLink> Link(string peripheralId, Func<Task<BleLink>> open)
    {
        lock (this.counts)
        {
            if (this.links.TryGetValue(peripheralId, out var current) && IsUsable(current))
                return current;

            var opening = open();
            this.links[peripheralId] = opening;
            _ = opening.ContinueWith(
                t =>
                {
                    if (t.IsCompletedSuccessfully)
                        _ = t.Result.Closed.ContinueWith(_ => this.ForgetLink(peripheralId, opening), TaskScheduler.Default);
                    else
                        this.ForgetLink(peripheralId, opening);
                },
                TaskScheduler.Default
            );
            return opening;
        }
    }


    static bool IsUsable(Task<BleLink> link) => !link.IsFaulted && !link.IsCanceled && !(link.IsCompletedSuccessfully && link.Result.IsClosed);


    void ForgetLink(string peripheralId, Task<BleLink> link)
    {
        lock (this.counts)
        {
            if (this.links.TryGetValue(peripheralId, out var current) && ReferenceEquals(current, link))
                this.links.Remove(peripheralId);
        }
    }


    public void Acquire(string peripheralId)
    {
        lock (this.counts)
            this.counts[peripheralId] = this.counts.TryGetValue(peripheralId, out var c) ? c + 1 : 1;
    }

    /// <summary>
    /// Gives back a use, and when it was the last, lets the connection go with <paramref name="disconnect"/>. A connect to the
    /// device waits for that (<see cref="Settled"/>): one started at once - a client that leaves and comes straight back -
    /// would otherwise come up while the disconnect is still on its way, and be cut by it.
    /// </summary>
    public void Release(string peripheralId, Func<Task> disconnect)
    {
        lock (this.counts)
        {
            if (!this.Release(peripheralId))
                return;

            var running = Task.Run(disconnect);
            this.disconnecting[peripheralId] = running;
            _ = running.ContinueWith(
                _ =>
                {
                    lock (this.counts)
                    {
                        if (this.disconnecting.TryGetValue(peripheralId, out var current) && ReferenceEquals(current, running))
                            this.disconnecting.Remove(peripheralId);
                    }
                },
                TaskScheduler.Default
            );
        }
    }


    /// <summary>
    /// Done when no disconnect of the device is on its way
    /// </summary>
    public Task Settled(string peripheralId)
    {
        lock (this.counts)
            return this.disconnecting.TryGetValue(peripheralId, out var running) ? running : Task.CompletedTask;
    }


    /// <summary>
    /// Returns true when nobody else is using the connection
    /// </summary>
    public bool Release(string peripheralId)
    {
        lock (this.counts)
        {
            if (!this.counts.TryGetValue(peripheralId, out var c) || c <= 1)
            {
                this.counts.Remove(peripheralId);

                // the last hub client on the device is leaving - its L2CAP link goes with it
                if (this.links.Remove(peripheralId, out var link) && link.IsCompletedSuccessfully)
                    link.Result.Dispose();

                return true;
            }
            this.counts[peripheralId] = c - 1;
            return false;
        }
    }
}


/// <summary>
/// One Shiny scan shared by every discovery running at once. Unlike Publish().RefCount() it keeps no terminal state: a
/// scan that errors or completes ends for the discoveries on it, and the next discovery starts a new one - a shared Rx
/// subject that saw one error would hand every later discovery nothing, for good.
/// </summary>
sealed class SharedBleScan(IBleManager ble, string serviceUuid)
{
    readonly object gate = new();
    readonly List<IObserver<ScanResult>> observers = new();
    IDisposable? scan;


    public IObservable<ScanResult> Observe() => Observable.Create<ScanResult>(observer =>
    {
        lock (this.gate)
        {
            this.observers.Add(observer);
            if (this.scan == null)
            {
                try
                {
                    this.scan = ble.Scan(new ScanConfig(serviceUuid)).Subscribe(this.OnNext, this.OnError, this.OnCompleted);
                }
                catch
                {
                    this.observers.Remove(observer);
                    throw;
                }
            }
        }

        return () =>
        {
            IDisposable? stop = null;
            lock (this.gate)
            {
                this.observers.Remove(observer);
                if (this.observers.Count == 0)
                {
                    stop = this.scan;
                    this.scan = null;
                }
            }
            stop?.Dispose();
        };
    });


    /// <summary>The manager's scan was stopped from outside (a connect) - its discoveries end, the next starts afresh</summary>
    public void Abandon() => this.End(o => o.OnCompleted());


    void OnNext(ScanResult result)
    {
        IObserver<ScanResult>[] current;
        lock (this.gate)
            current = this.observers.ToArray();

        foreach (var observer in current)
            observer.OnNext(result);
    }

    void OnError(Exception error) => this.End(o => o.OnError(error));
    void OnCompleted() => this.End(o => o.OnCompleted());


    void End(Action<IObserver<ScanResult>> how)
    {
        IObserver<ScanResult>[] ended;
        IDisposable? stop;
        lock (this.gate)
        {
            ended = this.observers.ToArray();
            this.observers.Clear();
            stop = this.scan;
            this.scan = null;
        }
        stop?.Dispose();
        foreach (var observer in ended)
            how(observer);
    }
}
