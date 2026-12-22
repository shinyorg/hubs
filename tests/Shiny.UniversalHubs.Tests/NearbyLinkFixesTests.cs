using Microsoft.Extensions.DependencyInjection;
using Shiny.Net.HttpServer;
using Shiny.Net.HttpServer.Testing;

namespace Shiny.UniversalHubs.Tests;

/// <summary>
/// NearbyLink's limits and clean-up - oversized messages, unfinished files, abandoned connections, files that never
/// report back, temp files nobody takes, early file updates, and re-advertising without a gap
/// </summary>
public class NearbyLinkFixesTests : IAsyncDisposable
{
    const string ServiceId = "com.shiny.nearbyfixes";
    const string CharacteristicUuid = "6e400002-b5a3-f393-e0a9-e50e24dcca9e";
    const string OtherCharacteristicUuid = "6e400003-b5a3-f393-e0a9-e50e24dcca9e";
    const string MdnsServiceType = "_nbfix._tcp";

    static NearbyLinkFixesTests() => Json.AddContext(TestJsonContext.Default);

    readonly FakeNearbyNetwork network = new();
    TestHttpServer? app;


    public async ValueTask DisposeAsync()
    {
        if (this.app != null)
            await this.app.DisposeAsync();
    }


    static async Task WaitFor(Func<bool> condition, int timeoutMs = 5000)
    {
        for (var i = 0; i < timeoutMs / 20 && !condition(); i++)
            await Task.Delay(20);
        Assert.True(condition(), "condition not met in time");
    }


    /// <summary>
    /// A link that advertises and keeps every channel a client opens
    /// </summary>
    static async Task<(NearbyLink Link, List<Handler> Accepted)> Host(INearbyRadio radio, HubProtocolOptions? protocol = null)
    {
        var link = new NearbyLink(radio, null, protocol);
        var accepted = new List<Handler>();
        await link.Advertise(ServiceId, NearbyStrategy.Cluster, new NearbyEndpointInfo("host", "Host", [1]), connection =>
        {
            var handler = new Handler();
            lock (accepted)
                accepted.Add(handler);
            connection.Start(handler);
        });
        return (link, accepted);
    }


    static async Task<(NearbyLink Link, IPeerConnection Channel, Handler Handler)> Client(INearbyRadio radio, string hostEndpoint)
    {
        var link = new NearbyLink(radio);
        var channel = await link.Connect(hostEndpoint, "Client", TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var handler = new Handler();
        channel.Start(handler);
        return (link, channel, handler);
    }


    // ---- limits ----

    [Fact]
    public async Task AMessageOverTheLimitDropsTheSender()
    {
        var hostRadio = this.network.CreateDevice();
        var (_, accepted) = await Host(hostRadio, new HubProtocolOptions { MaxPayloadSize = 1024 });
        var (_, channel, handler) = await Client(this.network.CreateDevice(), hostRadio.EndpointId);
        await WaitFor(() => { lock (accepted) return accepted.Count == 1; });

        // just under the limit arrives...
        channel.Send(new byte[1024 + NearbyLink.MessageHeadroom]);
        await WaitFor(() => accepted[0].Messages.Count == 1);

        // ...a byte over is an attack: the host hangs up before it has buffered it all
        channel.Send(new byte[1024 + NearbyLink.MessageHeadroom + 1]);
        await WaitFor(() => handler.IsClosed && accepted[0].IsClosed);
        Assert.Empty(this.network.Connections);
        Assert.Single(accepted[0].Messages);
    }


    // an older device may still name a file (the retired frame kind 0x20): it is passed over, and the channel carries on
    [Fact]
    public async Task ARetiredFileFrameIsIgnored()
    {
        var hostRadio = this.network.CreateDevice();
        var clientRadio = this.network.CreateDevice();
        var (_, accepted) = await Host(hostRadio);
        var (_, channel, handler) = await Client(clientRadio, hostRadio.EndpointId);
        await WaitFor(() => { lock (accepted) return accepted.Count == 1; });

        clientRadio.SendBytes(hostRadio.EndpointId, NearbyProtocol.Frame((NearbyFrameKind)0x20, true, 1, new byte[12]));
        channel.Send([42]);

        await WaitFor(() => accepted[0].Messages.Count == 1);
        Assert.Equal([42], accepted[0].Messages[0]);
        Assert.False(handler.IsClosed);
        Assert.Single(this.network.Connections);
    }


    // ---- connections ----

    [Fact]
    public async Task ACanceledConnectHangsUpTheConnectionItAskedFor()
    {
        var hostRadio = new ScriptedRadio(this.network.CreateDevice());
        var clientRadio = new ScriptedRadio(this.network.CreateDevice());
        var hostAccepting = new TaskCompletionSource();
        var hostMayAccept = new TaskCompletionSource();
        var clientAccepted = new TaskCompletionSource();
        hostRadio.BeforeAccept = async () =>
        {
            hostAccepting.TrySetResult();
            await hostMayAccept.Task;
        };
        clientRadio.BeforeAccept = () =>
        {
            clientAccepted.TrySetResult();
            return Task.CompletedTask;
        };

        await Host(hostRadio);
        var link = new NearbyLink(clientRadio);
        using var cts = new CancellationTokenSource();
        var connecting = link.Connect(hostRadio.EndpointId, "Client", TimeSpan.FromSeconds(30), cts.Token);
        await hostAccepting.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await clientAccepted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting);

        // the host accepts late - the connection completes, and the client, wanting it no more, hangs up
        hostMayAccept.TrySetResult();
        await WaitFor(() => this.network.Connections.Count == 0 && hostRadio.Results > 0);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Empty(this.network.Connections);
    }


    // ---- re-advertising ----

    [Fact]
    public async Task ReadvertisingKeepsAcceptingConnections()
    {
        var hostRadio = new ScriptedRadio(this.network.CreateDevice());
        this.app = BuildHost(hostRadio);
        var host = this.app.Services.GetRequiredService<IUniversalHubHost>();
        await host.Start();
        var transport = this.app.Services.GetRequiredService<NearbyHostTransport>();

        // stopping one hub re-advertises the other - hold the radio inside it
        var stopping = new TaskCompletionSource();
        var mayFinish = new TaskCompletionSource();
        hostRadio.OnStopAdvertising = () =>
        {
            stopping.TrySetResult();
            mayFinish.Task.Wait(TimeSpan.FromSeconds(10));
        };
        var stop = Task.Run(() => host.StopHub<OtherHub>(), TestContext.Current.CancellationToken);
        await stopping.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        try
        {
            // a client arriving meanwhile is still let in, and its channel kept
            var (_, _, handler) = await Client(this.network.CreateDevice(), hostRadio.EndpointId);
            await WaitFor(() => ((IPeerHostTransport)transport).Sessions.Any());
            Assert.False(handler.IsClosed);
        }
        finally
        {
            hostRadio.OnStopAdvertising = null;
            mayFinish.TrySetResult();
            await stop;
        }
        Assert.Equal(ServiceId, hostRadio.Inner.AdvertisingService);
    }


    static TestHttpServer BuildHost(INearbyRadio radio)
    {
        var builder = HttpServer.CreateBuilder();
        builder.Options.Port = 0;
        builder.Services.AddSingleton(NoBluetoothHosting.Create());
        builder.Services.AddSingleton(radio);
        builder.Services.AddSingleton<HubLog>();
        builder.Services.AddUniversalServer(server => server
            .Configure(o =>
            {
                o.LocalName = "FixHost";
                o.HostId = "fix-host";
            })
            .Http(o =>
            {
                o.Advertise = false;
                o.ManageHttpServer = false;
            })
            .Nearby(ServiceId)
            .AddHub<TestHub>(CharacteristicUuid, h => h.UseBluetoothLE(HubProtocolOptions.DefaultServiceUuid, CharacteristicUuid).UseHttp(MdnsServiceType).UseNearby())
            .AddHub<OtherHub>(OtherCharacteristicUuid, h => h.UseBluetoothLE(HubProtocolOptions.DefaultServiceUuid, OtherCharacteristicUuid).UseHttp(MdnsServiceType).UseNearby())
        );
        return TestHttpServer.For(builder.Build());
    }


    sealed class Handler : IPeerConnectionHandler
    {
        readonly object gate = new();
        readonly List<byte[]> received = new();
        volatile bool closed;

        public bool IsClosed => this.closed;

        public IReadOnlyList<byte[]> Messages
        {
            get
            {
                lock (this.gate)
                    return this.received.ToList();
            }
        }


        public void Received(ReadOnlyMemory<byte> message)
        {
            lock (this.gate)
                this.received.Add(message.ToArray());
        }

        public void Closed() => this.closed = true;
    }


    /// <summary>
    /// A fake radio with hooks: a slow accept and a stop-advertising that blocks
    /// </summary>
    sealed class ScriptedRadio(FakeNearbyRadio inner) : INearbyRadio, INearbyRadioListener
    {
        INearbyRadioListener listener = null!;
        int results;

        public FakeNearbyRadio Inner => inner;
        public string EndpointId => inner.EndpointId;
        public Func<Task>? BeforeAccept { get; set; }
        public Action? OnStopAdvertising { get; set; }
        public int Results => Volatile.Read(ref this.results);

        public bool IsSupported => true;

        public void Start(INearbyRadioListener listener)
        {
            this.listener = listener;
            inner.Start(this);
        }

        public Task StartAdvertising(string serviceId, byte[] endpointInfo, NearbyStrategy strategy) => inner.StartAdvertising(serviceId, endpointInfo, strategy);

        public void StopAdvertising()
        {
            this.OnStopAdvertising?.Invoke();
            inner.StopAdvertising();
        }

        public Task StartDiscovery(string serviceId, NearbyStrategy strategy) => inner.StartDiscovery(serviceId, strategy);
        public void StopDiscovery() => inner.StopDiscovery();
        public Task RequestConnection(string endpointId, byte[] info) => inner.RequestConnection(endpointId, info);

        public async Task AcceptConnection(string endpointId)
        {
            if (this.BeforeAccept is { } before)
                await before();
            await inner.AcceptConnection(endpointId);
        }

        public void RejectConnection(string endpointId) => inner.RejectConnection(endpointId);
        public void SendBytes(string endpointId, byte[] data) => inner.SendBytes(endpointId, data);


        public void Disconnect(string endpointId) => inner.Disconnect(endpointId);

        // what the fake network reports, passed on
        public void EndpointFound(string endpointId, byte[] info) => this.listener.EndpointFound(endpointId, info);
        public void EndpointLost(string endpointId) => this.listener.EndpointLost(endpointId);
        public void ConnectionInitiated(string endpointId, byte[] info, bool incoming, string? authenticationDigits = null, byte[]? rawAuthenticationToken = null)
            => this.listener.ConnectionInitiated(endpointId, info, incoming, authenticationDigits, rawAuthenticationToken);

        public void ConnectionResult(string endpointId, bool connected, string? error)
        {
            Interlocked.Increment(ref this.results);
            this.listener.ConnectionResult(endpointId, connected, error);
        }

        public void Disconnected(string endpointId) => this.listener.Disconnected(endpointId);
        public void BytesReceived(string endpointId, byte[] data) => this.listener.BytesReceived(endpointId, data);
    }
}
