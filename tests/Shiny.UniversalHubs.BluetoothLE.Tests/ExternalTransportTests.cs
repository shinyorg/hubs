using System.Reactive.Threading.Tasks;
using Shiny.BluetoothLE;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Shiny.UniversalHubs.Protocol;

namespace Shiny.UniversalHubs.Tests;

/// <summary>
/// The generated proxy and dispatcher over a non-BLE transport: HubProxy.ConnectExternal on one side,
/// IHubEndpoint on the other, joined in memory
/// </summary>
public class ExternalTransportTests : IAsyncLifetime
{
    const string CharacteristicUuid = "6e400002-b5a3-f393-e0a9-e50e24dcca9e";

    static ExternalTransportTests() => Json.AddContext(TestJsonContext.Default);

    readonly HubProtocolOptions options = new() { RequestTimeout = TimeSpan.FromSeconds(10) };
    readonly HubOptions hubOptions = new() { MaxClients = 3 };
    readonly IHubSerializer serializer = new JsonHubSerializer();
    readonly Dictionary<string, HubProxy> bleClients = new();
    ServiceProvider services = null!;
    HubRuntime runtime = null!;
    FrameHostSession session = null!;
    HubLog log = null!;


    public ValueTask InitializeAsync()
    {
        this.services = new ServiceCollection()
            .AddSingleton<HubLog>()
            .AddTransient<TestHub>()
            .BuildServiceProvider();
        this.log = this.services.GetRequiredService<HubLog>();

        this.runtime = new HubRuntime(
            new HubDefinition(typeof(TestHub), CharacteristicUuid, this.hubOptions),
            HubDispatchers.Get(typeof(TestHub)),
            this.services,
            this.options,
            this.serializer,
            null
        )
        {
            HostName = "TestHost",
            IsRunning = true
        };
        this.session = new FrameHostSession(this.runtime, this.options, null)
        {
            Notify = (peer, frame, _) =>
            {
                this.bleClients[peer.Id].ReceiveFrame(frame);
                return Task.CompletedTask;
            }
        };
        return ValueTask.CompletedTask;
    }


    public async ValueTask DisposeAsync() => await this.services.DisposeAsync();


    HubProxy CreateClient() => HubProxyFactories.Create<ITestHub>(new HubClientServices(this.options, this.serializer), CharacteristicUuid);


    async Task<(ITestHub Hub, HubProxy Client, MemoryTransport Transport)> Connect(string id = "wifi-1", string name = "Alice")
    {
        var client = this.CreateClient();
        MemoryTransport? transport = null;
        await client.ConnectExternal(events => transport = new MemoryTransport(this.runtime, id, events), new HubHandshakeOptions(name));
        return ((ITestHub)client, client, transport!);
    }


    async Task<ITestHub> ConnectBle(string peerId, string name, TimeSpan? latencyInterval = null)
    {
        var client = this.CreateClient();
        client.LatencyInterval = latencyInterval;
        this.bleClients[peerId] = client;
        await client.ConnectTransport(
            (frame, _) =>
            {
                this.session.OnFrame(peerId, 185, null, frame);
                return Task.CompletedTask;
            },
            185,
            new HubHandshakeOptions(name),
            CancellationToken.None
        );
        return (ITestHub)client;
    }


    static async Task WaitFor(Func<bool> condition, int timeoutMs = 3000)
    {
        for (var i = 0; i < timeoutMs / 20 && !condition(); i++)
            await Task.Delay(20);
        Assert.True(condition(), "condition not met in time");
    }


    [Fact]
    public async Task ConnectRunsOnConnectedAndCallsWork()
    {
        var (hub, client, _) = await this.Connect();

        Assert.Equal(HubClientStatus.Connected, client.Status);
        Assert.NotNull(client.ConnectionTransport);
        Assert.Contains("connected:Alice", this.log.Entries);
        Assert.Equal(["wifi-1"], this.runtime.GetMembers("everyone"));

        Assert.Equal(new Payload("hi", 1), await hub.Echo(new Payload("hi", 1)));
        Assert.Equal("a7b9", await hub.Concat("a", 7, new Payload("b", 9)));
        Assert.Equal("Alice", await hub.WhoAmI());
    }


    [Fact]
    public async Task HubExceptionBecomesRemoteException()
    {
        var (hub, _, _) = await this.Connect();
        var ex = await Assert.ThrowsAsync<HubRemoteException>(() => hub.Fail());
        Assert.Equal(nameof(HubException), ex.RemoteErrorType);
        Assert.Equal("boom", ex.Message);
    }


    [Fact]
    public async Task Streaming()
    {
        var (hub, _, _) = await this.Connect();
        var items = new List<int>();
        await foreach (var i in hub.Count(5, CancellationToken.None))
            items.Add(i);

        Assert.Equal([1, 2, 3, 4, 5], items);
    }


    [Fact]
    public async Task PushesArriveInOrder()
    {
        var (hub, _, _) = await this.Connect();
        var received = new List<int>();
        hub.Numbered += (_, n) =>
        {
            lock (received)
                received.Add(n);
        };

        await hub.PushSequence(50);
        await WaitFor(() => received.Count == 50);
        Assert.Equal(Enumerable.Range(0, 50), received);
    }


    [Fact]
    public async Task BleAndExternalClientsShareGroupsAndPushes()
    {
        var ble = await this.ConnectBle("ble-1", "Bob");
        var (wifi, _, _) = await this.Connect("wifi-1", "Alice");

        var bleMessages = new List<string>();
        var wifiMessages = new List<string>();
        ble.Message += m => bleMessages.Add(m);
        wifi.Message += m => wifiMessages.Add(m);

        await wifi.JoinGroup("room");
        await ble.JoinGroup("room");
        await ble.SayToGroup("room", "hello");

        await WaitFor(() => bleMessages.Count == 1 && wifiMessages.Count == 1);
        Assert.Equal(2, this.runtime.Clients.Count);

        await wifi.SayToOthers("from wifi");
        await WaitFor(() => bleMessages.Count == 2);
        Assert.Single(wifiMessages);
    }


    [Fact]
    public async Task MaxClientsCountsEveryTransport()
    {
        await this.ConnectBle("ble-1", "A");
        await this.Connect("wifi-1", "B");
        await this.Connect("wifi-2", "C");

        var ex = await Assert.ThrowsAsync<HubException>(() => this.Connect("wifi-3", "D"));
        Assert.Contains("Host is full", ex.Message);
    }


    [Fact]
    public async Task ValidateClientApplies()
    {
        this.hubOptions.ValidateClient = info => info.Name == "Mallory" ? "Not you" : null;
        var ex = await Assert.ThrowsAsync<HubException>(() => this.Connect(name: "Mallory"));
        Assert.Contains("Not you", ex.Message);
        Assert.Empty(this.runtime.Clients);
    }


    [Fact]
    public async Task HostDisconnectReachesTheClient()
    {
        var (_, client, _) = await this.Connect();
        HubDisconnect? disconnect = null;
        client.Disconnected += (_, d) => disconnect = d;

        await this.runtime.Disconnect("wifi-1", new HubDisconnect(HubDisconnectReason.ServerDisconnect, "Go away"));

        await WaitFor(() => disconnect != null);
        Assert.Equal(new HubDisconnect(HubDisconnectReason.ServerDisconnect, "Go away"), disconnect);
        Assert.Equal(HubClientStatus.Disconnected, client.Status);
        // OnDisconnectedAsync writes both, one after the other
        await WaitFor(() => this.log.Entries.Contains("disconnected:Alice:Go away") && this.log.Entries.Contains("reason:Alice:ServerDisconnect"));
    }


    [Fact]
    public async Task AbortTakesEffectAfterTheReply()
    {
        var (hub, client, _) = await this.Connect();
        HubDisconnect? disconnect = null;
        client.Disconnected += (_, d) => disconnect = d;

        await hub.Kick("kicked");

        await WaitFor(() => disconnect != null);
        Assert.Equal(new HubDisconnect(HubDisconnectReason.ServerDisconnect, "kicked"), disconnect);
        Assert.Empty(this.runtime.Clients);
    }


    [Fact]
    public async Task ClientDisconnectRunsOnDisconnected()
    {
        var (_, client, transport) = await this.Connect();
        await client.Disconnect();

        Assert.True(transport.ClosedByApp);
        await WaitFor(() => this.log.Entries.Contains("reason:Alice:ClientDisconnect"));
        Assert.Empty(this.runtime.Clients);
    }


    // the transport fails the call before it reports the close: still a lost connection, not "no reply" - the call
    // used to be reported as a TimeoutException the moment the host dropped it
    [Fact]
    public async Task ACallTheTransportEndsBeforeItsCloseIsADisconnectNotATimeout()
    {
        var (hub, client, transport) = await this.Connect();
        var slow = hub.Slow(5000, CancellationToken.None);
        await Task.Delay(100, TestContext.Current.CancellationToken);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        transport.Lose("Wi-Fi dropped", TimeSpan.FromMilliseconds(300));

        var ex = await Assert.ThrowsAsync<HubDisconnectedException>(() => slow);
        Assert.Equal("Wi-Fi dropped", ex.Reason);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"took {watch.Elapsed}");
        await WaitFor(() => client.Status == HubClientStatus.Disconnected);
    }


    [Fact]
    public async Task LostConnectionFailsPendingCalls()
    {
        var (hub, client, transport) = await this.Connect();
        var slow = hub.Slow(5000, CancellationToken.None);

        transport.Lose("Wi-Fi dropped");

        var ex = await Assert.ThrowsAsync<HubDisconnectedException>(() => slow);
        Assert.Equal("Wi-Fi dropped", ex.Reason);
        Assert.Equal(HubDisconnectReason.ClientTimeout, ex.Disconnect!.Reason);
        await WaitFor(() => this.log.Entries.Contains("reason:Alice:ClientTimeout"));
        Assert.Equal(HubClientStatus.Disconnected, client.Status);
        Assert.False(transport.ClosedByApp);
    }


    [Fact]
    public async Task FilesGoThroughTheTransport()
    {
        var (_, client, transport) = await this.Connect();
        Assert.True(client.CanTransferFiles);

        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, "avatar bytes");
            var up = await client.UploadFile(path, "avatar.jpg");
            Assert.Equal("avatar.jpg", up.FileName);
            Assert.Equal("avatar bytes", transport.Files["avatar.jpg"]);

            var down = path + ".down";
            await client.DownloadFile("avatar.jpg", down);
            Assert.Equal("avatar bytes", await File.ReadAllTextAsync(down));
            File.Delete(down);
        }
        finally
        {
            File.Delete(path);
        }
    }


    /// <summary>
    /// Both halves of a transport in one object: the client's IHubConnectionTransport and the hub's IHubPeerChannel
    /// </summary>
    [Fact]
    public async Task RenameGoesThroughTheTransportAndOtherClientsSeeIt()
    {
        var (_, client, _) = await this.Connect("wifi-1", "Alice");
        var ble = await this.ConnectBle("ble-1", "Bob");
        HubClientRenamedEventArgs? renamed = null;
        this.runtime.ClientRenamed += (_, e) => renamed = e;

        await client.Rename("Alicia");

        Assert.Equal("Alicia", client.ClientName);
        Assert.Equal("Alicia", this.runtime.FindClient("wifi-1")!.Name);
        Assert.Equal("Alice", renamed?.PreviousName);
        Assert.Contains("renamed:Alice->Alicia", this.log.Entries);
        Assert.Equal("Bob", await ble.WhoAmI());
    }


    [Fact]
    public async Task RefusedRenameComesBackThroughTheTransport()
    {
        this.hubOptions.ValidateClient = info => info.Name == "mallory" ? "Not you" : null;
        var (hub, client, _) = await this.Connect();

        var ex = await Assert.ThrowsAsync<HubRemoteException>(() => client.Rename("mallory"));
        Assert.Equal(HubRemoteException.RenameRefused, ex.RemoteErrorType);
        Assert.Equal("Alice", await hub.WhoAmI());
    }


    [Fact]
    public async Task HostRenameReachesClientsOnBothTransports()
    {
        var (_, wifi, _) = await this.Connect();
        var ble = (HubProxy)(object)await this.ConnectBle("ble-1", "Bob");
        string? wifiSaw = null;
        wifi.HostRenamed += (_, name) => wifiSaw = name;

        await this.runtime.SetHostName("NewHost", CancellationToken.None);

        await WaitFor(() => wifiSaw == "NewHost" && ble.HostName == "NewHost");
        Assert.Equal("NewHost", wifi.HostName);
    }


    [Fact]
    public async Task ExternalMediaChannelReachesTheHub()
    {
        var opened = new List<HubMediaChannelEventArgs>();
        this.runtime.MediaChannelOpened += (_, e) => opened.Add(e);
        var (_, client, transport) = await this.Connect();

        Assert.True(client.CanOpenMediaChannel);
        var clientChannel = await client.OpenMediaChannel();
        Assert.Same(clientChannel, await client.OpenMediaChannel());
        Assert.Equal(1, transport.MediaOpens);

        var e = Assert.Single(opened);
        Assert.Equal("wifi-1", e.Client.Id);
        Assert.Same(e.Channel, this.runtime.GetMediaChannel("wifi-1"));

        await clientChannel.Send(new byte[] { 1, 2 });
        await foreach (var packet in e.Channel.Receive())
        {
            Assert.Equal(new byte[] { 1, 2 }, packet.ToArray());
            break;
        }

        // the client's connection drops - the hub closes the channel it was given
        transport.Lose("gone");
        await e.Channel.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        await clientChannel.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(this.runtime.GetMediaChannel("wifi-1"));
    }


    [Fact]
    public async Task ExternalMediaChannelClosesWhenTheClientDisconnects()
    {
        var (_, client, transport) = await this.Connect();
        var clientChannel = await client.OpenMediaChannel();
        var hostChannel = this.runtime.GetMediaChannel("wifi-1")!;

        await client.Disconnect();
        await hostChannel.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        await clientChannel.Completion.WaitAsync(TimeSpan.FromSeconds(5));
    }


    [Fact]
    public async Task MediaChannelForAnUnknownClientIsRefused()
    {
        var link = new FakeL2CapLink(0, "x", "host");
        await using var channel = FramedMediaChannel.Over(link.Host.DataReceived, 100, (b, ct) => Task.CompletedTask, link.Host.Dispose);

        Assert.False(((IHubEndpoint)this.runtime).MediaChannelOpened("nobody", channel));
        Assert.Null(this.runtime.GetMediaChannel("nobody"));
    }


    [Fact]
    public async Task TransportsWithoutMediaChannelsSayNo()
    {
        var client = this.CreateClient();
        await client.ConnectExternal(events => new NoMediaTransport(new MemoryTransport(this.runtime, "wifi-9", events)), new HubHandshakeOptions("Old"));

        Assert.False(client.CanOpenMediaChannel);
        await Assert.ThrowsAsync<NotSupportedException>(() => client.OpenMediaChannel());
    }


    // the host's frame session answers Ping with Pong, no hub code involved - and says so in its handshake reply
    [Fact]
    public async Task BleMeasuresLatency()
    {
        await this.ConnectBle("ble-ping", "Pinger");
        var client = this.bleClients["ble-ping"];
        TimeSpan? raised = null;
        client.LatencyChanged += (_, x) => raised = x;

        Assert.True(client.CanMeasureLatency);
        Assert.Null(client.Latency);
        var latency = await client.MeasureLatency(TestContext.Current.CancellationToken);

        Assert.True(latency > TimeSpan.Zero);
        Assert.Equal(latency, client.Latency);
        Assert.Equal(latency, raised);
        Assert.Null(await client.ReadSignalStrength(TestContext.Current.CancellationToken));   // an in-memory link has no radio

        await client.Disconnect();
        Assert.Null(client.Latency);
    }


    // the registration's interval pings while connected, and stops with the connection
    [Fact]
    public async Task LatencyIntervalPingsWhileConnected()
    {
        await this.ConnectBle("ble-tick", "Ticker", TimeSpan.FromMilliseconds(50));
        var client = this.bleClients["ble-tick"];
        var count = 0;
        client.LatencyChanged += (_, _) => Interlocked.Increment(ref count);

        await WaitFor(() => Volatile.Read(ref count) >= 3);
        await client.Disconnect();
        var after = Volatile.Read(ref count);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.Equal(after, Volatile.Read(ref count));
    }


    // CI: a ping answered just as the connection ended raised LatencyChanged after Disconnect() had returned
    [Fact]
    public async Task APingAnsweredWhileDisconnectingRaisesNothing()
    {
        var client = this.CreateClient();
        AnsweredOnClose? transport = null;
        await client.ConnectExternal(events => transport = new AnsweredOnClose(new MemoryTransport(this.runtime, "wifi-late", events)), new HubHandshakeOptions("Late"));
        var raised = 0;
        client.LatencyChanged += (_, _) => Interlocked.Increment(ref raised);

        var measuring = client.MeasureLatency(TestContext.Current.CancellationToken);
        await client.Disconnect();
        Assert.Equal(0, Volatile.Read(ref raised));

        // the caller still has its answer
        Assert.True(await measuring.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken) >= TimeSpan.Zero);
        Assert.Equal(0, Volatile.Read(ref raised));
    }


    /// <summary>
    /// Answers a ping only when the connection is closed - the answer that was already on its way
    /// </summary>
    sealed class AnsweredOnClose(MemoryTransport inner) : IHubConnectionTransport
    {
        readonly TaskCompletionSource<TimeSpan?> answer = new();

        public bool CanPing => true;
        public Task<TimeSpan?> Ping(CancellationToken cancellationToken) => this.answer.Task;

        public Task<HandshakeAck> Handshake(HandshakeInfo info, CancellationToken cancellationToken) => inner.Handshake(info, cancellationToken);
        public Task<ReadOnlyMemory<byte>> Invoke(string method, byte[] arguments, CancellationToken cancellationToken) => inner.Invoke(method, arguments, cancellationToken);
        public IAsyncEnumerable<ReadOnlyMemory<byte>> Stream(string method, byte[] arguments, CancellationToken cancellationToken) => inner.Stream(method, arguments, cancellationToken);
        public bool CanTransferFiles => false;
        public Task<HubFileTransferResult> Upload(Stream source, long length, string remoteFileName, IProgress<HubTransferProgress>? progress, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<HubFileTransferResult> Download(string remoteFileName, Stream destination, IProgress<HubTransferProgress>? progress, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task Close(CancellationToken cancellationToken)
        {
            this.answer.TrySetResult(null);
            return inner.Close(cancellationToken);
        }
    }


    // a host older than pings answers an unknown frame with an error, so a client never pings one that didn't say so -
    // nor over a transport written before them (the interface's defaults)
    [Fact]
    public async Task NoPingsWithoutTheHostSayingSo()
    {
        var old = ProtocolSerializer.ReadHandshakeAck("{\"Accepted\":true,\"FileTransferPsm\":0,\"FileTransferSecure\":false}"u8.ToArray());
        Assert.False(old.Ping);
        Assert.Null(System.Text.Json.JsonSerializer.Deserialize("{\"Accepted\":true,\"Files\":false}", PeerJsonContext.Default.PeerHandshakeReply)!.Ping);

        var client = this.CreateClient();
        await client.ConnectExternal(events => new NoMediaTransport(new MemoryTransport(this.runtime, "wifi-old", events)), new HubHandshakeOptions("Old"));
        Assert.False(client.CanMeasureLatency);
        await Assert.ThrowsAsync<NotSupportedException>(() => client.MeasureLatency(TestContext.Current.CancellationToken));
        Assert.Null(await client.ReadSignalStrength(TestContext.Current.CancellationToken));
    }


    /// <summary>
    /// A transport written before media channels - it relies on the interface's defaults
    /// </summary>
    sealed class NoMediaTransport(MemoryTransport inner) : IHubConnectionTransport
    {
        public Task<HandshakeAck> Handshake(HandshakeInfo info, CancellationToken cancellationToken) => inner.Handshake(info, cancellationToken);
        public Task<ReadOnlyMemory<byte>> Invoke(string method, byte[] arguments, CancellationToken cancellationToken) => inner.Invoke(method, arguments, cancellationToken);
        public IAsyncEnumerable<ReadOnlyMemory<byte>> Stream(string method, byte[] arguments, CancellationToken cancellationToken) => inner.Stream(method, arguments, cancellationToken);
        public bool CanTransferFiles => false;
        public Task<HubFileTransferResult> Upload(Stream source, long length, string remoteFileName, IProgress<HubTransferProgress>? progress, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<HubFileTransferResult> Download(string remoteFileName, Stream destination, IProgress<HubTransferProgress>? progress, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task Close(CancellationToken cancellationToken) => inner.Close(cancellationToken);
    }


    sealed class MemoryTransport(HubRuntime runtime, string connectionId, IHubConnectionTransportEvents events)
        : IHubConnectionTransport, IHubPeerChannel
    {
        public bool ClosedByApp { get; private set; }
        public int MediaOpens { get; private set; }
        public bool CanOpenMediaChannel => true;

        public Task<IHubMediaChannel> OpenMediaChannel(CancellationToken cancellationToken)
        {
            this.MediaOpens++;
            var link = new FakeL2CapLink(0, connectionId, "host");
            var hostEnd = FramedMediaChannel.Over(link.Host.DataReceived, 1024, (b, _) => link.Host.Write(b).ToTask(), link.Host.Dispose);
            var clientEnd = FramedMediaChannel.Over(link.Central.DataReceived, 1024, (b, _) => link.Central.Write(b).ToTask(), link.Central.Dispose);

            if (!((IHubEndpoint)runtime).MediaChannelOpened(connectionId, hostEnd))
            {
                link.Close();
                throw new HubException("Unknown client");
            }
            return Task.FromResult<IHubMediaChannel>(clientEnd);
        }
        public Dictionary<string, string> Files { get; } = new();
        public bool CanTransferFiles => true;


        public async Task<HandshakeAck> Handshake(HandshakeInfo info, CancellationToken cancellationToken)
        {
            var rejection = await runtime.Connect(connectionId, info, this, cancellationToken);
            return new HandshakeAck(rejection == null, rejection, "TestHost", 0, false);
        }


        public async Task<ReadOnlyMemory<byte>> Invoke(string method, byte[] arguments, CancellationToken cancellationToken)
        {
            HubInvocationResult result;
            try
            {
                result = await runtime.Invoke(connectionId, method, arguments, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new HubRemoteException(ex.GetType().Name, ex.Message);
            }

            if (result.AbortRequested)
                _ = runtime.Disconnect(connectionId, new HubDisconnect(HubDisconnectReason.ServerDisconnect, result.AbortReason));

            return result.Result ?? ReadOnlyMemory<byte>.Empty;
        }


        public async IAsyncEnumerable<ReadOnlyMemory<byte>> Stream(string method, byte[] arguments, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var item in runtime.Stream(connectionId, method, arguments, cancellationToken))
                yield return item;
        }


        public async Task<HubFileTransferResult> Upload(Stream source, long length, string remoteFileName, IProgress<HubTransferProgress>? progress, CancellationToken cancellationToken)
        {
            using var reader = new StreamReader(source);
            this.Files[remoteFileName] = await reader.ReadToEndAsync(cancellationToken);
            return new HubFileTransferResult(HubTransferDirection.Upload, remoteFileName, length, TimeSpan.Zero);
        }


        public async Task<HubFileTransferResult> Download(string remoteFileName, Stream destination, IProgress<HubTransferProgress>? progress, CancellationToken cancellationToken)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(this.Files[remoteFileName]);
            await destination.WriteAsync(bytes, cancellationToken);
            return new HubFileTransferResult(HubTransferDirection.Download, remoteFileName, bytes.Length, TimeSpan.Zero);
        }


        public Task Close(CancellationToken cancellationToken)
        {
            this.ClosedByApp = true;
            runtime.Disconnected(connectionId, new HubDisconnect(HubDisconnectReason.ClientDisconnect));
            return Task.CompletedTask;
        }


        public void Lose(string reason) => this.Lose(reason, TimeSpan.Zero);

        // closeAfter: how long the host's side of the drop (which fails the peer's calls) comes before the transport
        // reports the close - real links do it in either order
        public void Lose(string reason, TimeSpan closeAfter)
        {
            var disconnect = new HubDisconnect(HubDisconnectReason.ClientTimeout, reason);
            runtime.Disconnected(connectionId, disconnect);
            if (closeAfter <= TimeSpan.Zero)
            {
                events.Closed(disconnect);
                return;
            }
            _ = Task.Delay(closeAfter).ContinueWith(_ => events.Closed(disconnect), TaskScheduler.Default);
        }


        // ---- host -> client ----

        Task IHubPeerChannel.Push(string eventName, byte[] arguments, CancellationToken cancellationToken)
        {
            events.Pushed(eventName, arguments);
            return Task.CompletedTask;
        }


        Task IHubPeerChannel.Disconnect(HubDisconnect disconnect, CancellationToken cancellationToken)
        {
            events.Closed(disconnect);
            return Task.CompletedTask;
        }

        Task IHubPeerChannel.HostRenamed(string? hostName, CancellationToken cancellationToken)
        {
            events.HostRenamed(hostName);
            return Task.CompletedTask;
        }


        public async Task Rename(string? name, CancellationToken cancellationToken)
        {
            if (await runtime.Rename(connectionId, name, cancellationToken) is { } rejection)
                throw new HubRemoteException(HubRemoteException.RenameRefused, rejection);
        }
    }
}
