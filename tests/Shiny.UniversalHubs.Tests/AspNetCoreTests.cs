using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using AspNetHttpContext = Microsoft.AspNetCore.Http.HttpContext;

namespace Shiny.UniversalHubs.Tests;

/// <summary>
/// Hubs routed as ASP.NET Core endpoints (Shiny.UniversalHubs.AspNetCore), on Kestrel over loopback, reached by the
/// same HTTP clients as the HttpServer's hubs: ASP.NET Core's authentication and authorization in front, the acceptor
/// with the request as evidence, origins, the app's own routes, and what a hostile client can't do. The whole scenario
/// catalogue runs over it in ScenarioTests.
/// </summary>
public class AspNetCoreTests : IAsyncLifetime
{
    const string HubName = "deck";
    static AspNetCoreTests() => Json.AddContext(TestJsonContext.Default);

    readonly List<IAsyncDisposable> disposables = new();
    readonly List<HubAcceptContext> asked = new();
    readonly List<(string Protocol, string Connection)> wires = new();
    Func<HubAcceptContext, HubAcceptResult>? decide;
    WebApplication? app;


    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var item in Enumerable.Reverse(this.disposables))
            await item.DisposeAsync();
    }


    [Fact]
    public async Task AnHttpClientCallsAHubOnAspNetCore()
    {
        var (url, _) = await this.Host();
        var client = await this.Connect(url);

        Assert.Equal("dev-1", await client.Hub.ClientSaid("device"));
        Assert.Equal("HTTP", client.Transport?.DisplayName);
    }


    [Fact]
    public async Task AnSseClientCallsAHubOnAspNetCore()
    {
        var (url, _) = await this.Host(serverSentEvents: true);
        var client = await this.Connect(url, serverSentEvents: true);

        Assert.Equal("dev-1", await client.Hub.ClientSaid("device"));
        Assert.Equal("HTTP (SSE)", client.Transport?.DisplayName);
    }


    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AspNetCoreAuthorizationGuardsTheHubAndItsUserIsTheHubs(bool serverSentEvents)
    {
        var (url, _) = await this.Host(serverSentEvents: serverSentEvents, authorize: true);

        // no user: ASP.NET Core answers before the hub exists for the request
        using var http = new HttpClient();
        var anonymous = await http.GetAsync(new Uri(url, serverSentEvents ? "/hubs/deck/sse" : "/hubs/deck"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Empty(this.asked);
        await Assert.ThrowsAnyAsync<Exception>(() => this.Connect(url, serverSentEvents));

        // a user: the hub sees them as Context.User, and their name is the connection's user id
        var client = await this.Connect(url, serverSentEvents, user: "alice");
        Assert.Equal("alice", await client.Hub.MyUser());
        var accepted = this.asked.Last();
        Assert.Equal("alice", accepted.AspNetCoreContext()?.User.Identity?.Name);
        Assert.IsType(serverSentEvents ? typeof(AspNetCoreSseHostTransport) : typeof(AspNetCoreHostTransport), accepted.Transport);
    }


    [Fact]
    public async Task AnSseLineIsOnlyItsUsers()
    {
        var (url, _) = await this.Host(serverSentEvents: true, authorize: true);
        var client = await this.Connect(url, serverSentEvents: true, user: "alice");
        var line = Assert.Single(((AspNetCoreSseHostTransport)this.asked.Last().Transport).Lines());

        // bob may use the endpoint, but not alice's line
        using var http = new HttpClient(new UserHandler("bob"));
        var posted = await http.PostAsync(new Uri(url, $"/hubs/deck/sse/{line}"), new ByteArrayContent([0, 0, 0, 1, 7]), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, posted.StatusCode);
        var hungUp = await http.DeleteAsync(new Uri(url, $"/hubs/deck/sse/{line}"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, hungUp.StatusCode);
        Assert.Equal("alice", await client.Hub.MyUser());
    }


    [Fact]
    public async Task TheAcceptorRefusesBeforeTheUpgrade()
    {
        this.decide = ctx => ctx.AspNetCoreContext()!.Request.Headers.ContainsKey("X-User")
            ? HubAcceptResult.Reject("Not you")
            : HubAcceptResult.Unauthenticated("Who are you?");
        var (url, host) = await this.Host();

        using var http = new HttpClient();
        var anonymous = await http.GetAsync(new Uri(url, "/hubs/deck"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal("Who are you?", await anonymous.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        using var named = new HttpClient(new UserHandler("mallory"));
        Assert.Equal(HttpStatusCode.Forbidden, (await named.GetAsync(new Uri(url, "/hubs/deck"), TestContext.Current.CancellationToken)).StatusCode);

        await Assert.ThrowsAnyAsync<Exception>(() => this.Connect(url));
        Assert.Empty(host.GetRequiredService<HubLog>().Entries);
    }


    [Fact]
    public async Task TheAcceptorsPropertiesReachTheHub()
    {
        this.decide = ctx => HubAcceptResult.Accept(new Dictionary<string, string> { ["device"] = ctx.AspNetCoreContext()!.Request.Path });
        var (url, _) = await this.Host();
        var client = await this.Connect(url);

        Assert.Equal("/hubs/deck", await client.Hub.Device());
        Assert.Equal("deck", this.asked.Single().Hub?.Key);
    }


    [Fact]
    public async Task AcceptAsyncServesAHubOnTheAppsOwnRoute()
    {
        var (url, _) = await this.Host(configure: app => app.Map("/app/{device}/deck", (Microsoft.AspNetCore.Http.RequestDelegate)(ctx => ctx.RequestServices
            .GetRequiredService<AspNetCoreHostTransport>()
            .AcceptAsync(ctx, HubName, new Dictionary<string, string> { ["device"] = (string)ctx.Request.RouteValues["device"]! }, ctx.RequestAborted))));
        var client = await this.Connect(url, basePath: "/app/dev-9");

        Assert.Equal("dev-9", await client.Hub.Device());
    }


    [Fact]
    public async Task UnknownHubsAndPlainGetsAreRefused()
    {
        var (url, _) = await this.Host();
        using var http = new HttpClient();

        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(new Uri(url, "/hubs/nope"), TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync(new Uri(url, "/hubs/deck"), TestContext.Current.CancellationToken)).StatusCode);
        // a hub served only over WebSockets has no event stream
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(new Uri(url, "/hubs/deck/sse"), TestContext.Current.CancellationToken)).StatusCode);
    }


    [Fact]
    public async Task APageFromAnotherSiteIsRefusedUnlessAllowed()
    {
        var (url, _) = await this.Host(options: o => o.AllowedOrigins("https://app.example.com"));
        using var http = new HttpClient();

        Assert.Equal(HttpStatusCode.Forbidden, (await Get(http, url, "https://evil.example.com")).StatusCode);
        // allowed (then refused only for not being a WebSocket), and so is a page from this server
        Assert.Equal(HttpStatusCode.BadRequest, (await Get(http, url, "https://app.example.com")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Get(http, url, $"http://{url.Authority}")).StatusCode);

        static Task<HttpResponseMessage> Get(HttpClient http, Uri url, string origin)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url, "/hubs/deck"));
            request.Headers.Add("Origin", origin);
            return http.SendAsync(request, TestContext.Current.CancellationToken);
        }
    }


    [Fact]
    public async Task AMessageOverTheLimitClosesTheSocket()
    {
        var (url, host) = await this.Host();
        var limit = host.GetRequiredService<AspNetCoreHubServer>().MaxMessageLength;

        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri($"ws://{url.Authority}/hubs/deck"), TestContext.Current.CancellationToken);
        // a text message is skipped, then one message larger than any there may be, in pieces
        await socket.SendAsync("hello"u8.ToArray(), WebSocketMessageType.Text, true, TestContext.Current.CancellationToken);
        var chunk = new byte[64 * 1024];
        var sent = 0;
        try
        {
            while (sent <= limit)
            {
                await socket.SendAsync(chunk, WebSocketMessageType.Binary, false, TestContext.Current.CancellationToken);
                sent += chunk.Length;
            }
        }
        catch (WebSocketException)
        {
            // the host closed it mid-message
        }

        var buffer = new byte[1024];
        var sw = Stopwatch.StartNew();
        WebSocketReceiveResult? result = null;
        while (result?.MessageType != WebSocketMessageType.Close && sw.Elapsed < TimeSpan.FromSeconds(10) && socket.State is WebSocketState.Open or WebSocketState.CloseSent)
            result = await socket.ReceiveAsync(buffer, TestContext.Current.CancellationToken);

        Assert.Equal(WebSocketCloseStatus.MessageTooBig, socket.CloseStatus);
    }


    [Fact]
    public async Task OverHttp2EveryHubConnectionIsAStreamOnOneConnection()
    {
        // HTTP/2 without TLS: Kestrel speaks it only on an endpoint that speaks nothing else
        var (url, _) = await this.Host(listen: x => x.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http2);
        var clients = new List<IUniversalHubClient<IDeckHub>>();
        for (var i = 0; i < 3; i++)
            clients.Add(await this.Connect(url, http2: true));

        foreach (var client in clients)
            Assert.Equal("dev-1", await client.Hub.ClientSaid("device"));
        Assert.All(this.wires, x => Assert.Equal("HTTP/2", x.Protocol));
        Assert.Single(this.wires.Select(x => x.Connection).Distinct());
    }


    [Fact]
    public async Task AHostWithoutHttp2IsReachedOverHttp11()
    {
        // HTTP/1.1 and HTTP/2 without TLS is HTTP/1.1 only
        var (url, _) = await this.Host();
        var first = await this.Connect(url, http2: true);
        var second = await this.Connect(url, http2: true);

        Assert.Equal("dev-1", await first.Hub.ClientSaid("device"));
        Assert.Equal("dev-1", await second.Hub.ClientSaid("device"));
        Assert.Equal(2, this.wires.Count);
        Assert.All(this.wires, x => Assert.Equal("HTTP/1.1", x.Protocol));
    }


    [Fact]
    public async Task OverTlsHttp2IsNegotiated()
    {
        using var certificate = SelfSigned();
        var (url, _) = await this.Host(listen: x => x.UseHttps(certificate));
        var https = new UriBuilder(url) { Scheme = Uri.UriSchemeHttps }.Uri;
        HttpMessageHandler Trusting() => new SocketsHttpHandler { SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true } };

        var client = await this.Connect(https, http2: true, handler: Trusting);
        Assert.Equal("dev-1", await client.Hub.ClientSaid("device"));
        Assert.Equal("HTTP/2", Assert.Single(this.wires).Protocol);

        // and HTTP/1.1 without it
        var plain = await this.Connect(https, handler: Trusting);
        Assert.Equal("dev-1", await plain.Hub.ClientSaid("device"));
        Assert.Equal("HTTP/1.1", this.wires[1].Protocol);
    }


    static System.Security.Cryptography.X509Certificates.X509Certificate2 SelfSigned()
    {
        using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=localhost", key, System.Security.Cryptography.HashAlgorithmName.SHA256);
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12(created.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx), null);
    }


    [Fact]
    public void MappingWithNoHubOnAspNetCoreThrows()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddUniversalServer(s => s.AddTransport<NullTransport>().AddHub<DeckHub>(HubName, h => h.UseTransport<NullTransport>()));
        builder.Services.AddSingleton<HubLog>();
        var app = builder.Build();

        Assert.Throws<InvalidOperationException>(() => app.MapUniversalHubs());
    }


    [Fact]
    public void SettingsBeforeAHubServedOnlyWithoutWebSocketsAreItsOwn()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton<HubLog>();
        builder.Services.AddUniversalServer(s => s
            .AspNetCore(o => o.AllowAnyOrigin())
            .AddHub<DeckHub>(HubName, h => h.UseAspNetCoreSse()));
        var app = builder.Build();
        this.disposables.Add(app);

        Assert.Null(app.Services.GetService<AspNetCoreHostTransport>());
        Assert.True(app.Services.GetRequiredService<AspNetCoreHubOptions>().AnyOrigin);
        app.MapUniversalHubs();
    }


    [Fact]
    public async Task TheHubsStopWithTheApp()
    {
        var (url, host) = await this.Host();
        var client = await this.Connect(url);
        // the hubs go first, so Kestrel isn't left waiting out its shutdown timeout on their connections
        var stopping = Stopwatch.StartNew();
        await this.app!.StopAsync(TestContext.Current.CancellationToken);
        Assert.True(stopping.Elapsed < TimeSpan.FromSeconds(5), $"stopping took {stopping.Elapsed}");
        await WaitFor(() => client.Status == HubClientStatus.Disconnected);
        Assert.False(host.GetRequiredService<AspNetCoreHostTransport>().IsRunning(host.GetRequiredService<UniversalHubHost>().FindByKey(HubName)!));
    }


    async Task<(Uri Url, IServiceProvider Host)> Host(
        bool serverSentEvents = false,
        bool authorize = false,
        Action<AspNetCoreHubOptions>? options = null,
        Action<WebApplication>? configure = null,
        Action<Microsoft.AspNetCore.Server.Kestrel.Core.ListenOptions>? listen = null
    )
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(k => k.Listen(IPAddress.Loopback, 0, x => listen?.Invoke(x)));
        builder.Services.AddSingleton<HubLog>();
        if (authorize)
        {
            builder.Services.AddAuthentication(HeaderAuthentication.Scheme).AddScheme<AuthenticationSchemeOptions, HeaderAuthentication>(HeaderAuthentication.Scheme, null);
            builder.Services.AddAuthorization();
        }
        builder.Services.AddUniversalServer(server =>
        {
            server.AddHub<DeckHub>(HubName, h => h.UseAspNetCore(serverSentEvents));
            if (options != null)
                server.AspNetCore(options);
            server.Accept((ctx, _) =>
            {
                lock (this.asked)
                {
                    this.asked.Add(ctx);
                    if (ctx.AspNetCoreContext() is { } http)
                        this.wires.Add((http.Request.Protocol, http.Connection.Id));
                }
                return ValueTask.FromResult(this.decide?.Invoke(ctx) ?? HubAcceptResult.Accepted);
            });
        });

        var app = builder.Build();
        app.UseWebSockets();
        if (authorize)
        {
            app.UseAuthentication();
            app.UseAuthorization();
        }
        var hubs = app.MapUniversalHubs();
        if (authorize)
            hubs.RequireAuthorization();
        configure?.Invoke(app);

        await app.StartAsync(TestContext.Current.CancellationToken);
        this.disposables.Add(app);
        this.app = app;
        return (new Uri(app.Urls.First()), app.Services);
    }


    async Task<IUniversalHubClient<IDeckHub>> Connect(
        Uri url,
        bool serverSentEvents = false,
        string? user = null,
        string basePath = UniversalHubProtocol.DefaultBasePath,
        bool http2 = false,
        Func<HttpMessageHandler>? handler = null
    )
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddUniversalHubClient<IDeckHub>(HubName, o =>
            {
                var factory = handler ?? (user == null ? null : () => new UserHandler(user));
                if (serverSentEvents)
                    o.UseHttpSse(configure: h => h.MessageHandlerFactory = factory);
                else
                    o.UseHttp(configure: h =>
                    {
                        h.MessageHandlerFactory = factory;
                        h.Http2 = http2;
                    });
            })
            .BuildServiceProvider();
        this.disposables.Add(services);
        var client = services.GetRequiredService<IUniversalHubClient<IDeckHub>>();
        await client.Connect(
            HttpHubHost.FromUrl(url, basePath),
            new HubConnectOptions("Tester") { Properties = new Dictionary<string, string> { ["device"] = "dev-1" } },
            TestContext.Current.CancellationToken
        );
        return client;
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


    /// <summary>
    /// Sends who the request is from in X-User - what the test's ASP.NET Core authentication reads
    /// </summary>
    sealed class UserHandler(string user) : DelegatingHandler(new SocketsHttpHandler())
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Headers.Add("X-User", user);
            return base.SendAsync(request, cancellationToken);
        }
    }


    sealed class HeaderAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string Scheme = "Header";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var user = this.Request.Headers["X-User"].ToString();
            if (user.Length == 0)
                return Task.FromResult(AuthenticateResult.NoResult());

            var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, user)], Scheme));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme)));
        }
    }


    sealed class NullTransport : IHubTransport
    {
        public string DisplayName => "Null";
        public bool IsSupported => true;
        public bool IsRunning(IHubBinding hub) => false;
        public Task Start(IReadOnlyList<IHubBinding> hubs, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task Stop(IReadOnlyList<IHubBinding> hubs, HubDisconnect disconnect) => Task.CompletedTask;
    }
}
