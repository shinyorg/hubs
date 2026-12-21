using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.WebSockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs.Tests;

[UniversalHubContract]
public interface ILimitedHub
{
    Task<int> Hold(int id);
    Task Throw(bool forTheClient);
    IAsyncEnumerable<int> HoldStream(int id);
}


public sealed class LimitedState
{
    readonly ConcurrentDictionary<int, TaskCompletionSource> gates = new();
    int running;

    public ConcurrentQueue<int> Started { get; } = new();
    public int MostAtOnce { get; private set; }

    public async Task Run(int id)
    {
        this.Started.Enqueue(id);
        lock (this.gates)
            this.MostAtOnce = Math.Max(this.MostAtOnce, ++this.running);
        try
        {
            await this.Gate(id).Task;
        }
        finally
        {
            lock (this.gates)
                this.running--;
        }
    }

    public void Release(int id) => this.Gate(id).TrySetResult();
    TaskCompletionSource Gate(int id) => this.gates.GetOrAdd(id, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
}


public class LimitedHub(LimitedState state) : UniversalHub<ILimitedHub>
{
    public async Task<int> Hold(int id)
    {
        await state.Run(id);
        return id;
    }

    public Task Throw(bool forTheClient) => throw (forTheClient ? new HubException("You can't") : new IOException("/Users/secret/data.db is locked"));

    public async IAsyncEnumerable<int> HoldStream(int id)
    {
        yield return id;
        await state.Run(id);
    }
}


/// <summary>
/// What one client, or one stranger, can do to a host: concurrent calls, error details, browser origins, connections that
/// never hand-shake, and the metrics that show it - over real loopback sockets
/// </summary>
public class HubLimitsTests : IAsyncLifetime
{
    static HubLimitsTests() => Json.AddContext(TestJsonContext.Default);

    readonly LogSink log = new();
    readonly List<ServiceProvider> containers = new();


    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var container in Enumerable.Reverse(this.containers))
            await container.DisposeAsync();
    }


    async Task<(Uri Url, LimitedState State)> Host(
        Action<UniversalHubBuilder>? hub = null,
        Action<UniversalServerOptions>? server = null,
        Action<HttpTransportOptions>? http = null
    )
    {
        var state = new LimitedState();
        var services = new ServiceCollection()
            .AddLogging(x => x.AddProvider(this.log))
            .AddSingleton(state)
            .AddUniversalServer(s => s
                .Configure(o => server?.Invoke(o))
                .HttpServer(x =>
                {
                    x.Options.Address = IPAddress.Loopback;
                    x.Options.Port = 0;
                })
                .Http(o =>
                {
                    o.Advertise = false;
                    http?.Invoke(o);
                })
                .AddHub<LimitedHub>("limited", h =>
                {
                    h.UseHttp(serverSentEvents: true);
                    hub?.Invoke(h);
                }))
            .BuildServiceProvider();
        this.containers.Add(services);
        await services.GetRequiredService<IUniversalHubHost>().Start(TestContext.Current.CancellationToken);
        return (new Uri(services.GetRequiredService<HttpHostTransport>().ListenUrls[0]), state);
    }


    async Task<ILimitedHub> Connect(Uri url)
    {
        var services = new ServiceCollection().AddLogging().AddUniversalHubClient<ILimitedHub>("limited", o => o.UseHttp()).BuildServiceProvider();
        this.containers.Add(services);
        var client = services.GetRequiredService<IUniversalHubClient<ILimitedHub>>();
        await client.Connect(HttpHubHost.FromUrl(url), new HubConnectOptions("Tester"), TestContext.Current.CancellationToken);
        return client.Hub;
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


    [Fact]
    public async Task CallsPastTheLimitWaitAndThenAreRefused()
    {
        var (url, state) = await this.Host(h => h.MaxConcurrentCalls(2, waiting: 1));
        var hub = await this.Connect(url);

        var first = hub.Hold(1);
        var second = hub.Hold(2);
        await WaitFor(() => state.Started.Count == 2);
        var waiting = hub.Hold(3);
        var refused = await Assert.ThrowsAsync<HubRemoteException>(() => hub.Hold(4));
        Assert.Equal(HubRemoteException.TooManyCalls, refused.RemoteErrorType);
        Assert.Equal([1, 2], state.Started.Order());

        state.Release(1);
        Assert.Equal(1, await first);
        await WaitFor(() => state.Started.Contains(3));
        state.Release(2);
        state.Release(3);
        Assert.Equal(2, await second);
        Assert.Equal(3, await waiting);
        Assert.Equal(2, state.MostAtOnce);

        // the places are free again
        state.Release(5);
        Assert.Equal(5, await hub.Hold(5));
    }


    [Fact]
    public async Task CallsInOrderRunOneAtATimeInTheOrderSent()
    {
        var (url, state) = await this.Host(h => h.CallsInOrder());
        var hub = await this.Connect(url);
        for (var i = 0; i < 40; i++)
            state.Release(i);

        await Task.WhenAll(Enumerable.Range(0, 40).Select(hub.Hold));

        Assert.Equal(Enumerable.Range(0, 40), state.Started);
        Assert.Equal(1, state.MostAtOnce);
    }


    [Fact]
    public async Task StreamsDontUseUpTheCallLimit()
    {
        var (url, state) = await this.Host(h => h.MaxConcurrentCalls(1, waiting: 0).MaxConcurrentStreams(1));
        var hub = await this.Connect(url);

        await using var stream = hub.HoldStream(1).GetAsyncEnumerator(TestContext.Current.CancellationToken);
        Assert.True(await stream.MoveNextAsync());
        await WaitFor(() => state.Started.Count == 1);

        state.Release(2);
        Assert.Equal(2, await hub.Hold(2));

        await using var another = hub.HoldStream(3).GetAsyncEnumerator(TestContext.Current.CancellationToken);
        var refused = await Assert.ThrowsAsync<HubRemoteException>(async () => await another.MoveNextAsync());
        Assert.Equal(HubRemoteException.TooManyCalls, refused.RemoteErrorType);
        state.Release(1);
    }


    [Fact]
    public async Task ACancelledCallGivesUpItsPlaceInLine()
    {
        var gate = new CallGate(1, 1);
        var running = gate.Queue();
        var gone = gate.Queue();
        Assert.False(gone.Ready.IsCompleted);
        gone.Dispose();

        var next = gate.Queue();
        running.Dispose();
        await next.Ready;
        gone.Dispose();
        running.Dispose();

        // disposing twice freed nothing it didn't hold
        Assert.False(gate.Queue().Ready.IsCompleted);
    }


    [Fact]
    public async Task OnlyAHubExceptionsMessageReachesTheClient()
    {
        var (url, _) = await this.Host();
        var hub = await this.Connect(url);

        var meant = await Assert.ThrowsAsync<HubRemoteException>(() => hub.Throw(true));
        Assert.Equal("You can't", meant.Message);

        var hidden = await Assert.ThrowsAsync<HubRemoteException>(() => hub.Throw(false));
        Assert.Equal(HubRemoteException.CallFailed, hidden.RemoteErrorType);
        Assert.DoesNotContain("secret", hidden.Message);

        // the id leads to the real error
        var id = hidden.Message.Split("error ")[1].TrimEnd(')');
        Assert.Contains(this.log.Entries, x => x.Message.Contains(id) && x.Error is IOException);
    }


    [Fact]
    public async Task DetailedErrorsSendsEverything()
    {
        var (url, _) = await this.Host(h => h.DetailedErrors());
        var hub = await this.Connect(url);
        var ex = await Assert.ThrowsAsync<HubRemoteException>(() => hub.Throw(false));
        Assert.Equal(nameof(IOException), ex.RemoteErrorType);
        Assert.Contains("data.db", ex.Message);
    }


    [Fact]
    public async Task AnOpenHubWarnsOnceUnlessItSaysSo()
    {
        await this.Host();
        Assert.Single(this.log.Entries, x => x.Message.Contains("AllowAnyone"));

        this.log.Entries.Clear();
        await this.Host(h => h.AllowAnyone());
        await this.Host(h => h.ValidateClient(_ => null));
        Assert.DoesNotContain(this.log.Entries, x => x.Message.Contains("AllowAnyone"));
    }


    [Fact]
    public async Task AWebPageFromElsewhereIsRefusedOnEveryRoute()
    {
        var (url, _) = await this.Host(http: o => o.AllowedOrigins("https://app.example.com"));
        var own = url.GetLeftPart(UriPartial.Authority);

        Assert.True(await this.Opens(url, null));
        Assert.True(await this.Opens(url, own));
        Assert.True(await this.Opens(url, "https://app.example.com"));
        Assert.False(await this.Opens(url, "https://evil.example.com"));
        Assert.False(await this.Opens(url, "null"));

        using var http = new HttpClient();
        foreach (var (method, path) in new[] { (HttpMethod.Get, "sse"), (HttpMethod.Post, "sse/x"), (HttpMethod.Delete, "sse/x") })
        {
            var request = new HttpRequestMessage(method, new Uri(url, $"{UniversalHubProtocol.HubPath(new HttpTransportOptions().BasePath, "limited")}/{path}"));
            request.Headers.Add("Origin", "https://evil.example.com");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
    }


    [Theory]
    [InlineData("http://192.168.1.20:5000", "192.168.1.20:5000", false, true)]
    [InlineData("http://[fe80::1]:5000", "[fe80::1]:5000", false, true)]
    [InlineData("http://phone.local:5000", "phone.local:5000", false, true)]
    [InlineData("http://phone:5000", "phone:5000", false, true)]
    [InlineData("http://192.168.1.20:5000", "192.168.1.20:6000", false, false)]
    [InlineData("http://attacker.com:5000", "attacker.com:5000", false, false)] // DNS rebinding: a public name pointed here
    [InlineData("https://hub.trycloudflare.com", "hub.trycloudflare.com", true, true)] // a tunnel's own name
    [InlineData("not an origin", "phone", false, false)]
    public void SameOriginMeansThisServerAndNotJustTheSameName(string origin, string host, bool isPrivate, bool allowed)
        => Assert.Equal(allowed, HttpOrigins.IsAllowed(new HttpTransportOptions(), origin, host, isPrivate));


    [Fact]
    public void AnOriginIsASchemeHostAndPort()
    {
        Assert.Throws<ArgumentException>(() => new HttpTransportOptions().AllowedOrigins("app.example.com"));
        Assert.Throws<ArgumentException>(() => new HttpTransportOptions().AllowedOrigins("https://app.example.com/page"));
        Assert.True(HttpOrigins.IsAllowed(new HttpTransportOptions().AllowAnyOrigin(), "https://evil.example.com", "phone", false));
    }


    [Fact]
    public async Task AConnectionThatNeverHandshakesIsDropped()
    {
        var (url, _) = await this.Host(server: o => o.HandshakeTimeout = TimeSpan.FromMilliseconds(300));
        var hub = await this.Connect(url);
        using var idle = await this.Open(url, null);
        await Closed(idle);

        // one that did is left alone
        await Assert.ThrowsAsync<HubRemoteException>(() => hub.Throw(true));
    }


    [Fact]
    public async Task IdleConnectionsCantKeepClientsOut()
    {
        var (url, _) = await this.Host(server: o => o.MaxPendingHandshakes = 3);
        var idle = new List<ClientWebSocket>();
        for (var i = 0; i < 5; i++)
            idle.Add(await this.Open(url, null));

        // two went, and there is still room for a real client
        var closing = idle.Select(Closed).ToList();
        await WaitFor(() => closing.Count(x => x.IsCompletedSuccessfully) == 2);
        await Assert.ThrowsAsync<HubRemoteException>(async () => await (await this.Connect(url)).Throw(true));
        foreach (var socket in idle)
            socket.Dispose();
        await Task.WhenAll(closing).ContinueWith(_ => { }, TaskScheduler.Default);
    }


    [Fact]
    public async Task MetricsNameTheHubMethodAndTransportAndNobodyElse()
    {
        var seen = new ConcurrentQueue<(string Name, Dictionary<string, object?> Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == HubDiagnostics.Name)
                l.EnableMeasurementEvents(instrument);
        };
        void Record<T>(Instrument instrument, T value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
            => seen.Enqueue((instrument.Name, tags.ToArray().ToDictionary(x => x.Key, x => x.Value)));
        listener.SetMeasurementEventCallback<double>(Record);
        listener.SetMeasurementEventCallback<long>(Record);
        listener.SetMeasurementEventCallback<int>(Record);
        listener.Start();

        var (url, state) = await this.Host();
        var hub = await this.Connect(url);
        state.Release(1);
        await hub.Hold(1);
        await Assert.ThrowsAsync<HubRemoteException>(() => hub.Throw(false));
        listener.RecordObservableInstruments();

        bool Call(string method, string? error) => seen.Any(x => x.Name == "shiny.hubs.call.duration"
            && x.Tags["hub"] as string == nameof(LimitedHub)
            && x.Tags["method"] as string == method
            && x.Tags["transport"] as string == "HTTP"
            && x.Tags.GetValueOrDefault("error.type") as string == error);
        await WaitFor(() => Call("Hold", null) && Call("Throw", nameof(IOException)));
        Assert.Contains(seen, x => x.Name == "shiny.hubs.connections" && x.Tags["hub"] as string == nameof(LimitedHub));
        Assert.Contains(seen, x => x.Name == "shiny.hubs.io");
        Assert.All(seen, x => Assert.Subset(new HashSet<string> { "hub", "method", "transport", "stream", "direction", "error.type" }, x.Tags.Keys.ToHashSet()));
    }


    async Task<bool> Opens(Uri url, string? origin)
    {
        try
        {
            using var socket = await this.Open(url, origin);
            return true;
        }
        catch (WebSocketException)
        {
            return false;
        }
    }


    async Task<ClientWebSocket> Open(Uri url, string? origin)
    {
        var socket = new ClientWebSocket();
        if (origin != null)
            socket.Options.SetRequestHeader("Origin", origin);
        var path = UniversalHubProtocol.HubPath(new HttpTransportOptions().BasePath, "limited");
        await socket.ConnectAsync(new UriBuilder(url) { Scheme = "ws", Path = path }.Uri, TestContext.Current.CancellationToken);
        return socket;
    }


    static async Task Closed(ClientWebSocket socket)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var result = await socket.ReceiveAsync(new byte[64], timeout.Token);
        Assert.Equal(WebSocketMessageType.Close, result.MessageType);
    }


    sealed class LogSink : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<(string Message, Exception? Error)> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (this.IsEnabled(logLevel))
                this.Entries.Enqueue((formatter(state, exception), exception));
        }
        public void Dispose() { }
    }
}
