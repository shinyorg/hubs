using Microsoft.Extensions.DependencyInjection;
using Shiny.BluetoothLE.Hosting;

namespace Shiny.UniversalHubs.Tests;

/// <summary>
/// The app's acceptor over Bluetooth LE, on both paths a client can take (GATT frames and the L2CAP link): asked at the
/// handshake before the hub hears of the client, with the handshake's properties and what BLE knows of the central
/// </summary>
public class BleAcceptTests : IAsyncLifetime
{
    const string TestChar = "6e400002-b5a3-f393-e0a9-e50e24dcca9e";

    static BleAcceptTests() => Json.AddContext(TestJsonContext.Default);

    readonly FakeHostingManager hosting = new();
    readonly HubProtocolOptions options = new() { RequestTimeout = TimeSpan.FromSeconds(5) };
    readonly BleConnectionTracker tracker = new();
    readonly List<HubAcceptContext> asked = new();
    Func<HubAcceptContext, HubAcceptResult> decide = _ => HubAcceptResult.Accepted;
    ServiceProvider services = null!;
    FakeBlePeripheral peripheral = null!;


    public ValueTask InitializeAsync() => ValueTask.CompletedTask;
    public async ValueTask DisposeAsync() => await this.services.DisposeAsync();


    async Task Start(bool withAcceptor = true)
    {
        this.services = new ServiceCollection()
            .AddSingleton<HubLog>()
            .AddSingleton<IBleHostingManager>(this.hosting)
            .AddUniversalServer(server =>
            {
                server
                    .Configure(o => o.LocalName = "Host")
                    .Protocol(o => o.RequestTimeout = this.options.RequestTimeout)
                    .BluetoothLE(o => o.ClientSweepInterval = TimeSpan.FromMinutes(5))
                    .AddHub<TestHub>(TestChar, hub => hub.UseBluetoothLE(HubProtocolOptions.DefaultServiceUuid, TestChar));

                if (withAcceptor)
                {
                    server.Accept((ctx, _) =>
                    {
                        lock (this.asked)
                            this.asked.Add(ctx);
                        return ValueTask.FromResult(this.decide(ctx));
                    });
                }
            })
            .BuildServiceProvider();

        // Android would say from the device's bond state - here the test does
        this.services.GetRequiredService<BleHostTransport>().ReadBonded = (_, id) => id == "phone-1" ? true : null;
        await this.services.GetRequiredService<UniversalHubHost>().Start();
        this.peripheral = new FakeBlePeripheral(this.hosting, "phone-1", "Host");
    }


    async Task<ITestHub> Connect(bool useLink, Dictionary<string, string>? properties = null)
    {
        var proxy = HubProxyFactories.Create<ITestHub>(new HubClientServices(this.options, new JsonHubSerializer()), TestChar);
        var transport = new BleClientTransport(
            HubProtocolOptions.DefaultServiceUuid,
            TestChar,
            HubProtocolOptions.DefaultServiceUuid,
            new FakeBleManager(),
            this.tracker,
            null,
            new BleClientOptions { L2CapLink = useLink }
        );
        var host = new HubHostInfo("Host", "Host", null).With(typeof(BleClientTransport), new BleHubEndpoint(this.peripheral, "Host", -50), []);
        await transport.Connect(new HubClientContext(proxy, new HubHandshakeOptions("Tester", "1.0", properties) { AutomaticReconnect = false }), host, TestContext.Current.CancellationToken);
        return (ITestHub)(object)proxy;
    }


    IHubContext<TestHub> Hub => this.services.GetRequiredService<IHubContext<TestHub>>();
    HubLog Log => this.services.GetRequiredService<HubLog>();


    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheAcceptorSeesTheHandshakeAndTheCentral(bool useLink)
    {
        this.decide = ctx => HubAcceptResult.Accept(new Dictionary<string, string> { ["device"] = ctx.Properties!["pairing"] });
        await this.Start();
        var client = await this.Connect(useLink, new() { ["pairing"] = "p-42" });

        var ctx = Assert.Single(this.asked);
        Assert.IsType<BleHostTransport>(ctx.Transport);
        Assert.Equal(TestChar, ctx.Hub?.Key);
        Assert.Equal("p-42", ctx.Properties!["pairing"]);

        var ble = ctx.BluetoothLE();
        Assert.NotNull(ble);
        Assert.Equal("phone-1", ble.CentralId);
        Assert.Equal("phone-1", ble.Central?.Uuid);
        Assert.Equal(useLink, ble.L2CapLink);
        Assert.True(ble.Bonded);
        // nothing reports a link's encryption here
        Assert.Null(ble.Encrypted);

        var connected = Assert.Single(this.Hub.ConnectedClients);
        Assert.Equal("p-42", connected.HostProperties["device"]);
        Assert.Equal(new Payload("x", 1), await client.Echo(new Payload("x", 1)));
    }


    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARefusedCentralNeverReachesTheHub(bool useLink)
    {
        this.decide = _ => HubAcceptResult.Reject("Not paired");
        await this.Start();

        var ex = await Assert.ThrowsAnyAsync<HubException>(() => this.Connect(useLink));
        Assert.Contains("Not paired", ex.Message);
        Assert.Empty(this.Hub.ConnectedClients);
        Assert.Empty(this.Log.Entries);
    }


    [Fact]
    public async Task WithoutAnAcceptorBleIsUnchanged()
    {
        await this.Start(withAcceptor: false);
        var client = await this.Connect(useLink: false);

        Assert.Equal(new Payload("x", 1), await client.Echo(new Payload("x", 1)));
        Assert.Empty(Assert.Single(this.Hub.ConnectedClients).HostProperties);
    }
}
