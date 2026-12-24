using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs.Tests;

/// <summary>
/// A link that dies without a word is noticed (HttpClientTransportOptions.KeepAliveTimeout), and a client that lost its
/// connection for good connects again (UniversalHubClientOptions.KeepConnected) - over a real loopback socket
/// </summary>
public class KeepConnectedTests : IAsyncLifetime
{
    static KeepConnectedTests()
    {
        Json.AddContext(TestJsonContext.Default);
        KeepConnectedDelays.First = TimeSpan.FromMilliseconds(50);
        KeepConnectedDelays.Max = TimeSpan.FromMilliseconds(200);
    }

    readonly Lines lines = new();
    readonly List<ServiceProvider> containers = new();
    readonly List<DroppingRelay> relays = new();

    static CancellationToken Token => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var container in Enumerable.Reverse(this.containers))
            await container.DisposeAsync();
        foreach (var relay in this.relays)
            relay.Dispose();
    }


    // ---- keep-alive ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALinkGoneSilentIsGivenUp(bool serverSentEvents)
    {
        var (_, _, url) = await this.Host();
        var relay = this.Relay(url);
        var client = await this.Connect(relay.Url, serverSentEvents, keepAlive: TimeSpan.FromMilliseconds(300));
        Assert.Equal("hi", (await client.Hub.Echo(new Payload("hi", 1))).Text);

        // nothing is closed: only the missing answers show the host is gone
        relay.Stall();
        await WaitFor(() => client.Status != HubClientStatus.Connected);
    }


    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnIdleLinkThatAnswersStaysConnected(bool serverSentEvents)
    {
        // the host's own heartbeat (15 seconds) is far longer than this: only the answers to the client's probes count
        var (_, _, url) = await this.Host();
        var client = await this.Connect(url, serverSentEvents, keepAlive: TimeSpan.FromMilliseconds(200));
        var changes = new ConcurrentQueue<HubClientStatus>();
        client.StatusChanged += (_, x) => changes.Enqueue(x.Status);

        // several intervals and timeouts with nothing to say
        await Task.Delay(1500, Token);
        Assert.Empty(changes);
        Assert.Equal("still", (await client.Hub.Echo(new Payload("still", 1))).Text);
    }


    [Fact]
    public void KeepAliveSettingsMustBePositive()
    {
        var services = new ServiceCollection();
        Assert.Throws<ArgumentException>(() => services.AddUniversalHubClient<ITestHub>("test", o => o.UseHttp(configure: h => h.KeepAliveTimeout = TimeSpan.Zero)));
        Assert.Throws<ArgumentException>(() => services.AddUniversalHubClient<ITestHub>("test", o => o.UseHttp(configure: h => h.KeepAliveInterval = TimeSpan.FromSeconds(-1))));
        Assert.Throws<ArgumentException>(() => services.AddUniversalHubClient<ITestHub>("test", o => o.UseHttpSse(configure: h => h.KeepAliveTimeout = TimeSpan.MaxValue)));
        services.AddUniversalHubClient<ITestHub>("test", o => o.UseHttp(configure: h => h.KeepAliveTimeout = Timeout.InfiniteTimeSpan));
    }


    // ---- KeepConnected ----

    // the host came back as a new process: the resume is refused, and the client connects again as a new connection
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AClientWhoseHostRestartedConnectsAgain(bool serverSentEvents)
    {
        var (_, _, first) = await this.Host();
        var relay = this.Relay(first);
        var client = await this.Connect(relay.Url, serverSentEvents, keepConnected: true);
        var connected = 0;
        var statuses = new ConcurrentQueue<HubClientStatus>();
        client.Connected += (_, _) => Interlocked.Increment(ref connected);
        client.StatusChanged += (_, x) => statuses.Enqueue(x.Status);
        var before = await client.Hub.MyConnection();

        var (_, log, second) = await this.Host();
        relay.Retarget(second);
        relay.Drop();

        await WaitFor(() => Volatile.Read(ref connected) == 1 && client.Status == HubClientStatus.Connected);
        Assert.NotEqual(before, await client.Hub.MyConnection());
        Assert.Contains("connected:Tester", log.Entries);
        Assert.Contains(HubClientStatus.Reconnecting, statuses);
        Assert.Contains(HubClientStatus.Disconnected, statuses);
    }


    [Fact]
    public async Task WithoutKeepConnectedAClientWhoseHostRestartedStaysDisconnected()
    {
        var (_, _, first) = await this.Host();
        var relay = this.Relay(first);
        var client = await this.Connect(relay.Url, keepConnected: false);
        var (_, log, second) = await this.Host();
        relay.Retarget(second);
        relay.Drop();

        await WaitFor(() => client.Status == HubClientStatus.Disconnected);
        await Task.Delay(500, Token);
        Assert.Equal(HubClientStatus.Disconnected, client.Status);
        Assert.DoesNotContain("connected:Tester", log.Entries);
    }


    // the host stopped: the client keeps trying until the app says stop
    [Fact]
    public async Task DisconnectStopsTheTries()
    {
        var (host, _, url) = await this.Host();
        var client = await this.Connect(url, keepConnected: true);
        // a goodbye, then the port closes: no resume, and every try is refused until the app stops them
        await host.GetRequiredService<IUniversalHubHost>().Stop();
        await host.DisposeAsync();
        await WaitFor(() => this.lines.Count("again (try 2)") > 0);

        await client.Disconnect();
        var tries = this.lines.Count("again (try");
        await Task.Delay(600, Token);
        Assert.Equal(tries, this.lines.Count("again (try"));
        Assert.Equal(HubClientStatus.Disconnected, client.Status);
    }


    // the hub stopped with a goodbye and started again in the same process: refused while it was down, then taken
    [Fact]
    public async Task AClientWhoseHubStoppedAndStartedConnectsAgain()
    {
        // stopping the hubs stops the HttpServer this one manages: it has to come back on the same port
        var (host, log, url) = await this.Host(FreePort());
        var client = await this.Connect(url, keepConnected: true);
        var hubs = host.GetRequiredService<IUniversalHubHost>();
        await hubs.Stop();
        await WaitFor(() => this.lines.Count("again (try 2)") > 0);
        Assert.Equal(HubClientStatus.Disconnected, client.Status);

        await hubs.Start(Token);
        await WaitFor(() => client.Status == HubClientStatus.Connected);
        Assert.Equal(2, log.Entries.Count(x => x == "connected:Tester"));
        Assert.Equal("back", (await client.Hub.Echo(new Payload("back", 1))).Text);
    }


    [Fact]
    public async Task AClientTheHostLetGoIsNotConnectedAgain()
    {
        var (_, log, url) = await this.Host();
        var client = await this.Connect(url, keepConnected: true);
        HubDisconnect? why = null;
        client.Disconnected += (_, x) => why = x;
        await client.Hub.Kick("out");

        await WaitFor(() => why != null);
        Assert.Equal(HubDisconnectReason.ServerDisconnect, why!.Reason);
        await Task.Delay(500, Token);
        Assert.Equal(HubClientStatus.Disconnected, client.Status);
        Assert.Single(log.Entries, x => x == "connected:Tester");
    }


    [Fact]
    public async Task ConnectingWhileConnectingAgainStopsTheTries()
    {
        var (host, _, url) = await this.Host();
        var client = await this.Connect(url, keepConnected: true);
        // a goodbye, then the port closes: no resume, and every try is refused until the app stops them
        await host.GetRequiredService<IUniversalHubHost>().Stop();
        await host.DisposeAsync();
        await WaitFor(() => this.lines.Count("again (try 1)") > 0);

        // the app's own connect, to another host: the tries for the old one end, and the new one is what is kept
        var (_, log, other) = await this.Host();
        await WaitFor(() => client.Status == HubClientStatus.Disconnected);
        await client.Connect(HttpHubHost.FromUrl(other), new HubConnectOptions("Tester"), Token);
        var tries = this.lines.Count("again (try");
        await Task.Delay(600, Token);
        Assert.Equal(tries, this.lines.Count("again (try"));
        Assert.Equal(HubClientStatus.Connected, client.Status);
        Assert.Contains("connected:Tester", log.Entries);
    }


    // a Connect refused for being already connected changes nothing about whom the client gets back to
    [Fact]
    public async Task ARefusedConnectKeepsTheHostItWasConnectedTo()
    {
        var (first, _, url) = await this.Host();
        var (_, other, otherUrl) = await this.Host();
        var client = await this.Connect(url, keepConnected: true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.Connect(HttpHubHost.FromUrl(otherUrl), new HubConnectOptions("Tester"), Token));
        Assert.Equal(HubClientStatus.Connected, client.Status);

        await first.GetRequiredService<IUniversalHubHost>().Stop();
        await WaitFor(() => this.lines.Count("again (try 2)") > 0);
        Assert.DoesNotContain("connected:Tester", other.Entries);
        await client.Disconnect();
    }


    // the app connects somewhere else from StatusChanged, and that fails: nothing is kept, so nothing is tried
    [Fact]
    public async Task AFailedConnectFromStatusChangedStartsNoTries()
    {
        var (host, _, url) = await this.Host();
        var client = await this.Connect(url, keepConnected: true);
        var nowhere = HttpHubHost.FromUrl(new Uri($"http://127.0.0.1:{FreePort()}/"));
        Task? elsewhere = null;
        client.StatusChanged += (_, x) =>
        {
            if (x.Status == HubClientStatus.Disconnected && elsewhere == null)
                elsewhere = client.Connect(nowhere, new HubConnectOptions("Tester"), Token);
        };

        await host.GetRequiredService<IUniversalHubHost>().Stop();
        await WaitFor(() => elsewhere != null);
        await Assert.ThrowsAnyAsync<Exception>(() => elsewhere!);
        await Task.Delay(600, Token);
        Assert.Equal(0, this.lines.Count("again (try"));
        Assert.Equal(HubClientStatus.Disconnected, client.Status);
    }


    [Fact]
    public async Task DisposingTheClientStopsTheTries()
    {
        var (host, _, url) = await this.Host();
        var client = await this.Connect(url, keepConnected: true);
        await host.GetRequiredService<IUniversalHubHost>().Stop();
        await WaitFor(() => this.lines.Count("again (try 1)") > 0);

        await this.containers[^1].DisposeAsync();
        var tries = this.lines.Count("again (try");
        await Task.Delay(600, Token);
        Assert.Equal(tries, this.lines.Count("again (try"));
        Assert.Equal(HubClientStatus.Disconnected, client.Status);
    }


    // two Connects at once to the same host: one connection, both see it, and it is what KeepConnected gets back to
    [Fact]
    public async Task TwoConnectsAtOnceToTheSameHostMakeOneConnection()
    {
        var (host, log, url) = await this.Host(FreePort());
        var client = this.Client(keepConnected: true);
        var address = HttpHubHost.FromUrl(url);
        await Task.WhenAll(client.Connect(address, new HubConnectOptions("Tester"), Token), client.Connect(address, new HubConnectOptions("Tester"), Token));
        Assert.Equal(HubClientStatus.Connected, client.Status);
        Assert.Single(log.Entries, x => x == "connected:Tester");

        var hubs = host.GetRequiredService<IUniversalHubHost>();
        await hubs.Stop();
        await WaitFor(() => this.lines.Count("again (try 1)") > 0);
        await hubs.Start(Token);
        await WaitFor(() => client.Status == HubClientStatus.Connected);
        Assert.Equal(2, log.Entries.Count(x => x == "connected:Tester"));
    }


    // ---- KeepTrying, joining, replacing ----

    // the page loaded before the host was up: the connect waits for it rather than failing
    [Fact]
    public async Task KeepTryingConnectsOnceTheHostIsUp()
    {
        var port = FreePort();
        var client = this.Client();
        var connecting = client.Connect(HttpHubHost.FromUrl(new Uri($"http://127.0.0.1:{port}/")), new HubConnectOptions("Tester") { KeepTrying = true }, Token);
        await WaitFor(() => this.lines.Count("127.0.0.1 (try 2)") > 0);
        Assert.False(connecting.IsCompleted);

        var (_, log, _) = await this.Host(port);
        await connecting;
        Assert.Equal(HubClientStatus.Connected, client.Status);
        Assert.Contains("connected:Tester", log.Entries);
    }


    [Fact]
    public async Task WithoutKeepTryingAnUnreachableHostThrows()
    {
        var client = this.Client();
        await Assert.ThrowsAnyAsync<Exception>(() => client.Connect(HttpHubHost.FromUrl(new Uri($"http://127.0.0.1:{FreePort()}/")), new HubConnectOptions("Tester"), Token));
        Assert.Equal(0, this.lines.Count("127.0.0.1 (try"));
        Assert.Equal(HubClientStatus.Disconnected, client.Status);
    }


    [Fact]
    public async Task DisconnectStopsAConnectThatKeepsTrying()
    {
        var client = this.Client();
        var connecting = client.Connect(HttpHubHost.FromUrl(new Uri($"http://127.0.0.1:{FreePort()}/")), new HubConnectOptions("Tester") { KeepTrying = true }, Token);
        await WaitFor(() => this.lines.Count("127.0.0.1 (try 1)") > 0);

        await client.Disconnect();
        var why = await Assert.ThrowsAsync<HubDisconnectedException>(() => connecting);
        Assert.Equal(HubDisconnectReason.ClientDisconnect, why.Disconnect?.Reason);
        var tries = this.lines.Count("127.0.0.1 (try");
        await Task.Delay(600, Token);
        Assert.Equal(tries, this.lines.Count("127.0.0.1 (try"));
    }


    [Fact]
    public async Task ItsTokenStopsAConnectThatKeepsTrying()
    {
        var client = this.Client();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var connecting = client.Connect(HttpHubHost.FromUrl(new Uri($"http://127.0.0.1:{FreePort()}/")), new HubConnectOptions("Tester") { KeepTrying = true }, cts.Token);
        await WaitFor(() => this.lines.Count("127.0.0.1 (try 1)") > 0);

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting);
        Assert.Equal(HubClientStatus.Disconnected, client.Status);
    }


    // seen on a slow release runner: the token ended a try still dialing, and the transport's "Could not connect" came out
    [Fact]
    public async Task ItsTokenStopsATryUnderWayAsACancel()
    {
        // takes the connection and never answers, so the try is dialing when the token goes
        using var silent = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        silent.Start();
        var accepting = silent.AcceptTcpClientAsync(Token).AsTask();
        var client = this.Client();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var connecting = client.Connect(HttpHubHost.FromUrl(new Uri($"http://127.0.0.1:{((System.Net.IPEndPoint)silent.LocalEndpoint).Port}/")), new HubConnectOptions("Tester") { KeepTrying = true }, cts.Token);
        using var accepted = await accepting.WaitAsync(TimeSpan.FromSeconds(10), Token);

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting);
        Assert.Equal(HubClientStatus.Disconnected, client.Status);
    }


    // a host was picked, then another before the first answered: the first connect gives way
    [Fact]
    public async Task AConnectToAnotherHostReplacesOneUnderWay()
    {
        var client = this.Client();
        var first = client.Connect(HttpHubHost.FromUrl(new Uri($"http://127.0.0.1:{FreePort()}/")), new HubConnectOptions("Tester") { KeepTrying = true }, Token);
        await WaitFor(() => this.lines.Count("127.0.0.1 (try 1)") > 0);

        var (_, log, url) = await this.Host();
        await client.Connect(HttpHubHost.FromUrl(url), new HubConnectOptions("Tester"), Token);
        await Assert.ThrowsAsync<OperationCanceledException>(() => first);
        Assert.Equal(HubClientStatus.Connected, client.Status);
        Assert.Contains("connected:Tester", log.Entries);
    }


    // KeepConnected is getting back to the host: a Connect to it waits for that, rather than starting over or failing
    [Fact]
    public async Task AConnectToTheHostKeepConnectedIsTryingWaitsForIt()
    {
        var (host, log, url) = await this.Host(FreePort());
        var client = await this.Connect(url, keepConnected: true);
        var hubs = host.GetRequiredService<IUniversalHubHost>();
        await hubs.Stop();
        await WaitFor(() => this.lines.Count("again (try 1)") > 0);

        var connecting = client.Connect(HttpHubHost.FromUrl(url), new HubConnectOptions("Tester"), Token);
        await Task.Delay(200, Token);
        Assert.False(connecting.IsCompleted);

        await hubs.Start(Token);
        await connecting;
        Assert.Equal(HubClientStatus.Connected, client.Status);
        Assert.Equal(2, log.Entries.Count(x => x == "connected:Tester"));
    }


    [Fact]
    public async Task WaitForConnectedWaitsThroughKeepConnectedsTries()
    {
        var (host, _, url) = await this.Host(FreePort());
        var client = await this.Connect(url, keepConnected: true);
        await client.WaitForConnected(Token);

        var hubs = host.GetRequiredService<IUniversalHubHost>();
        await hubs.Stop();
        await WaitFor(() => this.lines.Count("again (try 1)") > 0);
        var waiting = client.WaitForConnected(Token);
        await Task.Delay(200, Token);
        Assert.False(waiting.IsCompleted);

        await hubs.Start(Token);
        await waiting;
        Assert.Equal(HubClientStatus.Connected, client.Status);
    }


    [Fact]
    public async Task WaitForConnectedThrowsWhenNothingIsTrying()
    {
        var client = this.Client();
        await Assert.ThrowsAsync<HubDisconnectedException>(() => client.WaitForConnected(Token));

        // and when what it waited on gives up: a host that lets this client go isn't connected again
        var (_, _, url) = await this.Host();
        await client.Connect(HttpHubHost.FromUrl(url), new HubConnectOptions("Tester"), Token);
        await client.Hub.Kick("out");
        await WaitFor(() => client.Status == HubClientStatus.Disconnected);
        await Assert.ThrowsAsync<HubDisconnectedException>(() => client.WaitForConnected(Token));
    }


    // the host turns the sign-in down on a try: trying the same token again changes nothing, so the tries stop
    [Fact]
    public async Task ARefusedSignInStopsTheTries()
    {
        var token = "ann";
        var (host, _, url) = await this.Host(FreePort(), s => s.Authenticate((t, _) => Task.FromResult<HubSignIn?>(t == "ann" ? new ClaimsPrincipal(new ClaimsIdentity([new("sub", t)], "Test")) : null)));
        var client = await this.Connect(url, keepConnected: true, client: o => o.AccessToken(_ => Task.FromResult<string?>(Volatile.Read(ref token))).AllowUnencryptedToken());

        var hubs = host.GetRequiredService<IUniversalHubHost>();
        await hubs.Stop();
        Volatile.Write(ref token, "expired");
        await hubs.Start(Token);
        await WaitFor(() => this.lines.Count("Stopped connecting") > 0);
        var tries = this.lines.Count("again (try");
        await Task.Delay(600, Token);
        Assert.Equal(tries, this.lines.Count("again (try"));
        Assert.Equal(HubClientStatus.Disconnected, client.Status);
    }


    // turning off the transport in use is no reason to give up: KeepConnected goes on over the ones left
    [Fact]
    public async Task TurningOffTheTransportInUseConnectsOverTheNext()
    {
        var (_, log, url) = await this.Host();
        var client = await this.Connect(url, keepConnected: true, client: o => o.UseHttpSse());
        Assert.IsType<HttpClientTransport>(client.Transport);

        await client.SetEnabled(typeof(HttpClientTransport), false);
        await WaitFor(() => client.Status == HubClientStatus.Connected && client.Transport is HttpSseClientTransport);
        Assert.Equal(2, log.Entries.Count(x => x == "connected:Tester"));
    }


    // the host kicks a client whose link is down: when it gets back it is told so, and isn't connected again
    [Fact]
    public async Task AClientKickedWhileAwayIsToldSoAndNotConnectedAgain()
    {
        var (host, log, url) = await this.Host();
        var relay = this.Relay(url);
        var client = await this.Connect(relay.Url, keepConnected: true, keepAlive: TimeSpan.FromMilliseconds(300));
        // "transport:id"
        var id = (await client.Hub.MyConnection()).Split(':', 2)[1];
        HubDisconnect? why = null;
        client.Disconnected += (_, x) => why = x;

        relay.Stall();
        await WaitFor(() => client.Status == HubClientStatus.Reconnecting);
        await host.GetRequiredService<IHubContext<TestHub>>().Disconnect(id, "out");
        relay.Unstall();

        await WaitFor(() => why != null);
        Assert.Equal(HubDisconnectReason.ServerDisconnect, why!.Reason);
        await Task.Delay(500, Token);
        Assert.Equal(HubClientStatus.Disconnected, client.Status);
        Assert.Single(log.Entries, x => x == "connected:Tester");
    }


    [Theory]
    [InlineData(HubRuntime.EndedByHost, HubDisconnectReason.ServerDisconnect)]
    [InlineData(HubRuntime.NotSignedIn, HubDisconnectReason.SignInExpired)]
    [InlineData(HubRuntime.SignInFirst, HubDisconnectReason.SignInExpired)]
    [InlineData("The connection can't be resumed - connect again", HubDisconnectReason.ClientTimeout)]
    [InlineData(null, HubDisconnectReason.ClientTimeout)]
    public void ARefusedResumeSaysWhyTheConnectionEnded(string? refusal, HubDisconnectReason expected)
        => Assert.Equal(expected, HubResumeRefusal.ReasonFor(HubDisconnectReason.ClientTimeout, refusal));


    // ---- plumbing ----

    static int FreePort()
    {
        using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }


    async Task<(ServiceProvider Services, HubLog Log, Uri Url)> Host(int port = 0, Action<UniversalServerBuilder>? server = null)
    {
        var host = new ServiceCollection()
            .AddLogging()
            .AddSingleton<HubLog>()
            .AddUniversalServer(s =>
            {
                s.HttpServer(x =>
                    {
                        x.Options.Address = IPAddress.Loopback;
                        x.Options.Port = port;
                    })
                    .Http(o => o.Advertise = false)
                    .AddHub<TestHub>("test", h => h.UseHttp(serverSentEvents: true));
                server?.Invoke(s);
            })
            .BuildServiceProvider();
        this.containers.Add(host);
        await host.GetRequiredService<IUniversalHubHost>().Start(Token);
        return (host, host.GetRequiredService<HubLog>(), new Uri(host.GetRequiredService<HttpHostTransport>().ListenUrls[0]));
    }


    DroppingRelay Relay(Uri url)
    {
        var relay = new DroppingRelay(url);
        this.relays.Add(relay);
        return relay;
    }


    async Task<IUniversalHubClient<ITestHub>> Connect(Uri url, bool serverSentEvents = false, bool keepConnected = false, TimeSpan? keepAlive = null, Action<UniversalHubClientOptions>? client = null)
    {
        var made = this.Client(serverSentEvents, keepConnected, keepAlive, client);
        await made.Connect(HttpHubHost.FromUrl(url), new HubConnectOptions("Tester"), Token);
        return made;
    }


    IUniversalHubClient<ITestHub> Client(bool serverSentEvents = false, bool keepConnected = false, TimeSpan? keepAlive = null, Action<UniversalHubClientOptions>? client = null)
    {
        void Http(HttpClientTransportOptions h)
        {
            if (keepAlive is { } k)
            {
                h.KeepAliveInterval = k;
                h.KeepAliveTimeout = k;
            }
        }

        var services = new ServiceCollection()
            .AddLogging(x => x.AddProvider(this.lines).SetMinimumLevel(LogLevel.Debug))
            .AddUniversalHubClient<ITestHub>("test", o =>
            {
                o.KeepConnected = keepConnected;
                _ = serverSentEvents ? o.UseHttpSse(configure: Http) : o.UseHttp(configure: Http);
                client?.Invoke(o);
            })
            .BuildServiceProvider();
        this.containers.Add(services);
        return services.GetRequiredService<IUniversalHubClient<ITestHub>>();
    }


    async Task WaitFor(Func<bool> condition)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), "Timed out waiting - the client logged:\n" + this.lines);
            await Task.Delay(10, Token);
        }
    }


    // every line the client logs
    sealed class Lines : ILoggerProvider, ILogger
    {
        readonly ConcurrentQueue<string> all = new();
        public override string ToString() => String.Join("\n", this.all);
        public int Count(string part) => this.all.Count(x => x.Contains(part, StringComparison.Ordinal));
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => this.all.Enqueue(formatter(state, exception));
        public void Dispose() { }
    }
}
