using System.Collections.Concurrent;
using MessagePack;
using Microsoft.Extensions.DependencyInjection;
using Shiny.Net.HttpServer;
using Shiny.Net.HttpServer.Testing;
using Shiny.UniversalHubs.Protocol;

namespace Shiny.UniversalHubs.Tests;

[MessagePackObject]
public record Packed([property: Key(0)] string Text, [property: Key(1)] int Number);

public record NotPacked(string Text);

[MessagePackSerializable<List<Packed>>]
partial class PackedRoots;


[UniversalHubContract]
public interface IFormatHub
{
    Task<Packed> Echo(Packed value);
    Task<List<Packed>> Repeat(Packed value, int times);
    IAsyncEnumerable<Packed> Stream(Packed value, int times);
    Task<string> Ask(Packed question);
    Task Tell(Packed value);
    Task<string> Unknown(NotPacked value);

    event Action<Packed> Told;
    Func<Packed, Task<Packed>> Question { get; set; }
}


public sealed class FormatHubSettings
{
    public bool CallOnConnect { get; set; }
    public ConcurrentQueue<Exception> Errors { get; } = new();
}


public class FormatHub(FormatHubSettings settings) : UniversalHub<IFormatHub>
{
    public override async Task OnConnectedAsync(HubConnection connection)
    {
        // before the client has been told anything, its format included
        await this.Clients.Caller.Told(new Packed("welcome", 0));
        if (settings.CallOnConnect)
        {
            try
            {
                await this.Clients.Caller.Question(new Packed("early", 0));
            }
            catch (Exception ex)
            {
                settings.Errors.Enqueue(ex);
            }
        }
    }

    public Task<Packed> Echo(Packed value) => Task.FromResult(value);
    public Task<List<Packed>> Repeat(Packed value, int times) => Task.FromResult(Enumerable.Repeat(value, times).ToList());
    public Task<string> Unknown(NotPacked value) => Task.FromResult(value.Text);

    public async IAsyncEnumerable<Packed> Stream(Packed value, int times)
    {
        for (var i = 0; i < times; i++)
        {
            await Task.Yield();
            yield return value with { Number = i };
        }
    }

    public async Task<string> Ask(Packed question) => (await this.Clients.Caller.Question(question)).Text;
    public Task Tell(Packed value) => this.Clients.All.Told(value);
}


/// <summary>
/// Which format a connection uses: a transport's own, the hub's, the app's, or JSON - agreed on in the handshake
/// </summary>
public class SerializerTests : IAsyncLifetime
{
    const string ServiceType = "_sertest._tcp";
    static readonly HubHostInfo Host = HttpHubHost.FromUrl(new Uri("http://localhost"));

    static SerializerTests()
    {
        Json.AddContext(TestJsonContext.Default);
        Json.AddContext(FormatJsonContext.Default);
    }

    readonly List<ServiceProvider> clients = new();
    readonly FormatHubSettings settings = new();
    readonly ScrambledSerializer hostScrambled = new();
    TestHttpServer app = null!;


    public async ValueTask InitializeAsync()
    {
        var builder = HttpServer.CreateBuilder();
        builder.Options.Port = 0;
        builder.Services.AddSingleton(this.settings);
        builder.Services.AddUniversalServer(server => server
            .Http(o =>
            {
                o.Advertise = false;
                o.ManageHttpServer = false;
            })
            .AddHub<FormatHub>("formats", h => h
                .AllowAnyone()
                .UseHttp(ServiceType, serverSentEvents: true)
                .Serializer(this.hostScrambled)
                .Serializer<HttpHostTransport>(new MessagePackHubSerializer()))
            .AddHub<OtherHub>("default", h => h.AllowAnyone().UseHttp(ServiceType)));
        this.app = TestHttpServer.For(builder.Build());
        await this.app.Services.GetRequiredService<IUniversalHubHost>().Start();
    }


    public async ValueTask DisposeAsync()
    {
        foreach (var c in this.clients)
            await c.DisposeAsync();
        await this.app.DisposeAsync();
    }


    static CancellationToken Token => TestContext.Current.CancellationToken;

    string? FormatOf(string name)
    {
        var endpoint = this.app.Services.GetRequiredService<IHubContext<FormatHub>>().TransportEndpoint;
        var client = this.app.Services.GetRequiredService<IHubContext<FormatHub>>().ConnectedClients.Single(x => x.Name == name);
        return endpoint.GetSerializer(client.Id);
    }


    IUniversalHubClient<TContract> Client<TContract>(string hubName, Action<UniversalHubClientOptions>? configure = null, IHubSerializer? app = null) where TContract : class
    {
        var services = new ServiceCollection().AddLogging();
        if (app != null)
            services.AddSingleton(app);
        var sp = services
            .AddUniversalHubClient<TContract>(hubName, o =>
            {
                o.UseHttp(ServiceType, h => h.MessageHandlerFactory = () => this.app.Server.CreateInMemoryHandler());
                configure?.Invoke(o);
            })
            .BuildServiceProvider();
        this.clients.Add(sp);
        return sp.GetRequiredService<IUniversalHubClient<TContract>>();
    }


    async Task<(IFormatHub Hub, ConcurrentQueue<Packed> Told)> Connect(string name, Action<UniversalHubClientOptions>? configure = null, IHubSerializer? app = null)
    {
        var client = this.Client<IFormatHub>("formats", configure, app);
        var told = new ConcurrentQueue<Packed>();
        client.Hub.Told += told.Enqueue;
        client.Hub.Question = q => Task.FromResult(q with { Text = $"{name} heard {q.Text}" });
        await client.Connect(Host, new HubConnectOptions(name), Token);
        return (client.Hub, told);
    }


    static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 250 && !condition(); i++)
            await Task.Delay(20, Token);
        Assert.True(condition(), "condition not met in time");
    }


    // everything a hub carries, in whatever format the connection agreed on
    static async Task Exercise(string name, IFormatHub hub, ConcurrentQueue<Packed> told)
    {
        await WaitFor(() => told.Contains(new Packed("welcome", 0)));
        Assert.Equal(new Packed("hi", 1), await hub.Echo(new Packed("hi", 1)));
        Assert.Equal([new Packed("x", 2), new Packed("x", 2)], await hub.Repeat(new Packed("x", 2), 2));
        Assert.Equal($"{name} heard who", await hub.Ask(new Packed("who", 0)));

        var items = new List<Packed>();
        await foreach (var item in hub.Stream(new Packed("s", 0), 3).WithCancellation(Token))
            items.Add(item);
        Assert.Equal([0, 1, 2], items.Select(x => x.Number));
    }


    [Fact]
    public async Task ATransportsOwnFormatIsUsedWhenBothSidesHaveIt()
    {
        var (hub, told) = await this.Connect("Alice", o => o.Serializer<HttpClientTransport>(new MessagePackHubSerializer()));

        Assert.Equal("msgpack", this.FormatOf("Alice"));
        await Exercise("Alice", hub, told);
        Assert.Equal(0, this.hostScrambled.Used);
    }


    [Fact]
    public async Task AClientWithoutTheTransportsFormatUsesTheHubs()
    {
        var own = new ScrambledSerializer();
        var (hub, told) = await this.Connect("Bob", o => o.Serializer(own));

        Assert.Equal("scrambled", this.FormatOf("Bob"));
        await Exercise("Bob", hub, told);
        Assert.True(own.Used > 0 && this.hostScrambled.Used > 0);
    }


    [Fact]
    public async Task TheAppsSerializerIsOfferedToo()
    {
        var (hub, told) = await this.Connect("App", app: new ScrambledSerializer());

        Assert.Equal("scrambled", this.FormatOf("App"));
        await Exercise("App", hub, told);
    }


    [Fact]
    public async Task TwoSidesWithNothingElseInCommonUseJson()
    {
        // the client's first choice is one the host has never heard of
        var (hub, told) = await this.Connect("Carol", o => o.Serializer<HttpClientTransport>(new ScrambledSerializer("unheard-of")));

        Assert.Equal("json", this.FormatOf("Carol"));
        await Exercise("Carol", hub, told);
    }


    [Fact]
    public async Task OnePushReachesEachClientInItsOwnFormat()
    {
        var pack = await this.Connect("Pack", o => o.Serializer<HttpClientTransport>(new MessagePackHubSerializer()));
        var scrambled = await this.Connect("Scrambled", o => o.Serializer(new ScrambledSerializer()));
        var json = await this.Connect("Json");
        var used = this.hostScrambled.Used;

        await pack.Hub.Tell(new Packed("everyone", 7));

        foreach (var told in new[] { pack.Told, scrambled.Told, json.Told })
            await WaitFor(() => told.Contains(new Packed("everyone", 7)));
        Assert.Equal(used + 1, this.hostScrambled.Used);
    }


    [Fact]
    public async Task ATransportsFormatIsOnlyForThatTransport()
    {
        var client = this.Client<IFormatHub>("formats", o => o
            .UseHttpSse(ServiceType, h => h.MessageHandlerFactory = () => this.app.Server.CreateInMemoryHandler())
            .Serializer<HttpClientTransport>(new MessagePackHubSerializer()));
        await client.Connect(HttpHubHost.FromUrl(new Uri("http://localhost")), new HubConnectOptions("Sse").Only<HttpSseClientTransport>(), Token);

        Assert.Equal("json", this.FormatOf("Sse"));
        Assert.Equal(new Packed("hi", 1), await client.Hub.Echo(new Packed("hi", 1)));
    }


    [Fact]
    public async Task HubsWithoutTheirOwnUseTheAppsSerializer()
    {
        var client = this.Client<IOtherHub>("default");
        await client.Connect(Host, new HubConnectOptions("Alice"), Token);
        Assert.Equal("pong", await client.Hub.Ping());
    }


    [Theory]
    [InlineData(null, true)]
    [InlineData("json", true)]
    [InlineData("scrambled", true)]
    [InlineData("protobuf", false)]
    public async Task AnOlderClientSendsOneNameAndIsHeldToIt(string? name, bool accepted)
    {
        var context = this.app.Services.GetRequiredService<IHubContext<FormatHub>>();
        var rejection = await context.TransportEndpoint.Connect(
            "old-1",
            new HandshakeInfo(FrameCodec.ProtocolVersion, "Old", null, null, Serializer: name),
            new SilentChannel(),
            Token
        );

        if (accepted)
        {
            Assert.Null(rejection);
            Assert.Equal(name ?? "json", context.TransportEndpoint.GetSerializer("old-1"));
        }
        else
        {
            Assert.Contains("Serializer mismatch", rejection);
            Assert.Contains("scrambled, json", rejection);
            Assert.Contains("protobuf", rejection);
        }
    }


    [Fact]
    public async Task AClientCallBeforeTheFormatIsKnownFailsAtOnce()
    {
        this.settings.CallOnConnect = true;
        await this.Connect("Several", o => o.Serializer<HttpClientTransport>(new MessagePackHubSerializer()));
        var error = Assert.IsType<InvalidOperationException>(Assert.Single(this.settings.Errors));
        Assert.Contains("OnConnectedAsync", error.Message);

        // one that offered a single format has nothing to wait for
        this.settings.Errors.Clear();
        await this.Connect("One");
        Assert.Empty(this.settings.Errors);
    }


    [Fact]
    public async Task ATypeMessagePackHasNoFormatterForSaysSo()
    {
        var (hub, _) = await this.Connect("Alice", o => o.Serializer<HttpClientTransport>(new MessagePackHubSerializer()));

        var error = await Assert.ThrowsAnyAsync<Exception>(() => hub.Unknown(new NotPacked("x")));

        Assert.Contains(nameof(NotPacked), error.ToString());
        Assert.Equal(new Packed("still", 1), await hub.Echo(new Packed("still", 1)));
    }


    [Fact]
    public void ArgumentsAreEncodedOnceForEachFormat()
    {
        var (first, second) = (new ScrambledSerializer("a"), new ScrambledSerializer("b"));
        var writer = new HubArgumentWriter(first).Write(1).Write("two");

        Assert.Same(writer.ToArray(), writer.ToArray());
        Assert.Equal(2, first.Used);
        var other = writer.ToArray(second);
        Assert.Equal(2, second.Used);

        var reader = new HubArgumentReader(second, other);
        Assert.Equal(2, reader.Count);
        Assert.Equal(1, reader.Read<int>());
        Assert.Equal("two", reader.Read<string>());
    }


    [Fact]
    public void ValuesLargerThanTheFirstBufferSurviveItsGrowth()
    {
        var text = new string('x', 200_000);
        var bytes = new HubArgumentWriter(new MessagePackHubSerializer()).Write("a").Write(text).Write(3).ToArray();

        var reader = new HubArgumentReader(new MessagePackHubSerializer(), bytes);
        Assert.Equal("a", reader.Read<string>());
        Assert.Equal(text, reader.Read<string>());
        Assert.Equal(3, reader.Read<int>());
    }


    [Fact]
    public void ASerializerForATransportThatIsntUsedThrowsAtRegistration()
    {
        var server = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddUniversalServer(s => s
            .AddHub<OtherHub>("other", h => h.UseHttp(ServiceType).Serializer<MultipeerHostTransport>(new ScrambledSerializer()))));
        Assert.Contains(nameof(MultipeerHostTransport), server.Message);

        var client = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddUniversalHubClient<IOtherHub>("other", o => o
            .UseHttp(ServiceType)
            .Serializer<MultipeerClientTransport>(new ScrambledSerializer())));
        Assert.Contains(nameof(MultipeerClientTransport), client.Message);
    }


    sealed class SilentChannel : IHubPeerChannel
    {
        public Task Push(string eventName, byte[] arguments, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task Disconnect(HubDisconnect disconnect, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}


/// <summary>
/// JSON with every byte flipped, so nothing else can read it, nor it anything else
/// </summary>
public sealed class ScrambledSerializer(string name = "scrambled") : IHubSerializer
{
    readonly JsonHubSerializer json = new();
    int used;

    public string Name => name;
    public int Used => Volatile.Read(ref this.used);

    public byte[] Serialize<T>(T value)
    {
        Interlocked.Increment(ref this.used);
        return Flip(this.json.Serialize(value));
    }

    public T Deserialize<T>(ReadOnlySpan<byte> data) => this.json.Deserialize<T>(Flip(data));

    static byte[] Flip(ReadOnlySpan<byte> data)
    {
        var flipped = data.ToArray();
        foreach (ref var b in flipped.AsSpan())
            b = (byte)~b;
        return flipped;
    }
}


[System.Text.Json.Serialization.JsonSerializable(typeof(Packed))]
[System.Text.Json.Serialization.JsonSerializable(typeof(NotPacked))]
[System.Text.Json.Serialization.JsonSerializable(typeof(List<Packed>))]
partial class FormatJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
