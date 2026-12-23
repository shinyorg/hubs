using System.Reactive.Linq;
using Shiny.BluetoothLE;
using System.Reactive.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Shiny.UniversalHubs.Protocol;
using Shiny.UniversalHubs;

namespace Shiny.UniversalHubs;

/// <summary>
/// What a <see cref="FrameLink"/> reports to
/// </summary>
internal interface IFrameReceiver
{
    void OnFrame(ReadOnlySpan<byte> frame);
    void OnLinkLost(HubDisconnect drop);
}


/// <summary>
/// The link under a <see cref="FrameClientTransport"/> - a GATT characteristic over BLE, or an in-memory radio in tests
/// </summary>
internal abstract class FrameLink
{
    /// <summary>
    /// Opens the link and starts feeding the host's frames to <see cref="IFrameReceiver.OnFrame"/> and a lost link to
    /// <see cref="IFrameReceiver.OnLinkLost"/>. Called to connect, and again for each resume after the link dropped.
    /// Returns the ATT MTU.
    /// </summary>
    public abstract Task<int> Open(IFrameReceiver transport, CancellationToken cancellationToken);

    /// <summary>
    /// Whether <see cref="Open"/> can be called again after the link dropped
    /// </summary>
    public abstract bool CanReopen { get; }

    public abstract Task Write(byte[] frame, CancellationToken cancellationToken);

    /// <summary>
    /// The link's received signal strength in dBm - null when it has none
    /// </summary>
    public virtual Task<int?> ReadSignalStrength(CancellationToken cancellationToken) => Task.FromResult<int?>(null);

    /// <summary>
    /// The connection is over. <paramref name="disconnect"/> is false when the link is already gone.
    /// Called once.
    /// </summary>
    public virtual Task Close(bool disconnect) => Task.CompletedTask;
}


/// <summary>
/// A hub connection over the frame protocol (<see cref="FrameCodec"/>) - handshake, calls, pushes, resume after a dropped
/// link, and lanes (files, media and streams) - on whatever <see cref="FrameLink"/> carries the frames
/// </summary>
internal sealed class FrameClientTransport : IHubConnectionTransport, IFrameReceiver
{
    static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(10);
    static readonly TimeSpan MaxResumeDelay = TimeSpan.FromSeconds(2);

    readonly HubProtocolOptions options;
    readonly FrameLink link;
    readonly IHubConnectionTransportEvents events;
    readonly ILogger? logger;
    readonly HubClientProtocol protocol;
    readonly CancellationTokenSource lifetime = new();
    HandshakeAck? ack;
    HubAccessToken? tokens;
    bool resumable;
    int closed;
    volatile bool resuming;


    public FrameClientTransport(HubProtocolOptions options, FrameLink link, IHubConnectionTransportEvents events, ILogger? logger)
    {
        this.options = options;
        this.link = link;
        this.events = events;
        this.logger = logger;

        this.protocol = new HubClientProtocol(options, link.Write, logger) { ClientCall = events.Call };
        this.protocol.Pushed += message =>
        {
            if (message.Kind == FrameKind.HostRenamed)
                events.HostRenamed(ProtocolSerializer.ReadRename(message.Payload).Name);
            else
                events.Pushed(message.Name ?? "", message.Payload);
        };
        this.protocol.LaneReceived += events.LaneReceived;
        this.protocol.DisconnectRequested += info =>
        {
            // hosts older than the reason code only ever sent a Disconnect to remove one client
            var disconnect = info.ToDisconnect(HubDisconnectReason.ServerDisconnect);
            logger?.LogInformation("Host ended the session: {Reason}", disconnect);
            _ = this.End(disconnect, true);
        };
    }


    bool IsClosed => Volatile.Read(ref this.closed) == 1;


    public void OnFrame(ReadOnlySpan<byte> frame) => this.protocol.OnFrame(frame);


    /// <summary>
    /// The link dropped. A connection the host holds gets back onto it; anything else ends.
    /// </summary>
    public void OnLinkLost(HubDisconnect drop)
    {
        // a drop while already resuming is that attempt failing - the resume loop retries
        if (this.IsClosed || this.resuming)
            return;

        if (this.ack is { Accepted: true, ResumeToken: not null, ResumeWindowSeconds: > 0 } && this.resumable && this.link.CanReopen)
            _ = this.Resume(drop);
        else
            _ = this.End(drop, false);
    }


    /// <summary>
    /// Ends the connection without a resume, the way a lost link the host can't hold does
    /// </summary>
    public Task Lose(HubDisconnect drop) => this.End(drop, false);


    // GATT isn't encrypted, or nobody can tell
    async Task<string?> GetToken(CancellationToken cancellationToken)
        => this.tokens == null ? null : await this.tokens.Get(false, cancellationToken).ConfigureAwait(false);


    public async Task<HandshakeAck> Handshake(HandshakeInfo info, CancellationToken cancellationToken)
    {
        this.protocol.Mtu = await this.link.Open(this, cancellationToken).ConfigureAwait(false);
        this.resumable = info.Resumable && this.link.CanReopen;
        this.tokens = info.Tokens;

        var ack = await this.protocol.Handshake(info with { Resumable = this.resumable, AccessToken = await this.GetToken(cancellationToken).ConfigureAwait(false) }, cancellationToken).ConfigureAwait(false);
        this.ack = ack;
        if (ack.Accepted)
            this.logger?.LogInformation("Handshake over frames (MTU {Mtu})", this.protocol.Mtu);

        return ack;
    }


    public Task<ReadOnlyMemory<byte>> Invoke(string method, byte[] arguments, CancellationToken cancellationToken)
        => this.protocol.Invoke(method, arguments, cancellationToken);

    public IAsyncEnumerable<ReadOnlyMemory<byte>> Stream(string method, byte[] arguments, CancellationToken cancellationToken)
        => this.protocol.Stream(method, arguments, cancellationToken);

    public Task Rename(string? name, CancellationToken cancellationToken)
        => this.protocol.Rename(name, cancellationToken);


    public HubLaneSettings? Lanes => this.ack is { Lanes: true } ? LaneFrame.Settings : null;


    public ValueTask SendLane(HubLaneMessage message) => this.IsClosed || this.resuming
        ? throw new HubDisconnectedException("The link to the host is down")
        : new(this.protocol.SendLane(message, this.lifetime.Token));


    public bool CanPing => this.ack is { Ping: true } && !this.resuming;

    public Task<TimeSpan?> Ping(CancellationToken cancellationToken) => this.CanPing
        ? this.protocol.Ping(cancellationToken)
        : throw new NotSupportedException("The host does not answer pings");

    public Task<int?> ReadSignalStrength(CancellationToken cancellationToken) => this.link.ReadSignalStrength(cancellationToken);


    public async Task Close(CancellationToken cancellationToken)
    {
        // say goodbye first, so the host doesn't take the link closing for a dropped one
        if (!this.IsClosed && !this.resuming && this.ack is { Accepted: true })
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(2));
                await this.protocol.SendDisconnect(new HubDisconnect(HubDisconnectReason.ClientDisconnect), cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                this.logger?.LogDebug(ex, "Could not tell the host we are leaving");
            }
        }
        await this.Shutdown(new HubDisconnect(HubDisconnectReason.ClientDisconnect), true).ConfigureAwait(false);
    }


    /// <summary>
    /// Re-opens the link and hands the host its resume token, until the host takes the connection back, refuses, or its
    /// resume window runs out
    /// </summary>
    async Task Resume(HubDisconnect drop)
    {
        var ack = this.ack!;
        this.resuming = true;
        this.events.Reconnecting(drop);
        this.protocol.FailAll(new HubDisconnectedException("The link to the host dropped - the call may not have completed", drop));

        var deadline = DateTimeOffset.UtcNow.AddSeconds(ack.ResumeWindowSeconds);
        var delay = TimeSpan.FromMilliseconds(250);
        string? refusal = null;

        try
        {
            while (refusal == null && !this.IsClosed && DateTimeOffset.UtcNow < deadline)
            {
                var remaining = deadline - DateTimeOffset.UtcNow;
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(this.lifetime.Token);
                attempt.CancelAfter(remaining < AttemptTimeout ? remaining : AttemptTimeout);
                try
                {
                    this.protocol.Mtu = await this.link.Open(this, attempt.Token).ConfigureAwait(false);
                    var reply = await this.protocol.Resume(new ResumeInfo(FrameCodec.ProtocolVersion, ack.ResumeToken!) { AccessToken = await this.GetToken(attempt.Token).ConfigureAwait(false) }, attempt.Token).ConfigureAwait(false);
                    if (!reply.Accepted)
                    {
                        refusal = reply.Reason ?? "The host could not resume the connection";
                    }
                    else if (!this.IsClosed)
                    {
                        var previousName = this.ack?.HostName;
                        this.ack = reply;
                        this.resuming = false;
                        if (reply.HostName != null && reply.HostName != previousName)
                            this.events.HostRenamed(reply.HostName);

                        this.events.Reconnected();
                        return;
                    }
                }
                catch (HubRemoteException ex)
                {
                    // a host older than resume doesn't know the frame
                    refusal = ex.Message;
                }
                catch (Exception ex) when (!this.lifetime.IsCancellationRequested)
                {
                    this.logger?.LogDebug(ex, "Resume attempt failed - retrying");
                    try
                    {
                        await Task.Delay(delay, this.lifetime.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    delay = delay * 2 > MaxResumeDelay ? MaxResumeDelay : delay * 2;
                }
                catch (Exception)
                {
                    // closed (Disconnect, Dispose) while resuming
                    return;
                }
            }
        }
        finally
        {
            this.resuming = false;
        }

        if (!this.IsClosed)
        {
            this.logger?.LogInformation("Could not resume: {Reason}", refusal ?? "the resume window ran out");
            await this.End(new HubDisconnect(HubResumeRefusal.ReasonFor(drop.Reason, refusal), refusal ?? drop.Message ?? "Could not get back to the host in time"), true).ConfigureAwait(false);
        }
    }


    /// <summary>
    /// The connection ended without the app asking - tell the client, then close the link
    /// </summary>
    async Task End(HubDisconnect disconnect, bool disconnectLink)
    {
        if (Interlocked.Exchange(ref this.closed, 1) == 1)
            return;

        this.lifetime.Cancel();
        this.protocol.FailAll(new HubDisconnectedException("The connection to the host was closed", disconnect));
        this.events.Closed(disconnect);
        await this.CloseLink(disconnectLink).ConfigureAwait(false);
    }


    async Task Shutdown(HubDisconnect disconnect, bool disconnectLink)
    {
        if (Interlocked.Exchange(ref this.closed, 1) == 1)
            return;

        this.lifetime.Cancel();
        this.protocol.FailAll(new HubDisconnectedException("The connection to the host was closed", disconnect));
        await this.CloseLink(disconnectLink).ConfigureAwait(false);
    }


    async Task CloseLink(bool disconnect)
    {
        try
        {
            await this.link.Close(disconnect).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.logger?.LogDebug(ex, "Link did not close cleanly");
        }
    }
}


/// <summary>
/// The frame link to a BLE peripheral: the hub's characteristic (write + notify)
/// </summary>
internal sealed class BleFrameLink(
    IPeripheral peripheral,
    string serviceUuid,
    string characteristicUuid,
    BleConnectionTracker connections,
    ILogger? logger
) : FrameLink
{
    readonly List<IDisposable> subscriptions = new();

    public override bool CanReopen => true;


    public override async Task<int> Open(IFrameReceiver transport, CancellationToken cancellationToken)
    {
        this.DropSubscriptions();
        // a disconnect of the device still on its way would cut this connection once it lands
        await connections.Settled(peripheral.Uuid).WaitAsync(cancellationToken).ConfigureAwait(false);
        await peripheral.ConnectAsync(new ConnectionConfig(false), cancellationToken).ConfigureAwait(false);
        var attMtu = await NegotiateMtu(peripheral, logger, cancellationToken).ConfigureAwait(false);

        // fail fast, and clearly, if the host does not serve this hub over BLE - a client that found the host through
        // another service (scanFor) learns here whether the hub's own service is there
        await this.FindHubCharacteristic(cancellationToken).ConfigureAwait(false);

        var subscribed = peripheral.WaitForCharacteristicSubscriptionAsync(serviceUuid, characteristicUuid, cancellationToken);
        this.AddSubscription(peripheral
            .NotifyCharacteristic(serviceUuid, characteristicUuid, false)
            .Subscribe(
                r =>
                {
                    if (r.Data is { Length: > 0 } data)
                        transport.OnFrame(data);
                },
                ex => logger?.LogWarning(ex, "Notification subscription failed")
            ));
        await subscribed.ConfigureAwait(false);

        // Apple negotiates the MTU on its own, a moment after connecting - read straight away it is still the 23 byte
        // minimum. By now discovery and the subscription have taken a few round trips, so the exchange is done.
        attMtu = Settled(attMtu, peripheral, logger);

        this.AddSubscription(peripheral
            .WhenStatusChanged()
            .Where(x => x == ConnectionState.Disconnected)
            .Subscribe(__ => transport.OnLinkLost(new HubDisconnect(HubDisconnectReason.ClientTimeout))));

        return attMtu;
    }


    async Task FindHubCharacteristic(CancellationToken cancellationToken)
    {
        try
        {
            await peripheral.GetCharacteristicAsync(serviceUuid, characteristicUuid, cancellationToken).ConfigureAwait(false);
            return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // iOS can hand back services it cached from an earlier connection - look again before giving up
            logger?.LogDebug(ex, "Hub characteristic {Characteristic} not found on {Peripheral} - discovering services again", characteristicUuid, peripheral.Uuid);
        }

        try
        {
            await peripheral.GetCharacteristicAsync(serviceUuid, characteristicUuid, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new HubException($"{peripheral.Name ?? peripheral.Uuid} does not serve this hub over Bluetooth LE - no characteristic {characteristicUuid} in service {serviceUuid}", ex);
        }
    }


    /// <summary>
    /// Asks for the largest ATT MTU (<see cref="FrameCodec.MaxAttMtu"/>) on a new BLE connection, so hub messages go in as
    /// few frames as possible. Android negotiates what is asked for; Apple platforms negotiate on their own and can't be
    /// asked, so the current MTU stands. Returns the ATT MTU - Shiny reports the payload size (ATT MTU minus the header).
    /// </summary>
    internal static async Task<int> NegotiateMtu(IPeripheral peripheral, ILogger? logger, CancellationToken cancellationToken)
    {
        var payload = peripheral.Mtu;
        try
        {
            payload = await peripheral.TryRequestMtuAsync(FrameCodec.MaxAttMtu, cancelToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger?.LogDebug(ex, "MTU request failed - continuing with the current MTU");
            payload = peripheral.Mtu;
        }

        var attMtu = payload + BleConstants.AttHeaderSize;
        logger?.LogInformation("ATT MTU {Mtu} (asked for {Requested}, {Payload} byte frames)", attMtu, FrameCodec.MaxAttMtu, FrameCodec.GetFrameSize(attMtu));
        return attMtu;
    }


    /// <summary>
    /// The ATT MTU once the link is set up: what the platform reports now, when it settled on more than was read at
    /// connect (Apple platforms negotiate on their own, after the connection is up)
    /// </summary>
    internal static int Settled(int attMtu, IPeripheral peripheral, ILogger? logger)
    {
        var now = peripheral.Mtu + BleConstants.AttHeaderSize;
        if (now <= attMtu)
            return attMtu;

        logger?.LogInformation("ATT MTU settled at {Mtu} ({Payload} byte frames)", now, FrameCodec.GetFrameSize(now));
        return now;
    }


    public override Task Write(byte[] frame, CancellationToken cancellationToken)
        => peripheral.WriteCharacteristicAsync(serviceUuid, characteristicUuid, frame, true, cancellationToken, 10000);


    // a radio read - only when the app asks for it
    public override async Task<int?> ReadSignalStrength(CancellationToken cancellationToken)
        => await peripheral.ReadRssi().Take(1).ToTask(cancellationToken).ConfigureAwait(false);



    public override async Task Close(bool disconnect)
    {
        this.DropSubscriptions();

        // several hub clients can share the connection - only the last one out disconnects
        if (!disconnect)
        {
            connections.Release(peripheral.Uuid);
            return;
        }

        connections.Release(peripheral.Uuid, async () =>
        {
            try
            {
                await peripheral.DisconnectAsync(timeout: TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger?.LogDebug(ex, "Disconnect did not complete cleanly");
                peripheral.CancelConnection();
            }
        });
        await connections.Settled(peripheral.Uuid).ConfigureAwait(false);
    }


    void AddSubscription(IDisposable subscription)
    {
        lock (this.subscriptions)
            this.subscriptions.Add(subscription);
    }


    void DropSubscriptions()
    {
        List<IDisposable> old;
        lock (this.subscriptions)
        {
            old = this.subscriptions.ToList();
            this.subscriptions.Clear();
        }
        foreach (var sub in old)
            sub.Dispose();
    }
}


/// <summary>
/// A frame link made of callbacks - an in-memory radio in tests
/// </summary>
internal sealed class DelegateFrameLink(
    Func<byte[], CancellationToken, Task> write,
    int mtu,
    Func<CancellationToken, Task<int>>? relink
) : FrameLink
{
    bool opened;

    public override bool CanReopen => relink != null;

    public override Task<int> Open(IFrameReceiver transport, CancellationToken cancellationToken)
    {
        if (!this.opened)
        {
            this.opened = true;
            return Task.FromResult(mtu);
        }
        return relink != null ? relink(cancellationToken) : throw new InvalidOperationException("This link can't be reopened");
    }

    public override Task Write(byte[] frame, CancellationToken cancellationToken) => write(frame, cancellationToken);
}
