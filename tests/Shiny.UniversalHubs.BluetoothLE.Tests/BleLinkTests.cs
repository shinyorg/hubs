using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Shiny.BluetoothLE;
using Shiny.BluetoothLE.Hosting;

namespace Shiny.UniversalHubs.Tests;

/// <summary>
/// The L2CAP link's framing on its own: logical channels over one byte stream, however the radio cuts it up
/// </summary>
public class BleLinkMuxTests
{
    static readonly int MaxFrame = 128 * 1024;


    static (BleLink Client, List<BleLinkChannel> Accepted, FakeL2CapLink Radio) Pair(int maxDelivery = 7)
    {
        var radio = new FakeL2CapLink(0x80, "central", "host") { MaxDelivery = maxDelivery };
        var accepted = new List<BleLinkChannel>();
        _ = new BleLink("central", radio.Host, MaxFrame, null, ch =>
        {
            lock (accepted)
                accepted.Add(ch);
        });
        var client = new BleLink("host", radio.Central, MaxFrame, null);
        return (client, accepted, radio);
    }


    static async Task WaitFor(Func<bool> condition, int timeoutMs = 3000)
    {
        // the process clock, as Task.Delay keeps - not the wall clock, which jumps ahead when the machine sleeps mid-test
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && waited.ElapsedMilliseconds < timeoutMs)
            await Task.Delay(10);
        Assert.True(condition(), "timed out");
    }


    [Fact]
    public async Task ChannelsCarryTheirOwnMessagesBothWays()
    {
        var (client, accepted, _) = Pair();
        var one = client.Open();
        var two = client.Open();
        await WaitFor(() => accepted.Count == 2);

        var big = new byte[40_000];
        Random.Shared.NextBytes(big);
        await one.Send(new byte[] { 1, 2, 3 }, CancellationToken.None);
        await two.Send(big, CancellationToken.None);
        await accepted[1].Send(new byte[] { 9 }, CancellationToken.None);

        Assert.Equal(new byte[] { 1, 2, 3 }, await accepted[0].Receive(CancellationToken.None));
        Assert.Equal(big, await accepted[1].Receive(CancellationToken.None));
        Assert.Equal(new byte[] { 9 }, await two.Receive(CancellationToken.None));
    }


    [Fact]
    public async Task ClosingAChannelLeavesTheOthers()
    {
        var (client, accepted, radio) = Pair();
        var one = client.Open();
        var two = client.Open();
        await WaitFor(() => accepted.Count == 2);

        await one.Close(CancellationToken.None);
        Assert.Null(await accepted[0].Receive(CancellationToken.None));

        await two.Send(new byte[] { 5 }, CancellationToken.None);
        Assert.Equal(new byte[] { 5 }, await accepted[1].Receive(CancellationToken.None));
        Assert.False(radio.IsClosed);
        Assert.Equal(1, client.ChannelCount);
    }


    [Fact]
    public async Task TheRadioGoingEndsEveryChannel()
    {
        var (client, accepted, radio) = Pair();
        var one = client.Open();
        var ended = 0;
        one.Ended += () => Interlocked.Increment(ref ended);
        await WaitFor(() => accepted.Count == 1);

        radio.Close();
        Assert.Null(await one.Receive(CancellationToken.None));
        Assert.Null(await accepted[0].Receive(CancellationToken.None));
        Assert.Equal(1, ended);
        Assert.True(client.IsClosed);
        await client.Closed.WaitAsync(TimeSpan.FromSeconds(3));
    }


    // a client speaking another version of the link is refused per channel - the host answers Close
    [Fact]
    public async Task AnOpenOfAnotherVersionIsRefused()
    {
        var radio = new FakeL2CapLink(0x80, "central", "host");
        var accepted = 0;
        _ = new BleLink("central", radio.Host, MaxFrame, null, _ => accepted++);
        var replies = new List<byte[]>();
        radio.Central.DataReceived.Subscribe(x =>
        {
            lock (replies)
                replies.Add(x);
        });

        await radio.Central.Write(BleLinkProtocol.Frame(BleLinkFrameKind.Open, 1, [BleLinkProtocol.Version + 1])).ToTask();
        await WaitFor(() =>
        {
            lock (replies)
                return replies.Count > 0;
        });

        Assert.Equal(0, accepted);
        Assert.Equal(BleLinkProtocol.Frame(BleLinkFrameKind.Close, 1, []), replies.SelectMany(x => x).ToArray());
    }


    // a length no frame can have means the stream is garbage - the link closes rather than buffering it
    [Fact]
    public async Task AnImpossibleFrameClosesTheLink()
    {
        var (client, _, radio) = Pair();
        var garbage = new byte[] { 0xFF, 0xFF, 0xFF, 0x7F, 2, 0, 0, 0, 0 };
        await radio.Host.Write(garbage).ToTask();
        await WaitFor(() => client.IsClosed);
    }


    [Fact]
    public void TheLinkRecordRoundTrips()
    {
        Assert.Equal((ushort)0x0081, BleLinkProtocol.DecodeInfo(BleLinkProtocol.EncodeInfo(0x81, true))!.Value.Psm);
        Assert.True(BleLinkProtocol.DecodeInfo(BleLinkProtocol.EncodeInfo(0x81, true))!.Value.Secure);
        Assert.Null(BleLinkProtocol.DecodeInfo(BleLinkProtocol.EncodeInfo(0, false)));      // a host with no link right now
        Assert.Null(BleLinkProtocol.DecodeInfo([BleLinkProtocol.Version + 1, 0x81, 0, 0]));   // another version
        Assert.Null(BleLinkProtocol.DecodeInfo([]));
    }
}


/// <summary>
/// The real BleClientTransport against the real BleHostTransport (FakeHostingManager + FakeBlePeripheral): every hub
/// client on a device on one L2CAP channel, and GATT frames when the link isn't there
/// </summary>
public class BleLinkTests : IAsyncLifetime
{
    const string TestChar = "6e400002-b5a3-f393-e0a9-e50e24dcca9e";
    const string SecondChar = "6e400003-b5a3-f393-e0a9-e50e24dcca9e";

    static BleLinkTests() => Json.AddContext(TestJsonContext.Default);

    readonly FakeHostingManager hosting = new();
    readonly HubProtocolOptions options = new() { RequestTimeout = TimeSpan.FromSeconds(5) };
    readonly BleConnectionTracker tracker = new();
    readonly string files = Path.Combine(Path.GetTempPath(), "uh-ble-link", Guid.NewGuid().ToString("N"));
    ServiceProvider services = null!;
    FakeBlePeripheral peripheral = null!;


    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await this.services.DisposeAsync();
        if (Directory.Exists(this.files))
            Directory.Delete(this.files, true);
    }


    async Task Start(bool link = true, bool media = true)
    {
        Directory.CreateDirectory(this.files);
        this.services = new ServiceCollection()
            .AddSingleton<HubLog>()
            .AddSingleton<IBleHostingManager>(this.hosting)
            .AddUniversalServer(server => server
                .Configure(o =>
                {
                    o.LocalName = "Host";
                    o.EnableFileTransfers(this.files);
                    if (media)
                        o.EnableMediaChannels(64 * 1024);
                })
                .Protocol(o => o.RequestTimeout = this.options.RequestTimeout)
                .BluetoothLE(o =>
                {
                    o.ClientSweepInterval = TimeSpan.FromMinutes(5);
                    o.L2CapLink = link;
                })
                .AddHub<TestHub>(TestChar, hub => hub.UseBluetoothLE(HubProtocolOptions.DefaultServiceUuid, TestChar))
                .AddHub<SecondHub>(SecondChar, hub => hub.UseBluetoothLE(HubProtocolOptions.DefaultServiceUuid, SecondChar))
            )
            .BuildServiceProvider();

        await this.services.GetRequiredService<UniversalHubHost>().Start();
        this.peripheral = new FakeBlePeripheral(this.hosting, "phone-1", "Host");
    }


    async Task<HubProxy> Connect<TContract>(string hubName, string characteristic, bool useLink = true, bool reconnect = false) where TContract : class
    {
        var proxy = HubProxyFactories.Create<TContract>(new HubClientServices(this.options, new JsonHubSerializer()), hubName);
        var transport = new BleClientTransport(
            HubProtocolOptions.DefaultServiceUuid,
            characteristic,
            HubProtocolOptions.DefaultServiceUuid,
            new FakeBleManager(),
            this.tracker,
            null,
            new BleClientOptions { L2CapLink = useLink }
        );
        var host = new HubHostInfo("Host", "Host", null).With(typeof(BleClientTransport), new BleHubEndpoint(this.peripheral, "Host", -50), []);
        await transport.Connect(new HubClientContext(proxy, new HubHandshakeOptions("Tester") { AutomaticReconnect = reconnect }), host, TestContext.Current.CancellationToken);
        return proxy;
    }


    static async Task WaitFor(Func<bool> condition, int timeoutMs = 5000)
    {
        // the process clock, as Task.Delay keeps - not the wall clock, which jumps ahead when the machine sleeps mid-test
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && waited.ElapsedMilliseconds < timeoutMs)
            await Task.Delay(10);
        Assert.True(condition(), "timed out");
    }


    [Fact]
    public async Task EveryHubOnADeviceSharesOneLink()
    {
        await this.Start();
        var chat = await this.Connect<ITestHub>(TestChar, TestChar);
        var game = await this.Connect<ISecondHub>(SecondChar, SecondChar);

        Assert.IsType<PeerHubTransport>(chat.ConnectionTransport);
        Assert.IsType<PeerHubTransport>(game.ConnectionTransport);
        Assert.Single(this.peripheral.Links);

        Assert.Equal("pong", await ((ISecondHub)game).Ping());
        var said = new TaskCompletionSource<string>();
        ((ITestHub)chat).Message += x => said.TrySetResult(x);
        await ((ITestHub)chat).SayToCaller("hi");
        Assert.Equal("hi", await said.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        // the host sees them as Bluetooth clients, with the central behind them
        var hub = this.services.GetRequiredService<IHubContext<TestHub>>();
        var connection = HubConnection.From(Assert.Single(hub.ConnectedClients));
        Assert.IsType<BleHostTransport>(connection.Transport);
        Assert.Equal("phone-1", connection.Peripheral()?.Uuid);

        // one leaving leaves the link to the other; the last one out closes it and lets the device go
        await chat.Disconnect();
        Assert.False(this.peripheral.Links[0].IsClosed);
        Assert.Equal("pong", await ((ISecondHub)game).Ping());
        Assert.Equal(0, this.peripheral.Disconnects);

        await game.Disconnect();
        await WaitFor(() => this.peripheral.Links[0].IsClosed);
        await WaitFor(() => this.peripheral.Disconnects == 1);
    }


    [Fact]
    public async Task LinkCarriesLatencySignalFilesAndMedia()
    {
        await this.Start();
        var client = await this.Connect<ITestHub>(TestChar, TestChar);

        Assert.True(client.CanMeasureLatency);
        Assert.True(await client.MeasureLatency(TestContext.Current.CancellationToken) > TimeSpan.Zero);
        Assert.Equal(-61, await client.ReadSignalStrength(TestContext.Current.CancellationToken));

        var source = Path.Combine(this.files, "source.bin");
        var bytes = new byte[100_000];
        Random.Shared.NextBytes(bytes);
        await File.WriteAllBytesAsync(source, bytes, TestContext.Current.CancellationToken);
        await client.UploadFile(source, "up.bin", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(this.files, "up.bin"), TestContext.Current.CancellationToken));

        var back = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        await client.DownloadFile("up.bin", back, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(back, TestContext.Current.CancellationToken));
        File.Delete(back);

        // media rides the same link - no second L2CAP channel
        var hub = this.services.GetRequiredService<IHubContext<TestHub>>();
        var opened = new TaskCompletionSource<IHubMediaChannel>();
        hub.MediaChannelOpened += (_, e) => opened.TrySetResult(e.Channel);
        var media = await client.OpenMediaChannel(TestContext.Current.CancellationToken);
        var hostEnd = await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await media.Send(new byte[] { 1, 2, 3 }, TestContext.Current.CancellationToken);
        await using var reader = hostEnd.Receive(TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken);
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal(new byte[] { 1, 2, 3 }, reader.Current.ToArray());
        Assert.Single(this.peripheral.Links);
    }


    // a host with the link off (or older) has no PSM in its record - the client uses GATT frames as before
    [Fact]
    public async Task WithoutTheLinkClientsUseGattFrames()
    {
        await this.Start(link: false);
        var client = await this.Connect<ITestHub>(TestChar, TestChar);

        Assert.IsType<FrameClientTransport>(client.ConnectionTransport);
        Assert.Empty(this.peripheral.Links);
        Assert.Equal("Tester", await ((ITestHub)client).WhoAmI());
        Assert.True(client.CanMeasureLatency);
    }


    [Fact]
    public async Task AClientCanStayOnGattFrames()
    {
        await this.Start();
        var client = await this.Connect<ITestHub>(TestChar, TestChar, useLink: false);

        Assert.IsType<FrameClientTransport>(client.ConnectionTransport);
        Assert.Equal("Tester", await ((ITestHub)client).WhoAmI());
    }


    // a device that can't open L2CAP channels falls back to GATT frames on its own
    [Fact]
    public async Task ALinkThatWontOpenFallsBackToGattFrames()
    {
        await this.Start();
        this.peripheral.FailL2Cap = true;
        var client = await this.Connect<ITestHub>(TestChar, TestChar);

        Assert.IsType<FrameClientTransport>(client.ConnectionTransport);
        Assert.Equal("Tester", await ((ITestHub)client).WhoAmI());
    }


    // the radio dropping: the host holds the connection, the client opens a new link and resumes on it
    [Fact]
    public async Task ADroppedLinkResumes()
    {
        await this.Start();
        var client = await this.Connect<ITestHub>(TestChar, TestChar, reconnect: true);
        var hub = this.services.GetRequiredService<IHubContext<TestHub>>();
        var id = Assert.Single(hub.ConnectedClients).Id;

        this.peripheral.Drop();
        await WaitFor(() => client.Status == HubClientStatus.Connected && this.peripheral.Links.Count == 2);

        Assert.Equal("Tester", await ((ITestHub)client).WhoAmI());
        Assert.Equal(id, Assert.Single(hub.ConnectedClients).Id);
    }


    // stopping a hub disconnects its clients on the link and leaves the other hub's
    [Fact]
    public async Task StoppingAHubDisconnectsItsLinkClients()
    {
        await this.Start();
        var chat = await this.Connect<ITestHub>(TestChar, TestChar);
        var game = await this.Connect<ISecondHub>(SecondChar, SecondChar);
        HubDisconnect? why = null;
        chat.Disconnected += (_, x) => Volatile.Write(ref why, x);

        await this.services.GetRequiredService<IUniversalHubHost>().StopHub<TestHub>();
        // the client turns Disconnected, then raises Disconnected once torn down - wait for the event, not the status
        await WaitFor(() => Volatile.Read(ref why) != null);

        Assert.Equal(HubClientStatus.Disconnected, chat.Status);
        Assert.Equal(HubDisconnectReason.ServerShutdown, why?.Reason);
        Assert.Equal("pong", await ((ISecondHub)game).Ping());
    }
}
