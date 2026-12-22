using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs.Tests;

[UniversalHubContract]
public interface IDeliveryHub
{
    void Fire(int number);
    void FireLater(int number);
    void Break(string message);
    void Leave();

    [HubDelivery(HubDelivery.Latest)]
    void Steer(int number);

    Task<int[]> Fired();

    event Action<string> Said;

    [HubDelivery(HubDelivery.Latest)]
    event Action<int> World;
}


public sealed class DeliveryState
{
    public ConcurrentQueue<int> Fired { get; } = new();
    public ConcurrentQueue<int> Steered { get; } = new();
}


public class DeliveryHub(DeliveryState state) : UniversalHub<IDeliveryHub>
{
    public void Fire(int number) => state.Fired.Enqueue(number);

    // a one-way call that takes its time is a Task here, not async void
    public async Task FireLater(int number)
    {
        await Task.Yield();
        state.Fired.Enqueue(number);
    }

    public void Break(string message) => throw new InvalidOperationException(message);
    public void Leave() => this.Context.Abort("bye");
    public void Steer(int number) => state.Steered.Enqueue(number);
    public Task<int[]> Fired() => Task.FromResult(state.Fired.ToArray());
}


/// <summary>
/// One-way calls, latest-only state, and what happens to a client that can't keep up - over real loopback sockets
/// </summary>
public class DeliveryTests : IAsyncLifetime
{
    static DeliveryTests() => Json.AddContext(TestJsonContext.Default);

    readonly LogSink log = new();
    readonly List<ServiceProvider> containers = new();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var container in Enumerable.Reverse(this.containers))
            await container.DisposeAsync();
    }


    async Task<(IServiceProvider Services, DeliveryState State, IUniversalHubClient<IDeliveryHub> Client)> Start(
        Action<UniversalHubBuilder>? hub = null,
        Action<UniversalServerOptions>? server = null,
        bool serverSentEvents = false
    )
    {
        var host = new ServiceCollection()
            .AddLogging(x => x.AddProvider(this.log))
            .AddSingleton<DeliveryState>()
            .AddUniversalServer(s => s
                .Configure(o => server?.Invoke(o))
                .HttpServer(x =>
                {
                    x.Options.Address = IPAddress.Loopback;
                    x.Options.Port = 0;
                })
                .Http(o => o.Advertise = false)
                .AddHub<DeliveryHub>("delivery", h =>
                {
                    h.UseHttp(serverSentEvents: true);
                    hub?.Invoke(h);
                }))
            .BuildServiceProvider();
        this.containers.Add(host);
        await host.GetRequiredService<IUniversalHubHost>().Start(TestContext.Current.CancellationToken);

        var services = new ServiceCollection()
            .AddLogging()
            .AddUniversalHubClient<IDeliveryHub>("delivery", o => _ = serverSentEvents ? o.UseHttpSse() : o.UseHttp())
            .BuildServiceProvider();
        this.containers.Add(services);
        var client = services.GetRequiredService<IUniversalHubClient<IDeliveryHub>>();
        var url = new Uri(host.GetRequiredService<HttpHostTransport>().ListenUrls[0]);
        await client.Connect(HttpHubHost.FromUrl(url), new HubConnectOptions("Tester"), TestContext.Current.CancellationToken);
        return (host, host.GetRequiredService<DeliveryState>(), client);
    }


    static async Task WaitFor(Func<bool> condition)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "Timed out waiting");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }


    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OneWayCallsRunAndNobodyWaits(bool serverSentEvents)
    {
        var (_, state, client) = await this.Start(serverSentEvents: serverSentEvents);
        for (var i = 0; i < 20; i++)
            client.Hub.Fire(i);
        client.Hub.FireLater(20);

        await WaitFor(() => state.Fired.Count == 21);
        Assert.Equal(Enumerable.Range(0, 20), state.Fired.Take(20));

        // an answered call is behind the ones before it
        client.Hub.Fire(21);
        Assert.Contains(21, await client.Hub.Fired());
    }


    [Fact]
    public async Task AFailedOneWayCallIsLoggedOnTheHostAndTheConnectionCarriesOn()
    {
        var (_, _, client) = await this.Start();
        client.Hub.Break("the wheel came off");

        await WaitFor(() => this.log.Entries.Any(x => x.Error?.Message == "the wheel came off"));
        client.Hub.Fire(1);
        var fired = await client.Hub.Fired();
        Assert.Equal([1], fired);
        Assert.Equal(HubClientStatus.Connected, client.Status);
    }


    [Fact]
    public async Task AOneWayCallCanEndTheConnection()
    {
        var (_, _, client) = await this.Start();
        var ended = new TaskCompletionSource<HubDisconnect>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Disconnected += (_, x) => ended.TrySetResult(x);
        client.Hub.Leave();

        var disconnect = await ended.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal((HubDisconnectReason.ServerDisconnect, "bye"), (disconnect.Reason, disconnect.Message));
    }


    [Fact]
    public async Task WithoutALinkStateIsDroppedAndEverythingElseSaysSo()
    {
        var (_, state, client) = await this.Start();
        await client.Disconnect();

        client.Hub.Steer(1);
        Assert.Throws<HubDisconnectedException>(() => client.Hub.Fire(1));
        Assert.Empty(state.Steered);
    }


    [Fact]
    public async Task MessagesPastTheRateAreDroppedOrRefused()
    {
        var (_, state, client) = await this.Start(h => h.MaxMessagesPerSecond(20));
        // a token comes back every 50 ms: on a busy machine the call after a burst can find one, so burst again
        HubRemoteException? refused = null;
        var bursts = 0;
        while (refused == null && bursts < 5)
        {
            bursts++;
            for (var i = 0; i < 200; i++)
                client.Hub.Fire(i);
            refused = await Record.ExceptionAsync(client.Hub.Fired) as HubRemoteException;
        }

        Assert.NotNull(refused);
        Assert.Equal(HubRemoteException.TooManyCalls, refused.RemoteErrorType);
        Assert.InRange(state.Fired.Count, 20, 100 * bursts);

        // and the allowance comes back
        await WaitFor(() => Task.Run(client.Hub.Fired).ContinueWith(x => x.IsCompletedSuccessfully).Result);
    }


    [Fact]
    public async Task AClientTooFarBehindIsToldWhyAndLetGo()
    {
        var (services, _, client) = await this.Start(server: o => o.MaxQueuedBytes = 64 * 1024);
        var ended = new TaskCompletionSource<HubDisconnect>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Disconnected += (_, x) => ended.TrySetResult(x);
        var push = services.GetRequiredService<IHubContext<DeliveryHub>>().Clients.All;

        // far more at once than a link can take
        var large = new string('x', 60 * 1024);
        await Task.WhenAll(Enumerable.Range(0, 200).Select(_ => Task.Run(() => push.Said(large))));

        var disconnect = await ended.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(HubDisconnectReason.TooSlow, disconnect.Reason);
        await WaitFor(() => services.GetRequiredService<IHubContext<DeliveryHub>>().ConnectedClients.Count == 0);
    }


    [Fact]
    public async Task ANewerStateLeftWithAPushThatGaveUpStillArrives()
    {
        var (services, _, client) = await this.Start();
        var seen = new ConcurrentQueue<int>();
        client.Hub.World += seen.Enqueue;
        var runtime = (HubRuntime)services.GetRequiredService<IHubContext<DeliveryHub>>().TransportEndpoint;
        var peer = runtime.ReadyPeers.Single();
        Task Push(int value, CancellationToken cancellationToken) => runtime.Push(
            nameof(IDeliveryHub.World),
            new HubArgumentWriter(new JsonHubSerializer()).Write(value),
            new HubMessageDelivery(HubDelivery.Latest),
            [peer],
            cancellationToken
        );

        // the link is busy: the first waits its turn, and the second leaves its value with it and returns
        await peer.SendLock.WaitAsync(TestContext.Current.CancellationToken);
        using var givesUp = new CancellationTokenSource();
        var first = Push(1, givesUp.Token);
        Assert.False(first.IsCompleted);
        Assert.True(Push(2, CancellationToken.None).IsCompletedSuccessfully);

        givesUp.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        peer.SendLock.Release();

        await WaitFor(() => seen.Contains(2));
        Assert.DoesNotContain(1, seen);
    }


    [Fact]
    public async Task AQuietStateStillArrives()
    {
        var (services, _, client) = await this.Start();
        var seen = new ConcurrentQueue<int>();
        client.Hub.World += seen.Enqueue;
        var push = services.GetRequiredService<IHubContext<DeliveryHub>>().Clients.All;
        for (var i = 1; i <= 500; i++)
            await push.World(i);

        await WaitFor(() => seen.LastOrDefault() == 500);
        Assert.Equal(seen.Order(), seen);
    }


    [Fact]
    public async Task APingTellsTheHostsClock()
    {
        var (_, _, client) = await this.Start();
        var proxy = (IHubConnection)client.Hub;
        var link = ((HubProxy)proxy).ConnectionTransport!;
        var first = await link.Ping(TestContext.Current.CancellationToken);
        var second = await link.Ping(TestContext.Current.CancellationToken);
        Assert.NotNull(first);
        Assert.InRange((second - first)!.Value, TimeSpan.Zero, TimeSpan.FromSeconds(10));
    }
}
