using System.ComponentModel;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Shiny.UniversalHubs.Protocol;

namespace Shiny.UniversalHubs;

/// <summary>
/// Base class for the generated hub proxies - owns the connection over whichever transport carries it: handshake, call
/// timeouts, push dispatch, files and media
/// </summary>
public abstract class HubProxy : IHubConnection, IDisposable
{
    readonly HubClientServices services;
    readonly ILogger? logger;
    readonly SemaphoreSlim connectLock = new(1, 1);
    readonly SemaphoreSlim mediaLock = new(1, 1);
    // guards the connection / status pair, so a teardown and a handshake reply can't interleave
    readonly object stateGate = new();
    Connection? connection;
    // the last connection's push pump - the next one starts after it, so pushes never run concurrently or out of order
    Task pushPump = Task.CompletedTask;


    protected HubProxy(HubClientServices services, string hubName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hubName);
        this.services = services;
        this.HubName = hubName;
        this.logger = services.LoggerFactory?.CreateLogger(this.GetType().FullName!);
    }


    /// <summary>
    /// The hub's name - how this client asks for it on every transport
    /// </summary>
    public string HubName { get; }
    internal HubClientServices Services => this.services;
    internal ILogger? Logger => this.logger;
    public HubClientStatus Status { get; private set; } = HubClientStatus.Disconnected;
    public string? HostName => this.connection?.HostName;
    public string? ClientName => this.connection?.ClientName;

    public bool CanTransferFiles =>
        this.Status == HubClientStatus.Connected && this.connection?.External?.CanTransferFiles == true;

    public bool CanOpenMediaChannel =>
        this.Status == HubClientStatus.Connected && this.connection?.External?.CanOpenMediaChannel == true;

    /// <summary>
    /// The link carrying this connection, null while disconnected
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public IHubConnectionTransport? ConnectionTransport => this.connection?.External;

    public event EventHandler<HubStatusChangedEventArgs>? StatusChanged;
    public event EventHandler? Connected;
    public event EventHandler<HubDisconnect>? Disconnected;
    public event EventHandler<string?>? HostRenamed;
    public event EventHandler<TimeSpan>? LatencyChanged;

    public bool CanMeasureLatency =>
        this.Status == HubClientStatus.Connected && this.connection?.External?.CanPing == true;

    public TimeSpan? Latency => this.connection?.Latency;

    /// <summary>
    /// Measures latency on this interval while connected - null (the default) only on request. Set by the registration.
    /// </summary>
    internal TimeSpan? LatencyInterval { get; set; }


    /// <summary>
    /// The host's clock - measured while connected, once somebody asked for it
    /// </summary>
    internal HubClock Clock
    {
        get
        {
            lock (this.stateGate)
            {
                if (this.clock == null)
                {
                    this.clock = new HubClock();
                    if (this.connection is { } conn && this.Status == HubClientStatus.Connected)
                        this.StartClock(conn);
                }
                return this.clock;
            }
        }
    }
    HubClock? clock;


    // under the state gate
    void StartClock(Connection conn)
    {
        if (this.clock == null)
            return;

        this.clock.Reset();
        if (conn.External?.CanPing == true)
            _ = this.MeasureClock(conn);
    }


    async Task MeasureClock(Connection conn)
    {
        try
        {
            // quickly to a good guess, then often enough to follow two clocks drifting apart
            for (var measured = 0; ; measured++)
            {
                if (this.Status == HubClientStatus.Connected && conn.External?.CanPing == true)
                    await this.TryMeasureLatency().ConfigureAwait(false);
                await Task.Delay(measured < 5 ? 100 : 1000, conn.Lifetime.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // the connection is over
        }
    }


    /// <summary>
    /// Connects over a transport's link. <paramref name="createTransport"/> receives the callbacks for pushes and
    /// closes, and returns the transport for this one connection.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public Task ConnectExternal(
        Func<IHubConnectionTransportEvents, IHubConnectionTransport> createTransport,
        HubHandshakeOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(createTransport);
        return this.ConnectTransportCore(createTransport, options, cancellationToken);
    }


    async Task ConnectTransportCore(
        Func<IHubConnectionTransportEvents, IHubConnectionTransport> createTransport,
        HubHandshakeOptions? options,
        CancellationToken cancellationToken
    )
    {
        await this.connectLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // outside the try below - a connect refused for being already connected must not tear down the live connection
            this.AssertDisconnected();
            var conn = this.Begin();
            try
            {
                conn.Offered = options?.Serializers ?? this.services.Serializers;
                if (conn.Offered.Count == 1)
                    conn.UseFormat(conn.Offered[0]);
                conn.Tokens = options?.Tokens;
                conn.External = createTransport(new ExternalEvents(this, conn));

                if (options?.Pairing != null && !conn.External.CanPair)
                    throw new HubException("This transport can't make a secure link with a paired device");

                // the transport says whether it can resume - it knows whether it can reopen its link
                var ack = await conn.External.Handshake(CreateHandshake(conn.Offered, options, options?.AutomaticReconnect ?? true), cancellationToken).ConfigureAwait(false);
                this.Accept(conn, ack, options);
            }
            catch (Exception ex)
            {
                // only the connection this call began - it may already be gone (closed or disconnected mid-handshake), and
                // then its teardown finishes before this call returns, so the client is Disconnected when it throws
                await this.Teardown(new HubDisconnect(HubDisconnectReason.ConnectionFailed, ex.Message), true, conn).ConfigureAwait(false);
                await conn.TornDown.Task.ConfigureAwait(false);

                // the app disconnected while this was connecting - say so, rather than as a failure worth retrying elsewhere
                if (conn.CloseReason is { Reason: HubDisconnectReason.ClientDisconnect } && ex is not HubDisconnectedException)
                    throw new HubDisconnectedException("The client disconnected while connecting", conn.CloseReason);

                throw;
            }
        }
        finally
        {
            this.connectLock.Release();
        }
    }


    async Task CloseMedia(Connection conn)
    {
        if (conn.TakeMedia() is not { } media)
            return;

        try
        {
            await media.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.logger?.LogDebug(ex, "Media channel did not close cleanly");
        }
    }


    // the transport tells its host it is leaving when it closes
    public async Task Disconnect()
    {
        await this.Teardown(new HubDisconnect(HubDisconnectReason.ClientDisconnect), true).ConfigureAwait(false);

        // the host or the link may have been faster: once this returns the client can connect again
        if (Volatile.Read(ref this.ending) is { } other)
            await other.TornDown.Task.ConfigureAwait(false);
    }

    // the connection being torn down, or the last one that was
    Connection? ending;


    public async Task Rename(string? name, CancellationToken cancellationToken = default)
    {
        this.AssertConnected();
        var conn = this.connection ?? throw new HubDisconnectedException("Not connected to a host");
        var external = conn.External ?? throw new HubDisconnectedException("Not connected to a host");
        {
            using var timeout = new CancellationTokenSource(this.services.Options.RequestTimeout);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, conn.Lifetime.Token, timeout.Token);
            try
            {
                await external.Rename(name, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw await this.CallEnded(conn, timeout).ConfigureAwait(false);
            }
        }
        conn.ClientName = name;
    }


    public async Task<HubFileTransferResult> UploadFile(string localFilePath, string? remoteFileName = null, IProgress<HubTransferProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var external = this.AssertFiles();
        await using var file = File.OpenRead(localFilePath);
        return await external.Upload(file, file.Length, remoteFileName ?? Path.GetFileName(localFilePath), progress, cancellationToken).ConfigureAwait(false);
    }


    public Task<HubFileTransferResult> UploadStream(Stream source, long length, string remoteFileName, IProgress<HubTransferProgress>? progress = null, CancellationToken cancellationToken = default)
        => this.AssertFiles().Upload(source, length, remoteFileName, progress, cancellationToken);


    public async Task<HubFileTransferResult> DownloadFile(string remoteFileName, string localFilePath, IProgress<HubTransferProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var external = this.AssertFiles();
        var temp = localFilePath + ".part";
        try
        {
            HubFileTransferResult result;
            await using (var file = File.Create(temp))
                result = await external.Download(remoteFileName, file, progress, cancellationToken).ConfigureAwait(false);

            File.Move(temp, localFilePath, true);
            return result;
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }


    public async Task<IHubMediaChannel> OpenMediaChannel(CancellationToken cancellationToken = default)
    {
        this.AssertConnected();
        var conn = this.connection ?? throw new HubDisconnectedException("Not connected to a host");

        await this.mediaLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (conn.Media is { IsOpen: true } open)
                return open;

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, conn.Lifetime.Token);
            IHubMediaChannel media;
            try
            {
                var external = conn.External ?? throw new HubDisconnectedException("Not connected to a host");
                if (!external.CanOpenMediaChannel)
                    throw new NotSupportedException("The host does not serve media channels");

                media = await external.OpenMediaChannel(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new HubDisconnectedException("The connection to the host was closed", conn.CloseReason);
            }

            conn.Media = media;
            // Teardown cancels the lifetime and then closes conn.Media - one of us sees the other
            if (conn.Lifetime.IsCancellationRequested)
            {
                await media.DisposeAsync().ConfigureAwait(false);
                throw new HubDisconnectedException("The connection to the host was closed", conn.CloseReason);
            }
            this.logger?.LogInformation("Media channel open (max packet {Size} bytes)", media.MaxPacketSize);
            return media;
        }
        finally
        {
            this.mediaLock.Release();
        }
    }


    public async Task<TimeSpan> MeasureLatency(CancellationToken cancellationToken = default)
    {
        this.AssertConnected();
        var conn = this.connection ?? throw new HubDisconnectedException("Not connected to a host");
        var external = conn.External ?? throw new HubDisconnectedException("Not connected to a host");
        if (!external.CanPing)
            throw new NotSupportedException("The host or its transport doesn't answer pings");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, conn.Lifetime.Token);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var sent = DeviceClock.Elapsed;
        try
        {
            if (await external.Ping(cts.Token).ConfigureAwait(false) is { } host && ReferenceEquals(this.connection, conn))
                this.clock?.Measured(sent, host);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HubDisconnectedException("The connection to the host was closed", conn.CloseReason);
        }
        var latency = System.Diagnostics.Stopwatch.GetElapsedTime(started);
        HubDiagnostics.RoundTripped(latency);

        // never once Disconnect() has returned: the answer can come in just as the connection ends, and Teardown waits here
        lock (conn.LatencyGate)
        {
            if (!conn.Lifetime.IsCancellationRequested)
            {
                conn.Latency = latency;
                this.LatencyChanged?.Invoke(this, latency);
            }
        }
        return latency;
    }


    public async Task<int?> ReadSignalStrength(CancellationToken cancellationToken = default)
    {
        this.AssertConnected();
        var external = this.Transport;
        return await external.ReadSignalStrength(cancellationToken).ConfigureAwait(false);
    }


    // the registration's interval: a ping each tick while Connected - skipped while Reconnecting, over when the
    // connection is. A failed ping is only logged; the link's own loss is reported by the transport.
    async Task MeasureLatencyLoop(Connection conn, TimeSpan interval)
    {
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(conn.Lifetime.Token).ConfigureAwait(false))
            {
                if (ReferenceEquals(this.connection, conn) && this.Status == HubClientStatus.Connected && conn.External?.CanPing == true)
                    await this.TryMeasureLatency().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // the connection is over
        }
    }


    async Task TryMeasureLatency()
    {
        try
        {
            await this.MeasureLatency().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.logger?.LogDebug(ex, "Latency ping failed");
        }
    }


    public void Dispose() => _ = this.Teardown(new HubDisconnect(HubDisconnectReason.ClientDisconnect, "Disposed"), true);


    // ---- used by generated proxies ----

    [EditorBrowsable(EditorBrowsableState.Never)]
    protected HubArgumentWriter CreateArguments() => new(this.Serializer);

    // what the current connection agreed on
    IHubSerializer Serializer => this.connection?.Serializer ?? this.services.Serializer;


    [EditorBrowsable(EditorBrowsableState.Never)]
    protected async Task<T> InvokeCore<T>(string method, HubArgumentWriter arguments, CancellationToken cancellationToken)
    {
        var conn = this.AssertCallable();
        var result = await this.ExternalInvoke(conn, method, arguments, cancellationToken).ConfigureAwait(false);
        return conn.Serializer!.Deserialize<T>(result.Span);
    }


    /// <summary>
    /// A call that returns a file, arriving as it is read
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected async Task<HubFile?> InvokeFileCore(string method, HubArgumentWriter arguments, CancellationToken cancellationToken)
    {
        var conn = this.AssertCallable();
        var result = await this.ExternalInvoke(conn, method, arguments, cancellationToken).ConfigureAwait(false);
        return HubLaneHandle.Read(result) is { } handle ? HubFile.Receive(conn.Lanes, handle) : null;
    }


    /// <summary>
    /// A call that returns media, open both ways
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected async Task<HubMedia?> InvokeMediaCore(string method, HubArgumentWriter arguments, CancellationToken cancellationToken)
    {
        var conn = this.AssertCallable();
        var result = await this.ExternalInvoke(conn, method, arguments, cancellationToken).ConfigureAwait(false);
        return HubLaneHandle.Read(result) is { } handle ? HubMedia.Join(conn.Lanes, handle) : null;
    }


    [EditorBrowsable(EditorBrowsableState.Never)]
    protected async Task InvokeVoidCore(string method, HubArgumentWriter arguments, CancellationToken cancellationToken)
        => await this.ExternalInvoke(this.AssertCallable(), method, arguments, cancellationToken).ConfigureAwait(false);


    /// <summary>
    /// A one-way call. State is dropped while there is no link: the next one makes up for it.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected void SendCore(string method, HubArgumentWriter arguments, HubMessageDelivery delivery = default)
    {
        if (!delivery.IsReplaceable || this.Status == HubClientStatus.Connected)
        {
            var conn = this.AssertCallable();
            conn.External!.Send(method, this.Encode(conn, arguments), delivery);
        }
    }


    [EditorBrowsable(EditorBrowsableState.Never)]
    protected IAsyncEnumerable<T> StreamCore<T>(string method, HubArgumentWriter arguments, CancellationToken cancellationToken)
    {
        // encoded now: the stream starts when it is enumerated, and the values may have changed by then
        if (!arguments.HasLanes)
            arguments.ToArray(this.Serializer);
        return this.StreamItems<T>(method, arguments, cancellationToken);
    }


    async IAsyncEnumerable<T> StreamItems<T>(string method, HubArgumentWriter arguments, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var conn = this.AssertCallable();
        var items = this.ExternalStream(conn, method, arguments, cancellationToken);
        await foreach (var item in items.ConfigureAwait(false))
            yield return conn.Serializer!.Deserialize<T>(item.Span);
    }


    /// <summary>
    /// A call whose result is left as the host's serializer wrote it - for a proxy dispatched by name, which never sees the
    /// values' types
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected Task<ReadOnlyMemory<byte>> InvokeSerializedCore(string method, HubArgumentWriter arguments, CancellationToken cancellationToken)
        => this.ExternalInvoke(this.AssertCallable(), method, arguments, cancellationToken);


    /// <summary>
    /// One of the library's own calls, with no arguments and a plain answer
    /// </summary>
    internal Task<ReadOnlyMemory<byte>> InvokeInternal(string method, CancellationToken cancellationToken)
        => this.InvokeSerializedCore(method, this.CreateArguments(), cancellationToken);


    /// <summary>
    /// A stream whose items are left as the host's serializer wrote them
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected IAsyncEnumerable<ReadOnlyMemory<byte>> StreamSerializedCore(string method, HubArgumentWriter arguments, CancellationToken cancellationToken)
        => this.ExternalStream(this.AssertCallable(), method, arguments, cancellationToken);


    IHubConnectionTransport Transport => this.connection?.External ?? throw new HubDisconnectedException("Not connected to a host");


    /// <summary>
    /// The connection a call goes out on. The call keeps it: its arguments and its result are in this connection's format.
    /// </summary>
    Connection AssertCallable()
    {
        this.AssertConnected();
        return this.connection is { External: not null, Serializer: not null } conn ? conn : throw new HubDisconnectedException("Not connected to a host");
    }


    async Task<ReadOnlyMemory<byte>> ExternalInvoke(Connection conn, string method, HubArgumentWriter writer, CancellationToken cancellationToken)
    {
        var arguments = this.Encode(conn, writer);
        using var timeout = new CancellationTokenSource();
        LaneTimeout.Start(timeout, this.services.Options.RequestTimeout, writer.Lanes);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, conn.Lifetime.Token, timeout.Token);
        var answered = false;
        try
        {
            // a call with a file that can carry on after a drop carries on with it
            var result = writer.IsDurable
                ? await conn.Lanes.Call(method, arguments, cts.Token).ConfigureAwait(false)
                : await conn.External!.Invoke(method, arguments, cts.Token).ConfigureAwait(false);
            answered = true;
            await writer.FileSettled().ConfigureAwait(false);
            return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw await this.CallEnded(conn, timeout).ConfigureAwait(false);
        }
        finally
        {
            if (!answered)
                writer.StopLanes(new HubException($"{method} did not complete"));
        }
    }


    // How long a call the transport ended waits for the transport's close to follow, so it can say why
    static readonly TimeSpan CloseGrace = TimeSpan.FromSeconds(2);

    // A call cancelled without the caller asking: a timeout only when the request timeout really ran out. Otherwise the
    // transport ended it because its link went - a transport may fail its calls before it reports the close (the host
    // cancels the call as it drops the peer), so wait briefly for the close and report that instead of a false timeout
    async Task<Exception> CallEnded(Connection conn, CancellationTokenSource timeout)
    {
        if (timeout.IsCancellationRequested && !conn.Lifetime.IsCancellationRequested)
            return new TimeoutException($"No reply from the host within {this.services.Options.RequestTimeout}");

        try
        {
            await Task.Delay(CloseGrace, conn.Lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // the close arrived
        }
        return new HubDisconnectedException("The connection to the host was closed", conn.CloseReason);
    }


    async IAsyncEnumerable<ReadOnlyMemory<byte>> ExternalStream(Connection conn, string method, HubArgumentWriter writer, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var arguments = this.Encode(conn, writer);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, conn.Lifetime.Token);
        try
        {
            await using var e = conn.External!.Stream(method, arguments, cts.Token).GetAsyncEnumerator(cts.Token);
            var next = true;
            while (next)
            {
                try
                {
                    next = await e.MoveNextAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && conn.Lifetime.IsCancellationRequested)
                {
                    throw new HubDisconnectedException("The connection to the host was closed", conn.CloseReason);
                }
                if (next)
                    yield return e.Current;
            }
        }
        finally
        {
            // over, whoever ended it: what it was reading has no use any more
            writer.StopLanes(new HubException($"{method} has ended"));
        }
    }


    byte[] Encode(Connection conn, HubArgumentWriter writer)
    {
        var arguments = writer.ToArray(conn.Serializer!, conn.Lanes);
        if (arguments.Length <= this.services.Options.MaxPayloadSize)
            return arguments;

        var tooBig = new HubException($"Payload is {arguments.Length} bytes which exceeds MaxPayloadSize ({this.services.Options.MaxPayloadSize}) - send large content as a file");
        writer.StopLanes(tooBig);
        throw tooBig;
    }


    /// <summary>
    /// Raise the matching hub event - implemented by the generated proxy
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected abstract void OnPush(string name, HubArgumentReader args);


    /// <summary>
    /// Run the matching client handler (a contract delegate property) - implemented by the generated proxy of a contract
    /// that has client calls
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected virtual Task<byte[]?> OnClientCall(string name, HubArgumentReader args, CancellationToken cancellationToken)
        => throw this.UnknownClientCall(name);


    [EditorBrowsable(EditorBrowsableState.Never)]
    protected byte[] SerializeClientResult<T>(T value) => this.Serializer.Serialize(value);


    [EditorBrowsable(EditorBrowsableState.Never)]
    protected HubException MissingClientHandler(string name)
        => new($"The client has no handler for {name} - assign it on the hub client before the host calls it");


    [EditorBrowsable(EditorBrowsableState.Never)]
    protected HubException UnknownClientCall(string name)
    {
        this.logger?.LogWarning("Host called '{Call}' which this contract does not declare - are both sides on the same contract?", name);
        return new HubException($"The client's contract has no client call {name}");
    }


    [EditorBrowsable(EditorBrowsableState.Never)]
    protected void OnUnknownPush(string name)
        => this.logger?.LogWarning("Host pushed '{Event}' which this contract does not declare - are both sides on the same contract?", name);


    // ---- connection lifecycle ----

    Connection Begin()
    {
        var conn = new Connection(new HubLanes(false, HubLaneLimits.None, this.logger));
        lock (this.stateGate)
        {
            this.connection = conn;
            this.SetStatus(HubClientStatus.Connecting, null);
        }
        var previous = this.pushPump;
        this.pushPump = Task.Run(() => this.PumpPushes(previous, conn));
        return conn;
    }


    static HandshakeInfo CreateHandshake(IReadOnlyList<IHubSerializer> offered, HubHandshakeOptions? options, bool resumable) => new(
        FrameCodec.ProtocolVersion,
        options?.Name,
        options?.AppVersion,
        options?.Properties,
        resumable,
        offered[0].Name
    )
    {
        ClientCalls = true,
        Tokens = options?.Tokens,
        Pairing = options?.Pairing,
        // one says it all, and a Bluetooth handshake is better short
        Serializers = offered.Count > 1 ? offered.Select(x => x.Name).ToList() : null
    };


    void Accept(Connection conn, HandshakeAck ack, HubHandshakeOptions? options)
    {
        if (!ack.Accepted)
            throw new HubException($"Host refused the connection: {ack.Reason}");

        // an older host names none: it only takes a client whose first is its own
        var serializer = ack.Serializer is { } picked ? HubSerializers.Find(conn.Offered, picked) : conn.Offered[0];
        if (serializer == null)
            throw new HubException($"Host refused the connection: it picked the serializer {ack.Serializer}, which this client doesn't have");

        lock (this.stateGate)
        {
            // the link closed (or the app disconnected) while the reply was on its way - the connection is already torn
            // down, so this connect failed rather than leaving a Connected client with no connection
            if (!ReferenceEquals(this.connection, conn) || conn.Lifetime.IsCancellationRequested)
                throw new HubDisconnectedException("The connection to the host closed during the handshake", conn.CloseReason);

            conn.Ack = ack;
            conn.HostName = ack.HostName;
            conn.ClientName = options?.Name;
            conn.UseFormat(serializer);
            conn.AttachLanes();
            // raised under the gate, so a teardown that follows is seen after Connected, never before it
            this.SetStatus(HubClientStatus.Connected, null);
            this.Connected?.Invoke(this, EventArgs.Empty);
            this.StartClock(conn);
        }
        this.logger?.LogInformation("Connected to '{Host}'", ack.HostName);

        if (this.LatencyInterval is { } interval && interval > TimeSpan.Zero && conn.External?.CanPing == true)
            _ = this.MeasureLatencyLoop(conn, interval);
    }


    /// <summary>
    /// Pushes (and host renames) are raised one at a time, in the order the host sent them. A connection's pump waits for
    /// the previous connection's to finish raising what that connection received, so a quick reconnect never runs two
    /// connections' handlers at once.
    /// </summary>
    async Task PumpPushes(Task previous, Connection conn)
    {
        try
        {
            await previous.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.logger?.LogDebug(ex, "Previous push pump failed");
        }

        // a push made while the host was still letting this client in can beat the reply that names its format
        await conn.FormatKnown.Task.ConfigureAwait(false);
        if (conn.Serializer is not { } serializer)
            return;

        await foreach (var item in conn.Pushes.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            var message = item.Message;
            try
            {
                if (item.StartCall is { } start)
                {
                    // a client call starts once the pushes before it are raised - it runs on, beside later pushes
                    start();
                }
                else if (message.Kind == FrameKind.HostRenamed)
                {
                    conn.HostName = ProtocolSerializer.ReadRename(message.Payload).Name;
                    this.logger?.LogInformation("Host renamed to '{Host}'", conn.HostName);
                    this.HostRenamed?.Invoke(this, conn.HostName);
                }
                else
                {
                    this.OnPush(message.Name ?? "", new HubArgumentReader(serializer, message.Payload));
                }
            }
            catch (Exception ex)
            {
                this.logger?.LogError(ex, "Handler for host event '{Event}' failed", message.Name ?? message.Kind.ToString());
            }
        }
    }


    /// <param name="expected">Tear down only this connection - null for whichever is current</param>
    async Task Teardown(HubDisconnect disconnect, bool cancelConnection, Connection? expected = null)
    {
        // connection loss, host disconnect and app disconnect can race - only the first one tears down
        Connection? conn;
        bool wasConnected;
        lock (this.stateGate)
        {
            conn = this.connection;
            if (conn == null || (expected != null && !ReferenceEquals(conn, expected)))
                return;

            // Accept checks the connection under the gate - once it is gone, a handshake reply can't connect
            this.connection = null;
            this.ending = conn;
            conn.CloseReason = disconnect;
            wasConnected = this.Status is HubClientStatus.Connected or HubClientStatus.Reconnecting;
            this.SetStatus(HubClientStatus.Disconnecting, disconnect);
        }

        try
        {
            // pushes already received are still raised (in order); nothing more is queued
            conn.Pushes.Writer.TryComplete();
            conn.FormatKnown.TrySetResult();
            conn.Lifetime.Cancel();
            // a LatencyChanged being raised finishes first; none starts after this
            lock (conn.LatencyGate)
            {
            }
            conn.Lanes.Close(new HubDisconnectedException("The connection to the host was closed", disconnect));
            await this.CloseMedia(conn).ConfigureAwait(false);

            if (conn.External != null && cancelConnection)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await conn.External.Close(cts.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    this.logger?.LogDebug(ex, "Transport did not close cleanly");
                }
            }

            this.SetStatus(HubClientStatus.Disconnected, disconnect);
        }
        finally
        {
            conn.TornDown.TrySetResult();
        }
        if (wasConnected)
            this.Disconnected?.Invoke(this, disconnect);
    }


    void AssertDisconnected()
    {
        if (this.Status != HubClientStatus.Disconnected)
            throw new InvalidOperationException($"Client is already {this.Status}");
    }


    void AssertConnected()
    {
        if (this.Status != HubClientStatus.Connected)
            throw new HubDisconnectedException($"Client is {this.Status}, not Connected");
    }


    IHubConnectionTransport AssertFiles()
    {
        this.AssertConnected();
        var external = this.Transport;
        if (!external.CanTransferFiles)
            throw new HubFileTransferNotSupportedException("The host does not serve file transfers");

        return external;
    }


    void SetStatus(HubClientStatus status, HubDisconnect? disconnect)
    {
        if (this.Status == status)
            return;

        this.Status = status;
        this.StatusChanged?.Invoke(this, new HubStatusChangedEventArgs(status, disconnect));
    }


    sealed class ExternalEvents(HubProxy client, Connection conn) : IHubConnectionTransportEvents
    {
        public void Pushed(string eventName, ReadOnlyMemory<byte> arguments)
            => conn.Pushes.Writer.TryWrite(new PumpItem(new HubMessage(FrameKind.Push, 0, eventName, arguments), null));

        public void HostRenamed(string? hostName)
            => conn.Pushes.Writer.TryWrite(new PumpItem(new HubMessage(FrameKind.HostRenamed, 0, null, ProtocolSerializer.Serialize(new RenameInfo(hostName))), null));

        public async Task<byte[]?> Call(string name, ReadOnlyMemory<byte> arguments, CancellationToken cancellationToken)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, conn.Lifetime.Token);
            var started = new TaskCompletionSource<Task<byte[]?>>(TaskCreationOptions.RunContinuationsAsynchronously);

            // in line with the pushes: the host sent the call after them, so the handler sees what they did. It runs off the
            // pump - a handler may take as long as the host lets it, and later pushes still go out
            Action start = () => started.TrySetResult(Task.Run(() => this.Answer(name, arguments, cts.Token), cts.Token));
            if (!conn.Pushes.Writer.TryWrite(new PumpItem(new HubMessage(FrameKind.ClientCall, 0, name, arguments), start)))
                throw new HubDisconnectedException("The connection to the host was closed", conn.CloseReason);

            try
            {
                var handler = await started.Task.WaitAsync(cts.Token).ConfigureAwait(false);
                return await handler.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                client.logger?.LogWarning(ex, "Handler for host call '{Call}' failed", name);
                throw;
            }
        }

        async Task<byte[]?> Answer(string name, ReadOnlyMemory<byte> arguments, CancellationToken cancellationToken)
        {
            if (name == HubAccessToken.RefreshCall)
                return conn.Tokens == null ? null : await conn.Tokens.Refresh(cancellationToken).ConfigureAwait(false);

            var reader = new HubArgumentReader(conn.Serializer ?? conn.Offered[0], arguments, conn.Lanes);
            Exception? error = null;
            try
            {
                return await client.OnClientCall(name, reader, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                error = ex;
                throw;
            }
            finally
            {
                reader.Release(error);
            }
        }

        public void LaneReceived(HubLaneMessage message) => conn.Lanes.Received(message);

        public void Closed(HubDisconnect disconnect)
        {
            // only the connection this transport was created for - a late close from an old transport must not end a new one
            _ = client.Teardown(disconnect, false, conn);
        }

        public void Reconnecting(HubDisconnect drop)
        {
            lock (client.stateGate)
            {
                if (!ReferenceEquals(client.connection, conn) || client.Status != HubClientStatus.Connected)
                    return;

                client.SetStatus(HubClientStatus.Reconnecting, drop);
            }
            conn.Lanes.Detach();
            client.logger?.LogInformation("Link to '{Host}' dropped ({Reason}) - resuming", conn.HostName, drop);
            _ = client.CloseMedia(conn);
        }

        public void Reconnected()
        {
            lock (client.stateGate)
            {
                if (!ReferenceEquals(client.connection, conn) || client.Status != HubClientStatus.Reconnecting)
                    return;

                conn.AttachLanes();
                client.SetStatus(HubClientStatus.Connected, null);
            }
            client.logger?.LogInformation("Resumed on '{Host}'", conn.HostName);
        }
    }


    /// <summary>
    /// What the push pump raises in order: a push or host rename - or, with <paramref name="StartCall"/>, the start of a
    /// client call
    /// </summary>
    sealed record PumpItem(HubMessage Message, Action? StartCall);


    sealed class Connection(HubLanes lanes)
    {
        /// <summary>
        /// Its files, media and streams - kept through a resume
        /// </summary>
        public HubLanes Lanes => lanes;

        public void AttachLanes()
        {
            if (this.External is { Lanes: { } settings } link)
                lanes.Attach(settings, link.SendLane);
        }

        /// <summary>
        /// The serializers this connection offers its host, best first
        /// </summary>
        public IReadOnlyList<IHubSerializer> Offered { get; set; } = [];

        /// <summary>
        /// The one in use: the host's pick, or the only one offered - null until it is known
        /// </summary>
        public IHubSerializer? Serializer { get; private set; }

        /// <summary>
        /// Completes when the format is known, or the connection ended without one
        /// </summary>
        public TaskCompletionSource FormatKnown { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void UseFormat(IHubSerializer serializer)
        {
            this.Serializer = serializer;
            this.FormatKnown.TrySetResult();
        }

        public HandshakeAck? Ack { get; set; }
        public HubAccessToken? Tokens { get; set; }
        public string? HostName { get; set; }
        public string? ClientName { get; set; }
        public IHubConnectionTransport? External { get; set; }
        public TimeSpan? Latency { get; set; }
        public object LatencyGate { get; } = new();

        IHubMediaChannel? media;
        public IHubMediaChannel? Media
        {
            get => Volatile.Read(ref this.media);
            set => Interlocked.Exchange(ref this.media, value);
        }
        public IHubMediaChannel? TakeMedia() => Interlocked.Exchange(ref this.media, null);
        public CancellationTokenSource Lifetime { get; } = new();
        public HubDisconnect? CloseReason { get; set; }
        public TaskCompletionSource TornDown { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Channel<PumpItem> Pushes { get; } = Channel.CreateUnbounded<PumpItem>(new UnboundedChannelOptions { SingleReader = true });
    }
}
