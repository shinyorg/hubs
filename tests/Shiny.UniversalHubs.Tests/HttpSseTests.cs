using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Headers;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using Shiny.Net.HttpServer;
using Shiny.Net.HttpServer.Discovery;
using Shiny.Net.HttpServer.Testing;
using Shiny.Net.HttpServer.Transports;

namespace Shiny.UniversalHubs.Tests;

/// <summary>
/// HTTP without WebSockets: the real host and client over an event stream (Server-Sent Events) down and POSTs up, through
/// the in-memory HTTP connection - and the WebSocket falling back to it
/// </summary>
public class HttpSseTests : IAsyncLifetime
{
    const string SseHub = "ssehub";          // served only without WebSockets
    const string BothHub = "bothhub";        // served both ways, through tunnels too
    const string MdnsServiceType = "_ssetest._tcp";

    static HttpSseTests() => Json.AddContext(TestJsonContext.Default);

    readonly string filesDirectory = Path.Combine(Path.GetTempPath(), "universalhubs-sse-tests", Guid.NewGuid().ToString("N"));
    readonly List<ServiceProvider> clientContainers = new();
    TestHttpServer app = null!;
    IUniversalHubHost host = null!;
    HubLog log = null!;


    public async ValueTask InitializeAsync()
    {
        var builder = HttpServer.CreateBuilder();
        builder.Options.Port = 0;
        builder.Options.HideExceptionDetails = false;
        builder.Services.AddSingleton(NoBluetoothHosting.Create());
        builder.Services.AddSingleton<HubLog>();
        builder.Services.AddUniversalServer(server => server
            .Configure(o =>
            {
                o.LocalName = "SseHost";
                o.HostId = "sse-host";
                o.EnableFileTransfers(this.filesDirectory);
            })
            .Http(o =>
            {
                o.Advertise = false;
                o.ManageHttpServer = false;
            })
            // a stand-in for authentication: the X-User header signs the request in
            .HttpServer(http => http.Configure(app => app.Use((ctx, next) =>
            {
                if (ctx.Request.Headers.GetFirst("X-User") is { } user)
                    ctx.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, user)], "test"));
                return next(ctx);
            })))
            .AddHub<TestHub>(SseHub, h => h.UseHttpSse(MdnsServiceType))
            .AddHub<OtherHub>(BothHub, h => h.UseHttp(MdnsServiceType, allowTunnel: true, serverSentEvents: true)));

        this.app = TestHttpServer.For(builder.Build());
        this.host = this.app.Services.GetRequiredService<IUniversalHubHost>();
        this.log = this.app.Services.GetRequiredService<HubLog>();
        TransportAssert.Equal([typeof(HttpHostTransport), typeof(HttpSseHostTransport)], await this.host.Start());
    }


    public async ValueTask DisposeAsync()
    {
        foreach (var c in this.clientContainers)
            await c.DisposeAsync();

        await this.app.DisposeAsync();
        if (Directory.Exists(this.filesDirectory))
            Directory.Delete(this.filesDirectory, true);
    }


    IUniversalHubClient<TContract> CreateClient<TContract>(string hubName, Action<UniversalHubClientOptions> transports) where TContract : class
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddUniversalHubClient<TContract>(hubName, transports)
            .BuildServiceProvider();

        this.clientContainers.Add(services);
        return services.GetRequiredService<IUniversalHubClient<TContract>>();
    }


    void InMemory(HttpClientTransportOptions h, Func<HttpMessageHandler>? handler = null)
    {
        h.MessageHandlerFactory = handler ?? (() => this.app.Server.CreateInMemoryHandler());
        h.ConnectTimeout = TimeSpan.FromSeconds(5);
    }


    IUniversalHubClient<ITestHub> CreateSseClient() => this.CreateClient<ITestHub>(SseHub, o => o.UseHttpSse(MdnsServiceType, h => this.InMemory(h)));


    async Task<IUniversalHubClient<ITestHub>> Connect(string name = "Alice")
    {
        var client = this.CreateSseClient();
        await client.Connect(HttpHubHost.FromUrl(new Uri("http://localhost")), new HubConnectOptions(name, "1.0"), TestContext.Current.CancellationToken);
        return client;
    }


    static async Task WaitFor(Func<bool> condition, int timeoutMs = 5000)
    {
        for (var i = 0; i < timeoutMs / 20 && !condition(); i++)
            await Task.Delay(20);
        Assert.True(condition(), "condition not met in time");
    }


    HttpSseHostTransport Transport => this.app.Services.GetRequiredService<HttpSseHostTransport>();


    [Fact]
    public async Task ConnectsAndCallsWork()
    {
        var client = await this.Connect();

        Assert.IsType<HttpSseClientTransport>(client.Transport);
        Assert.Equal("SseHost", client.HostName);
        Assert.Equal(new Payload("hi", 42), await client.Hub.Echo(new Payload("hi", 42)));
        Assert.Equal("Alice", await client.Hub.WhoAmI());
        await client.Hub.Record("void works");
        Assert.Contains("record:void works", this.log.Entries);

        var errors = await Assert.ThrowsAsync<HubRemoteException>(() => client.Hub.Fail());
        Assert.Equal(nameof(InvalidOperationException), errors.RemoteErrorType);
    }


    [Fact]
    public async Task HubsSeeTheEventStreamsRequestAndUser()
    {
        var client = this.CreateClient<ITestHub>(SseHub, o => o.UseHttpSse(MdnsServiceType, h => this.InMemory(h, () => new UserHandler("alice", this.app.Server.CreateInMemoryHandler()))));
        await client.Connect(HttpHubHost.FromUrl(new Uri("http://localhost")), new HubConnectOptions("Alice"), TestContext.Current.CancellationToken);
        var connected = Assert.Single(this.app.Services.GetRequiredService<IHubContext<TestHub>>().ConnectedClients);
        var connection = HubConnection.From(connected);

        Assert.StartsWith("sse:", connected.Id);
        Assert.IsType<HttpSseHostTransport>(connection.Transport);
        Assert.Equal("GET", connection.HttpContext()?.Request.Method);
        Assert.Equal("alice", connection.Get<ClaimsPrincipal>()?.Identity?.Name);
        Assert.Contains("connected-request:GET", this.log.Entries);

        await client.Disconnect();
        await WaitFor(() => this.log.Entries.Contains("reason:Alice:ClientDisconnect"));
        await WaitFor(() => this.Transport.LineCount == 0);
    }


    [Fact]
    public async Task StreamsAndPushesArriveInOrder()
    {
        var client = await this.Connect();
        var items = new List<int>();
        await foreach (var i in client.Hub.Count(20, CancellationToken.None))
            items.Add(i);
        Assert.Equal(Enumerable.Range(1, 20), items);

        var received = new List<int>();
        client.Hub.Numbered += (_, n) =>
        {
            lock (received)
                received.Add(n);
        };
        await client.Hub.PushSequence(200);
        await WaitFor(() =>
        {
            lock (received)
                return received.Count == 200;
        });
        Assert.Equal(Enumerable.Range(0, 200), received);
    }


    [Fact]
    public async Task GroupsAndHubContextPushesReachSseClients()
    {
        var alice = await this.Connect("Alice");
        var bob = await this.Connect("Bob");
        var aliceMessages = new List<string>();
        var bobMessages = new List<string>();
        alice.Hub.Message += m => aliceMessages.Add(m);
        bob.Hub.Message += m => bobMessages.Add(m);

        await alice.Hub.JoinGroup("room");
        await bob.Hub.SayToGroup("room", "for the room");
        await WaitFor(() => aliceMessages.Count == 1);
        Assert.Empty(bobMessages);

        var context = this.app.Services.GetRequiredService<IHubContext<TestHub>>();
        await context.Clients.All.Message("everyone", cancellationToken: TestContext.Current.CancellationToken);
        await WaitFor(() => aliceMessages.Count == 2 && bobMessages.Count == 1);
    }


    [Fact]
    public async Task FilesMoveOverSse()
    {
        var client = await this.Connect();
        var local = Path.GetTempFileName();
        var back = local + ".back";
        try
        {
            // several chunks and several POSTs
            var bytes = new byte[300 * 1024];
            Random.Shared.NextBytes(bytes);
            await File.WriteAllBytesAsync(local, bytes, TestContext.Current.CancellationToken);

            var up = await client.UploadFile(local, "big.bin", cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(bytes.Length, up.BytesTransferred);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(this.filesDirectory, "big.bin"), TestContext.Current.CancellationToken));

            await client.DownloadFile("big.bin", back, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(back, TestContext.Current.CancellationToken));
        }
        finally
        {
            File.Delete(local);
            File.Delete(back);
        }
    }


    [Fact]
    public async Task HostDisconnectReachesTheClientAndEndsTheStream()
    {
        var client = await this.Connect();
        HubDisconnect? disconnect = null;
        client.Disconnected += (_, d) => disconnect = d;

        await client.Hub.Kick("kicked");

        await WaitFor(() => disconnect != null);
        Assert.Equal(new HubDisconnect(HubDisconnectReason.ServerDisconnect, "kicked"), disconnect);
        await WaitFor(() => this.Transport.LineCount == 0);
    }


    [Fact]
    public async Task ALostStreamResumesAsTheSameConnection()
    {
        var client = await this.Connect();
        var context = this.app.Services.GetRequiredService<IHubContext<TestHub>>();
        var id = Assert.Single(context.ConnectedClients).Id;
        await client.Hub.JoinGroup("team");
        var statuses = new List<HubClientStatus>();
        HubDisconnect? disconnected = null;
        client.StatusChanged += (_, e) => { lock (statuses) statuses.Add(e.Status); };
        client.Disconnected += (_, d) => disconnected = d;

        // the host's end of the line goes without a goodbye - the client sees its event stream end
        this.Transport.DropLines();

        await WaitFor(() =>
        {
            lock (statuses)
                return statuses.SequenceEqual([HubClientStatus.Reconnecting, HubClientStatus.Connected]);
        });
        Assert.Null(disconnected);
        Assert.Equal(id, Assert.Single(context.ConnectedClients).Id);
        Assert.Contains(id, context.Groups.GetMembers("team"));
        Assert.Equal(new Payload("back", 1), await client.Hub.Echo(new Payload("back", 1)));
        Assert.DoesNotContain(this.log.Entries, x => x.StartsWith("disconnected:", StringComparison.Ordinal));
    }


    // ---- the wire ----

    /// <summary>
    /// Opens an event stream the way the client does, and reads its line id
    /// </summary>
    async Task<(HttpResponseMessage Response, string LineUrl)> OpenLine(HttpClient http, string hub, string? user = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"http://localhost/hubs/{hub}/sse");
        if (user != null)
            request.Headers.Add("X-User", user);

        var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

        var reader = new StreamReader(await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken));
        var first = await SseClientFrames.ReadEvent(reader, 1024, TestContext.Current.CancellationToken);
        Assert.Equal("line", first?.Name);
        Assert.Equal(32, first!.Data.Length);
        return (response, $"http://localhost/hubs/{hub}/sse/{first.Data}");
    }


    static async Task<HttpStatusCode> Post(HttpClient http, string url, byte[] body, string? user = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        if (user != null)
            request.Headers.Add("X-User", user);

        using var response = await http.SendAsync(request, TestContext.Current.CancellationToken);
        return response.StatusCode;
    }


    [Fact]
    public async Task OnlyTheUserWhoOpenedALineMayPostToIt()
    {
        using var http = new HttpClient(this.app.Server.CreateInMemoryHandler());
        var (response, line) = await this.OpenLine(http, SseHub, "alice");
        using (response)
        {
            Assert.Equal(HttpStatusCode.Forbidden, await Post(http, line, [], "bob"));
            Assert.Equal(HttpStatusCode.Forbidden, await Post(http, line, []));
            Assert.Equal(HttpStatusCode.NoContent, await Post(http, line, [], "alice"));
        }
    }


    [Fact]
    public async Task AnUnknownLineIsNotFoundAndAMalformedPostClosesTheLine()
    {
        using var http = new HttpClient(this.app.Server.CreateInMemoryHandler());
        Assert.Equal(HttpStatusCode.NotFound, await Post(http, $"http://localhost/hubs/{SseHub}/sse/0123456789abcdef0123456789abcdef", [0, 0, 0, 1, 1]));
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"http://localhost/hubs/no-such-hub/sse", TestContext.Current.CancellationToken)).StatusCode);

        var (response, line) = await this.OpenLine(http, SseHub);
        using (response)
        {
            // a line on one hub isn't reachable under another's URL
            Assert.Equal(HttpStatusCode.NotFound, await Post(http, line.Replace(SseHub, BothHub), []));

            // a length running past the body
            Assert.Equal(HttpStatusCode.BadRequest, await Post(http, line, [0, 0, 0, 9, 1]));
            await WaitFor(() => this.Transport.LineCount == 0);
            Assert.Equal(HttpStatusCode.NotFound, await Post(http, line, []));
        }
    }


    [Fact]
    public async Task ALineCarriesTheHubSession()
    {
        using var http = new HttpClient(this.app.Server.CreateInMemoryHandler());
        var (response, line) = await this.OpenLine(http, SseHub);
        using (response)
        {
            // a ping before the handshake is answered straight away: [1][peer-link message]
            var ping = PeerProtocol.Encode(PeerMessageKind.Ping, 7, null, []);
            var frame = new byte[1 + ping.Length];
            frame[0] = 1;
            ping.CopyTo(frame, 1);
            var body = new byte[4 + frame.Length];
            BinaryPrimitives.WriteUInt32BigEndian(body, (uint)frame.Length);
            frame.CopyTo(body, 4);

            Assert.Equal(HttpStatusCode.NoContent, await Post(http, line, body));
        }
    }


    [Fact]
    public async Task AWebSocketOnlyHubHasNoEventStreamAndAnSseOnlyHubNoWebSocket()
    {
        using var http = new HttpClient(this.app.Server.CreateInMemoryHandler());
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"http://localhost/hubs/{SseHub}", TestContext.Current.CancellationToken)).StatusCode);
        var (response, _) = await this.OpenLine(http, BothHub);
        response.Dispose();
    }


    [Fact]
    public async Task ThroughATunnelOnlyAHubThatAllowsItIsThere()
    {
        using var http = new HttpClient(new TunneledHandler(this.app.Server));
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"http://localhost/hubs/{SseHub}/sse", TestContext.Current.CancellationToken)).StatusCode);

        var (response, _) = await this.OpenLine(http, BothHub);
        response.Dispose();
    }


    // ---- falling back from the WebSocket ----

    [Fact]
    public async Task AWebSocketTheProxyStripsFallsBackToTheEventStream()
    {
        var client = this.CreateClient<IOtherHub>(BothHub, o => o.UseHttp(MdnsServiceType, h =>
        {
            this.InMemory(h, () => new NoUpgradesProxy(this.app.Server.CreateInMemoryHandler()));
            h.FallbackToServerSentEvents = true;
        }));

        Assert.Equal([typeof(HttpClientTransport), typeof(HttpSseClientTransport)], client.Transports.Select(x => x.GetType()));
        await client.Connect(HttpHubHost.FromUrl(new Uri("http://localhost")), new HubConnectOptions("Alice"), TestContext.Current.CancellationToken);

        Assert.IsType<HttpSseClientTransport>(client.Transport);
        Assert.Equal("pong", await client.Hub.Ping());
    }


    [Fact]
    public async Task AHubServedOnlyAsAnEventStreamIsReachedThroughTheFallback()
    {
        var client = this.CreateClient<ITestHub>(SseHub, o => o.UseHttp(MdnsServiceType, h =>
        {
            this.InMemory(h);
            h.FallbackToServerSentEvents = true;
        }));
        await client.Connect(HttpHubHost.FromUrl(new Uri("http://localhost")), new HubConnectOptions("Alice"), TestContext.Current.CancellationToken);

        Assert.IsType<HttpSseClientTransport>(client.Transport);
        Assert.Equal("Alice", await client.Hub.WhoAmI());
    }


    [Fact]
    public async Task AWorkingWebSocketIsStillPreferred()
    {
        var client = this.CreateClient<IOtherHub>(BothHub, o => o.UseHttp(MdnsServiceType, h =>
        {
            this.InMemory(h);
            h.FallbackToServerSentEvents = true;
        }));
        await client.Connect(HttpHubHost.FromUrl(new Uri("http://localhost")), new HubConnectOptions("Alice"), TestContext.Current.CancellationToken);

        Assert.IsType<HttpClientTransport>(client.Transport);
        Assert.Equal("pong", await client.Hub.Ping());
        Assert.Equal(0, this.Transport.LineCount);
    }


    [Fact]
    public async Task AHostSeenBothWaysIsOneHostWithBothEndpoints()
    {
        var server = new DiscoveredHttpServer("SseHost", new Uri("http://localhost/hubs"), [], 80, new Dictionary<string, string>
        {
            [UniversalHubProtocol.TxtProtocol] = UniversalHubProtocol.Version.ToString(),
            [UniversalHubProtocol.TxtName] = "SseHost",
            [UniversalHubProtocol.TxtHostId] = "sse-host",
            [UniversalHubProtocol.TxtHubs] = BothHub,
            [UniversalHubProtocol.TxtSse] = $"{SseHub},{BothHub}"
        });
        var services = new ServiceCollection()
            .AddLogging()
            .AddUniversalHubClient<IOtherHub>(BothHub, o => o.UseHttp(MdnsServiceType, h =>
            {
                this.InMemory(h);
                h.FallbackToServerSentEvents = true;
            }))
            .AddSingleton<IHttpServerLocator>(new WatchingLocator(server))
            .BuildServiceProvider();
        this.clientContainers.Add(services);
        var client = services.GetRequiredService<IUniversalHubClient<IOtherHub>>();

        var seen = await client.DiscoverAll()
            .Where(x => x.Transports.Count == 2)
            .Take(1)
            .Timeout(TimeSpan.FromSeconds(5))
            .ToTask(TestContext.Current.CancellationToken);

        Assert.Equal("sse-host", seen.HostId);
        Assert.Equal([typeof(HttpClientTransport), typeof(HttpSseClientTransport)], seen.Transports);
        await client.Connect(seen, cancellationToken: TestContext.Current.CancellationToken);
        Assert.IsType<HttpClientTransport>(client.Transport);
    }


    [Fact]
    public async Task OnlyAHostListingTheHubUnderSseIsSeenWithoutWebSockets()
    {
        var server = new DiscoveredHttpServer("SseHost", new Uri("http://localhost/hubs"), [], 80, new Dictionary<string, string>
        {
            [UniversalHubProtocol.TxtProtocol] = UniversalHubProtocol.Version.ToString(),
            [UniversalHubProtocol.TxtName] = "SseHost",
            [UniversalHubProtocol.TxtHubs] = SseHub
        });
        var services = new ServiceCollection()
            .AddLogging()
            .AddUniversalHubClient<ITestHub>(SseHub, o => o.UseHttpSse(MdnsServiceType, h => this.InMemory(h)))
            .AddSingleton<IHttpServerLocator>(new WatchingLocator(server))
            .BuildServiceProvider();
        this.clientContainers.Add(services);
        var client = services.GetRequiredService<IUniversalHubClient<ITestHub>>();

        var seen = new List<HubHostInfo>();
        using var sub = client.DiscoverAll().Subscribe(x => { lock (seen) seen.Add(x); });
        await Task.Delay(200, TestContext.Current.CancellationToken);
        lock (seen)
            Assert.Empty(seen);
    }


    [Fact]
    public void BothHttpTransportsShareOneAdvertisementPerServiceType()
    {
        var ads = HttpHubServer.GetAdvertisements(
            [
                new AdvertisedHub("Chess", "_chess._tcp", false),
                new AdvertisedHub("chess", "_chess._tcp", true),
                new AdvertisedHub("checkers", "_chess._tcp", true),
                new AdvertisedHub("chat", null, true)
            ],
            "_shinyhub._tcp"
        );

        Assert.Equal(2, ads.Count);
        Assert.Contains(new HttpAdvertisement("_chess._tcp", "chess", "chess,checkers"), ads);
        Assert.Contains(new HttpAdvertisement("_shinyhub._tcp", "", "chat"), ads);
    }


    [Fact]
    public void AnSseOnlyServerCanStillTakeHttpSettings()
    {
        // server.Http(...) holds the settings both HTTP transports share - with only SSE hubs, it isn't an unused transport
        new ServiceCollection().AddUniversalServer(s => s
            .Http(o => o.BasePath = "/x")
            .AddHub<TestHub>("one", h => h.UseHttpSse()));
        new ServiceCollection().AddUniversalServer(s => s
            .AddHub<TestHub>("one", h => h.UseHttpSse())
            .Http(o => o.BasePath = "/x"));
        new ServiceCollection().AddUniversalServer(s => s
            .Http(o => o.BasePath = "/x")
            .AddHub<TestHub>("one", h => h.UseHttpSse())
            .AddHub<OtherHub>("two", h => h.UseHttp()));
    }


    [Fact]
    public void FramesAreLengthPrefixed()
    {
        Assert.Equal([[1, 2], [3]], HttpSseHostTransport.ReadFrames([0, 0, 0, 2, 1, 2, 0, 0, 0, 1, 3])!);
        Assert.Empty(HttpSseHostTransport.ReadFrames([])!);
        Assert.Null(HttpSseHostTransport.ReadFrames([0, 0, 0]));
        Assert.Null(HttpSseHostTransport.ReadFrames([0, 0, 0, 0]));
        Assert.Null(HttpSseHostTransport.ReadFrames([0, 0, 0, 2, 1]));
    }


    [Fact]
    public async Task EventsAreReadAcrossLinesAndCommentsSkipped()
    {
        var reader = new StringReader(": ping\n\nevent: line\ndata: abc\n\ndata:AQ\ndata: ID\n\n");
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal(new SseClientFrames.SseEvent("line", "abc"), await SseClientFrames.ReadEvent(reader, 1024, ct));
        Assert.Equal(new SseClientFrames.SseEvent(null, "AQ\nID"), await SseClientFrames.ReadEvent(reader, 1024, ct));
        Assert.Null(await SseClientFrames.ReadEvent(reader, 1024, ct));
        await Assert.ThrowsAsync<HubProtocolException>(() => SseClientFrames.ReadEvent(new StringReader("data: " + new string('A', 2000) + "\n\n"), 1024, ct));
    }


    /// <summary>
    /// Signs every request in as <paramref name="user"/>
    /// </summary>
    [Fact]
    public async Task TheSignedInUserIsTheConnectionsUserOnBothHttpTransports()
    {
        // over SSE: the event stream's request
        var sse = this.CreateClient<ITestHub>(SseHub, o => o.UseHttpSse(MdnsServiceType, h => this.InMemory(h, () => new UserHandler("alice", this.app.Server.CreateInMemoryHandler()))));
        await sse.Connect(HttpHubHost.FromUrl(new Uri("http://localhost")), new HubConnectOptions("Alice"), TestContext.Current.CancellationToken);
        Assert.Equal("alice", Assert.Single(this.app.Services.GetRequiredService<IHubContext<TestHub>>().ConnectedClients).UserId);

        // over the WebSocket: the upgrade request - and nobody signed in is no user
        var ws = this.CreateClient<IOtherHub>(BothHub, o => o.UseHttp(MdnsServiceType, h => this.InMemory(h, () => new UserHandler("bob", this.app.Server.CreateInMemoryHandler()))));
        await ws.Connect(HttpHubHost.FromUrl(new Uri("http://localhost")), new HubConnectOptions("Bob"), TestContext.Current.CancellationToken);
        var anonymous = this.CreateClient<IOtherHub>(BothHub, o => o.UseHttp(MdnsServiceType, h => this.InMemory(h)));
        await anonymous.Connect(HttpHubHost.FromUrl(new Uri("http://localhost")), new HubConnectOptions("Nobody"), TestContext.Current.CancellationToken);

        var others = this.app.Services.GetRequiredService<IHubContext<OtherHub>>().ConnectedClients;
        Assert.IsType<HttpClientTransport>(ws.Transport);
        Assert.Equal("bob", Assert.Single(others, x => x.Name == "Bob").UserId);
        Assert.Null(Assert.Single(others, x => x.Name == "Nobody").UserId);
    }


    sealed class UserHandler(string user, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Headers.Add("X-User", user);
            return base.SendAsync(request, cancellationToken);
        }
    }


    /// <summary>
    /// A proxy that won't pass a WebSocket upgrade on - it answers 400 itself
    /// </summary>
    sealed class NoUpgradesProxy(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => request.Headers.Contains("Upgrade") || request.Headers.Contains("Sec-WebSocket-Key")
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { RequestMessage = request })
                : base.SendAsync(request, cancellationToken);
    }


    /// <summary>
    /// The in-memory connection, marked as one that came through a tunnel
    /// </summary>
    sealed class TunneledHandler : DelegatingHandler
    {
        public TunneledHandler(HttpServer server) => this.InnerHandler = new SocketsHttpHandler
        {
            ConnectCallback = (_, _) =>
            {
                var connection = new DuplexPipeConnection("tunnel-" + Guid.NewGuid().ToString("n")[..8], new IPEndPoint(IPAddress.Loopback, 0), new IPEndPoint(IPAddress.Loopback, 0), isTunneled: true);
                _ = Task.Run(() => server.ServeAsync(connection, CancellationToken.None));
                return ValueTask.FromResult<Stream>(new DuplexStream(connection.TransportReader.AsStream(), connection.TransportWriter.AsStream()));
            },
            UseCookies = false
        };
    }


    sealed class DuplexStream(Stream reader, Stream writer) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => writer.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => writer.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => reader.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => reader.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => reader.ReadAsync(buffer, offset, count, cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => writer.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => writer.WriteAsync(buffer, cancellationToken);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => writer.WriteAsync(buffer, offset, count, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                reader.Dispose();
                writer.Dispose();
            }
            base.Dispose(disposing);
        }
    }


    /// <summary>
    /// mDNS that sees one server and keeps watching
    /// </summary>
    sealed class WatchingLocator(DiscoveredHttpServer server) : IHttpServerLocator
    {
        public async IAsyncEnumerable<HttpServerDiscoveryEvent> WatchAsync(string serviceType = "_http._tcp", [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new HttpServerDiscoveryEvent(true, server);
            await Task.Delay(Timeout.Infinite, cancellationToken).ContinueWith(_ => { }, TaskScheduler.Default);
        }

        public Task<DiscoveredHttpServer?> FindFirstAsync(string serviceType = "_http._tcp", TimeSpan? timeout = null, Func<DiscoveredHttpServer, bool>? filter = null, CancellationToken cancellationToken = default)
            => Task.FromResult<DiscoveredHttpServer?>(filter == null || filter(server) ? server : null);

        public Task<IReadOnlyList<DiscoveredHttpServer>> FindAllAsync(string serviceType = "_http._tcp", TimeSpan? timeout = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<DiscoveredHttpServer>>([server]);
    }
}
