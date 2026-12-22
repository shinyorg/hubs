using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shiny.BluetoothLE.Hosting;
using Shiny.UniversalHubs.Protocol;

namespace Shiny.UniversalHubs.Tests;

[UniversalHubContract]
public interface ITarget
{
    Task<Payload> Echo(Payload payload);
    Task Fail();
    void Note(int number);
    IAsyncEnumerable<int> Count(int to, CancellationToken cancellationToken);
    Task<int> Sum(IAsyncEnumerable<int> numbers);
    Task<string> Upload(HubFile file);
    Task<HubFile> Download(int size);
    Task<HubMedia> OpenEcho();
    Task<string> AskMe(string question);
    Task<string> AskForFile();
    Task Shout(string text);
    Func<string, Task<string>> Ask { get; set; }
    Func<string, Task<HubFile>> GiveFile { get; set; }
    event Action<string> Said;
}


/// <summary>
/// What a corrupted call may do here is small: nothing takes a size, count or time from a client without a limit
/// </summary>
public class TargetHub : UniversalHub<ITarget>
{
    public Task<Payload> Echo(Payload payload) => Task.FromResult(payload);
    public Task Fail() => throw new HubException("No");
    public void Note(int number) { }

    public async IAsyncEnumerable<int> Count(int to, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        for (var i = 0; i < Math.Min(to, 100); i++)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            yield return i;
        }
    }

    public async Task<int> Sum(IAsyncEnumerable<int> numbers)
    {
        var sum = 0;
        await foreach (var number in numbers.WithCancellation(this.Context.ConnectionAborted))
            sum = unchecked(sum + number);
        return sum;
    }

    public async Task<string> Upload(HubFile file)
    {
        await using var reading = file.OpenRead();
        var buffer = new byte[4096];
        var total = 0;
        int read;
        while (total < 1_000_000 && (read = await reading.ReadAsync(buffer, this.Context.ConnectionAborted)) > 0)
            total += read;
        return $"{file.Name}:{total}";
    }

    public Task<HubFile> Download(int size) => Task.FromResult(HubFile.FromStream(new MemoryStream(new byte[Math.Clamp(size, 0, 100_000)]), "zeros"));

    public Task<HubMedia> OpenEcho()
    {
        var media = new HubMedia(HubMediaMode.Reliable, 2000);
        _ = Task.Run(async () => await media.RelayTo(media));
        return Task.FromResult(media);
    }

    public Task<string> AskMe(string question) => this.Clients.Caller.Ask(question);

    public async Task<string> AskForFile()
    {
        await using var file = await this.Clients.Caller.GiveFile("notes");
        using var reader = new StreamReader(file.OpenRead());
        var buffer = new char[1000];
        return new string(buffer, 0, await reader.ReadBlockAsync(buffer));
    }

    public Task Shout(string text) => this.Clients.All.Said(text);
}


/// <summary>
/// On their own: they look for exceptions anywhere in the process, and other tests cause some on purpose
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public class HostileInput
{
    public const string Name = "Hostile input";
}


/// <summary>
/// What another device sends can be anything. It may be refused, or end the connection. It must never reach code that trusts
/// it, take memory without a limit, or trouble anybody else.
/// </summary>
[Collection(HostileInput.Name)]
public class HostileInputTests : IAsyncLifetime
{
    const string Service = "9C000000-0000-4000-8000-000000000001";
    const string Characteristic = "9C000000-0000-4000-8000-000000000002";
    static CancellationToken Token => TestContext.Current.CancellationToken;

    static HostileInputTests() => Json.AddContext(TestJsonContext.Default);

    readonly FakeMultipeerNetwork multipeer = new();
    readonly FakeNearbyNetwork nearby = new();
    readonly FakeHostingManager bluetooth = new();
    readonly FakeNearbyRadio hostRadio;
    readonly List<ServiceProvider> containers = new();
    IServiceProvider host = null!;
    Microsoft.AspNetCore.Builder.WebApplication web = null!;

    public HostileInputTests() => this.hostRadio = this.nearby.CreateDevice();


    public async ValueTask InitializeAsync()
    {
        // also on ASP.NET Core: Kestrel on a loopback port, beside the HttpServer
        var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        Microsoft.AspNetCore.Hosting.WebHostBuilderKestrelExtensions.UseKestrel(builder.WebHost, k => k.Listen(IPAddress.Loopback, 0));
        builder.Services
            .AddLogging()
            .AddSingleton<IMultipeerLink>(this.multipeer)
            .AddSingleton<INearbyRadio>(this.hostRadio)
            .AddSingleton<IBleHostingManager>(this.bluetooth)
            .AddUniversalServer(server => server
                .Configure(o =>
                {
                    o.LocalName = "Target";
                    o.HostId = "target";
                    o.ResumeWindow = TimeSpan.Zero;
                })
                .HttpServer(x =>
                {
                    x.Options.Address = IPAddress.Loopback;
                    x.Options.Port = 0;
                })
                .Http(o => o.Advertise = false)
                .Multipeer("target")
                .Nearby("target")
                .AspNetCore(o => o.StartWithApp = false)
                .AddHub<TargetHub>("target", h => h.AllowAnyone().UseHttp().UseMultipeer().UseNearby().UseBluetoothLE(Service, Characteristic).UseAspNetCore()));
        this.web = builder.Build();
        Microsoft.AspNetCore.Builder.WebSocketMiddlewareExtensions.UseWebSockets(this.web);
        this.web.MapUniversalHubs();
        await this.web.StartAsync();
        this.host = this.web.Services;
        await this.host.GetRequiredService<IUniversalHubHost>().Start();
    }


    public async ValueTask DisposeAsync()
    {
        foreach (var container in Enumerable.Reverse(this.containers))
            await container.DisposeAsync();
        await this.host.GetRequiredService<IUniversalHubHost>().Stop();
        await this.web.StopAsync();
        await this.web.DisposeAsync();
    }


    // ---- the decoders, one by one ----

    [Fact]
    public void DecodersOnlyRefuse()
    {
        var pushes = new[] { "Echo", "Said" };
        var peer = PeerProtocol.Encode(new PeerSend(PeerMessageKind.Invoke, 300, "Echo", Encoding.UTF8.GetBytes("""[{"text":"a"}]""")));
        var frame = FrameCodec.Encode(FrameKind.Invoke, 7, "Echo", new byte[90], 60);
        var trace = new byte[HubDiagnostics.TraceSize];
        Random.Shared.NextBytes(trace);
        var tracedPeer = PeerProtocol.Encode(new PeerSend(PeerMessageKind.Stream, 9, "Echo", new byte[] { 1, 2, 3 }) { Number = 1, Trace = trace });
        var traced = FrameCodec.Traced(FrameKind.Invoke, [1, 2, 3], trace);
        var tracedFrame = FrameCodec.Encode(traced.Kind, 8, "Echo", traced.Payload, 500);
        using var author = MeshIdentity.Create();
        var decoders = new (string Name, Action<byte[]> Decode, byte[][] Samples)[]
        {
            ("peer message", x => PeerProtocol.Decode(x, pushes, 4096), [peer, tracedPeer]),
            ("trace", x => HubDiagnostics.ReadTrace(x), [trace]),
            ("GATT frames", x =>
            {
                var frames = new MessageReassembler(4096, TimeSpan.FromSeconds(5)) { TakesCompressed = true };
                frames.Add(x);
                frames.Add(x);
            }, [frame[0], frame[^1], tracedFrame[0]]),
            ("lane frame", x => LaneFrame.TryDecode(x, out _), [LaneFrame.Encode(new HubLaneMessage(HubLaneMessageKind.Data, 300, new byte[20]))]),
            ("lane handle", x => HubLaneHandle.Read(x), [new HubLaneHandle(4, "a.jpg", 100).ToBytes()]),
            ("handshake", x => ProtocolSerializer.ReadHandshake(x), [ProtocolSerializer.Serialize(new HandshakeInfo(FrameCodec.ProtocolVersion, "a", "1", new()))]),
            ("compressed", x => HubCompression.Unpack(x, 4096), [HubCompression.Pack(new byte[2000], 100, false)!]),
            ("Bluetooth link record", x => BleLinkProtocol.DecodeInfo(x), [BleLinkProtocol.EncodeInfo(129, true)]),
            ("invitation", x => MultipeerProtocol.DecodeInvitation(x), [MultipeerProtocol.EncodeInvitation("target", [1, 2, 3])]),
            ("Nearby endpoint", x => NearbyProtocol.DecodeEndpointInfo(x), [this.hostRadio.AdvertisedInfo!]),
            ("Nearby request", x => NearbyProtocol.DecodeRequestInfo(x), [NearbyProtocol.EncodeRequestInfo("Phone")]),
            ("Nearby frame", x => NearbyProtocol.ReadFrame(x), [NearbyProtocol.Frame(NearbyFrameKind.Message, true, 3, [1, 2])]),
            ("POST body", x => HubWebOrigins.ReadFrames(x), [[0, 0, 0, 2, 1, 2, 0, 0, 0, 1, 3]]),
            ("host clock", x => DeviceClock.Read(x), [new byte[8]]),
            ("mesh request", x => MeshRequest.Read(x), [new MeshRequest(TimeSpan.FromHours(1), new byte[65], new byte[32], "Echo", [1]).ToBytes()]),
            ("mesh key", x => MeshIdentity.NodeIdFor(x), [author.PublicKey])
        };

        var random = new Random(3);
        var wrong = new List<string>();
        foreach (var (name, decode, samples) in decoders)
        {
            void Try(byte[] data)
            {
                try
                {
                    decode(data);
                }
                catch (Exception ex) when (ex is HubProtocolException or JsonException)
                {
                    // refused
                }
                catch (Exception ex)
                {
                    wrong.Add($"{name}: {ex.GetType().Name} for {Convert.ToHexString(data)}");
                }
            }

            foreach (var sample in samples)
            {
                for (var length = 0; length <= sample.Length; length++)
                    Try(sample[..length]);
                for (var i = 0; i < 5000; i++)
                    Try(Corrupt(random, sample));
            }
            for (var i = 0; i < 2000; i++)
            {
                var noise = new byte[random.Next(80)];
                random.NextBytes(noise);
                Try(noise);
            }
        }
        Assert.True(wrong.Count == 0, String.Join('\n', wrong.DistinctBy(x => x[..x.IndexOf(" for ")]).Take(20)));
    }


    [Fact]
    public void ACompressedBombIsStoppedAtTheLimit()
    {
        // 100 MB of zeros in a few hundred KB
        var bomb = HubCompression.Pack(new byte[100_000_000], 100, false)!;
        Assert.True(bomb.Length < 1_000_000);
        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<HubProtocolException>(() => HubCompression.Unpack(bomb, 1_000_000));
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 8_000_000);
    }


    [Theory]
    [InlineData("data: ")]
    [InlineData("")]
    [InlineData("event: ")]
    public async Task AnEndlessLineFromAHostEndsTheStream(string start)
    {
        var endless = new EndlessText(start);
        await Assert.ThrowsAsync<HubProtocolException>(() => SseClientFrames.ReadEvent(new SseClientFrames.LineReader(endless, 100_000), 100_000, Token)).WaitAsync(TimeSpan.FromSeconds(20), Token);
        Assert.InRange(endless.Taken, 0, 1_000_000);
    }

    sealed class EndlessText(string start) : TextReader
    {
        public long Taken { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            // a reader without a limit would go on until the memory is gone
            if (this.Taken > 50_000_000)
                return ValueTask.FromResult(0);

            buffer.Span.Fill('x');
            for (var i = this.Taken; i < start.Length && i - this.Taken < buffer.Length; i++)
                buffer.Span[(int)(i - this.Taken)] = start[(int)i];
            this.Taken += buffer.Length;
            return ValueTask.FromResult(buffer.Length);
        }
    }


    // ---- whole connections ----

    /// <summary>
    /// One transport as an attacker sees it: what was said on it once, and ways to say something else
    /// </summary>
    sealed class Wire
    {
        readonly List<byte[]> toHost = new();
        readonly List<byte[]> toClient = new();
        public bool IsRecording { get; set; } = true;

        public void Heard(bool toTheHost, byte[] data)
        {
            var list = toTheHost ? this.toHost : this.toClient;
            if (this.IsRecording)
            {
                lock (list)
                    list.Add(data.ToArray());
            }
        }

        public byte[][] ToHost { get { lock (this.toHost) return this.toHost.ToArray(); } }
        public byte[][] ToClient { get { lock (this.toClient) return this.toClient.ToArray(); } }

        /// <summary>
        /// A new connection to the host
        /// </summary>
        public required Func<Task<(Func<byte[], Task> Send, Action Close)>> Attack { get; init; }

        /// <summary>
        /// Says something to the genuine client in the host's place
        /// </summary>
        public Action<byte[]>? ToGenuineClient { get; set; }

        /// <summary>
        /// Ends what connects the two devices, so the next connection has a new one
        /// </summary>
        public Action Cut { get; init; } = () => { };

        public required IUniversalHubClient<ITarget> Client { get; init; }
        public required HubHostInfo Host { get; init; }
    }


    IUniversalHubClient<ITarget> Client(Action<IServiceCollection> services, Action<UniversalHubClientOptions> options)
    {
        var client = new ServiceCollection().AddLogging();
        services(client);
        client.AddUniversalHubClient<ITarget>("target", options);
        var provider = client.BuildServiceProvider();
        this.containers.Add(provider);
        return provider.GetRequiredService<IUniversalHubClient<ITarget>>();
    }


    async Task<Wire> Open(string transport)
    {
        switch (transport)
        {
            case "Multipeer":
            {
                var client = this.Client(x => x.AddSingleton<IMultipeerLink>(this.multipeer), o => o.UseMultipeer("target", m => m.DisplayName = "Genuine"));
                var wire = new Wire
                {
                    Client = client,
                    Host = await client.DiscoverAll().FirstAsync().ToTask(Token),
                    Attack = async () =>
                    {
                        var ad = this.multipeer.Advertisements.Last();
                        var connection = (FakeMultipeerConnection)await this.multipeer.Connect(new FakePeer(ad.DisplayName), new MultipeerInvite(MultipeerProtocol.EncodeInvitation("target", null)), TimeSpan.FromSeconds(5), Token);
                        connection.Start(new Deaf());
                        return (x =>
                        {
                            connection.Inject(x);
                            return Task.CompletedTask;
                        }, connection.Drop);
                    }
                };
                this.multipeer.Opening = (near, far) =>
                {
                    near.InBetween = x => { wire.Heard(true, x); return x; };
                    far.InBetween = x => { wire.Heard(false, x); return x; };
                    if (wire.IsRecording)
                        wire.ToGenuineClient = far.Inject;
                };
                return wire;
            }

            case "Nearby":
            {
                var radio = this.nearby.CreateDevice();
                var client = this.Client(x => x.AddSingleton<INearbyRadio>(radio), o => o.UseNearby("target", n => n.EndpointName = "Genuine"));
                var wire = new Wire
                {
                    Client = client,
                    Host = await client.DiscoverAll().FirstAsync().ToTask(Token),
                    Attack = async () =>
                    {
                        var evil = this.nearby.CreateDevice();
                        var listener = new DeafRadio(evil);
                        evil.Start(listener);
                        await evil.RequestConnection(this.hostRadio.EndpointId, NearbyProtocol.EncodeRequestInfo("Evil"));
                        await listener.Connected.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
                        return (x =>
                        {
                            evil.SendBytes(this.hostRadio.EndpointId, Fit(x));
                            return Task.CompletedTask;
                        }, evil.DropAll);
                    },
                    Cut = radio.DropAll,
                    ToGenuineClient = x => this.hostRadio.SendBytes(radio.EndpointId, Fit(x))
                };
                this.nearby.Heard = (from, x) =>
                {
                    if (from == radio.EndpointId)
                        wire.Heard(true, x);
                    else if (from == this.hostRadio.EndpointId)
                        wire.Heard(false, x);
                };
                return wire;
            }

            case "Bluetooth link" or "Bluetooth GATT":
            {
                var isLink = transport == "Bluetooth link";
                var device = new FakeBlePeripheral(this.bluetooth, "genuine", "Target") { FailL2Cap = !isLink };
                var characteristic = this.bluetooth.Characteristic(Characteristic);
                var wire = new Wire
                {
                    Client = this.Client(
                        x => x.AddSingleton<Shiny.BluetoothLE.IBleManager>(new FakeBleManager()),
                        o => o.UseBluetoothLE(Service, Characteristic)
                    ),
                    Cut = device.Drop,
                    Host = new HubHostInfo("Target", "Target", "target").With(typeof(BleClientTransport), new BleHubEndpoint(device, "Target", -50), []),
                    Attack = async () =>
                    {
                        var id = "evil-" + Guid.NewGuid();
                        if (isLink)
                        {
                            var link = this.bluetooth.ConnectL2Cap(this.bluetooth.L2CapListeners.First(), id);
                            return (async x => await link.Central.Write(x).ToTask(), link.Close);
                        }

                        var central = new FakeCentral(id);
                        await characteristic.Subscribe(central);
                        return (async x =>
                        {
                            try
                            {
                                await characteristic.Write(central, x);
                            }
                            catch (InvalidOperationException)
                            {
                                // the write was refused, which is an answer: on with the next
                            }
                        }, () => _ = characteristic.Unsubscribe(central));
                    }
                };
                if (isLink)
                {
                    this.bluetooth.Heard = wire.Heard;
                    wire.ToGenuineClient = x => device.Links[^1].Host.Write(x).Subscribe(_ => { }, _ => { });
                }
                else
                {
                    characteristic.Written = x => wire.Heard(true, x);
                    characteristic.Notified = (_, x) => wire.Heard(false, x);
                    wire.ToGenuineClient = x => characteristic.Notified!("genuine", x);
                }
                return wire;
            }

            case "WebSocket":
            case "ASP.NET Core WebSocket":
            {
                // the same connection code as the Bluetooth link's, whose recording has the frames: this is about the upgrade and the socket
                var frames = await this.Open("Bluetooth link");
                await this.UseEverything(frames);
                await frames.Client.Disconnect();
                var url = new Uri(transport == "WebSocket" ? this.host.GetRequiredService<HttpHostTransport>().ListenUrls[0] : this.web.Urls.First());
                var wire = new Wire
                {
                    Client = this.Client(_ => { }, o => o.UseHttp()),
                    Host = HttpHubHost.FromUrl(url),
                    Attack = async () =>
                    {
                        var socket = new ClientWebSocket();
                        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{url.Port}/hubs/target"), Token);
                        return (x => socket.State == WebSocketState.Open ? socket.SendAsync(x, WebSocketMessageType.Binary, true, Token) : Task.CompletedTask, socket.Abort);
                    }
                };
                foreach (var frame in frames.ToHost.Where(x => x.Length > BleLinkProtocol.HeaderSize && x[4] == (byte)BleLinkFrameKind.Message))
                    wire.Heard(true, frame[BleLinkProtocol.HeaderSize..]);
                return wire;
            }

            default:
                throw new ArgumentException(transport);
        }
    }


    // the radio itself takes no more than this at once
    static byte[] Fit(byte[] payload) => payload.Length > NearbyProtocol.MaxBytesPayloadSize ? payload[..NearbyProtocol.MaxBytesPayloadSize] : payload;


    sealed class Deaf : IPeerConnectionHandler
    {
        public void Received(ReadOnlyMemory<byte> message) { }
        public void FileReceived(string name, string? path, Exception? error) { }
        public void FileProgress(string name, double progress) { }
        public void Closed() { }
    }

    sealed class DeafRadio(FakeNearbyRadio radio) : INearbyRadioListener
    {
        public TaskCompletionSource Connected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void EndpointFound(string endpointId, byte[] info) { }
        public void EndpointLost(string endpointId) { }
        public void ConnectionInitiated(string endpointId, byte[] info, bool incoming, string? authenticationDigits = null, byte[]? rawAuthenticationToken = null) => _ = radio.AcceptConnection(endpointId);
        public void ConnectionResult(string endpointId, bool connected, string? error) => this.Connected.TrySetResult();
        public void Disconnected(string endpointId) { }
        public void BytesReceived(string endpointId, byte[] data) { }
    }


    /// <summary>
    /// A genuine client does everything there is to do once
    /// </summary>
    async Task UseEverything(Wire wire)
    {
        var client = wire.Client;
        client.Hub.Ask = x => Task.FromResult(x + "!");
        client.Hub.GiveFile = x => Task.FromResult(HubFile.FromStream(new MemoryStream(new byte[500]), x));
        await client.Connect(wire.Host, new HubConnectOptions("Genuine"), Token);

        Assert.Equal(new Payload("a", 1), await client.Hub.Echo(new Payload("a", 1)));
        await client.Hub.Echo(new Payload(new string('x', 60_000), 2));
        await Assert.ThrowsAsync<HubRemoteException>(() => client.Hub.Fail());
        client.Hub.Note(1);
        await foreach (var _ in client.Hub.Count(5, Token)) { }
        Assert.Equal(6, await client.Hub.Sum(AsyncEnumerable.Range(0, 4)));
        Assert.Equal("up:20000", await client.Hub.Upload(HubFile.FromStream(new MemoryStream(new byte[20_000]), "up")));
        await using (var file = await client.Hub.Download(10_000))
            await file.OpenRead().CopyToAsync(Stream.Null, Token);
        await using (var media = await client.Hub.OpenEcho())
        {
            await media.Send(new byte[100], Token);
            await foreach (var _ in media.Receive(Token))
                break;
        }
        Assert.Equal("eh!", await client.Hub.AskMe("eh"));
        await client.Hub.AskForFile();
        await client.Hub.Shout("hi");
        await client.MeasureLatency();
    }


    internal static byte[] Corrupt(Random random, byte[] data)
    {
        var result = data.ToList();
        for (var i = random.Next(1, 4); i > 0; i--)
        {
            var at = random.Next(result.Count + 1);
            switch (random.Next(7))
            {
                case 0 when at < result.Count:
                    result[at] ^= (byte)(1 << random.Next(8));
                    break;
                case 1 when at < result.Count:
                    result[at] = (byte)random.Next(256);
                    break;
                case 2 when at < result.Count:
                    // the values lengths and counts go wrong at
                    result[at] = random.Next(4) switch { 0 => 0, 1 => 0x7F, 2 => 0x80, _ => 0xFF };
                    break;
                case 3:
                    result.RemoveRange(at, result.Count - at);
                    break;
                case 4:
                    result.InsertRange(at, Enumerable.Range(0, random.Next(1, 9)).Select(_ => (byte)random.Next(256)));
                    break;
                case 5 when result.Count > 1:
                    var from = random.Next(result.Count);
                    result.InsertRange(at, result.GetRange(from, Math.Min(result.Count - from, random.Next(1, 40))));
                    break;
                case 6 when result.Count > 6:
                    // near the start, where everything that matters is
                    result[random.Next(6)] = (byte)random.Next(256);
                    break;
            }
        }
        return result.ToArray();
    }


    /// <summary>
    /// The conversation again, with some of it missing, twice or corrupted
    /// </summary>
    static IEnumerable<byte[]> Garble(Random random, byte[][] conversation, double wrong)
    {
        foreach (var message in conversation)
        {
            var dice = random.NextDouble();
            if (dice < wrong)
                yield return Corrupt(random, message);
            else if (dice < wrong * 1.2)
                yield return Corrupt(random, conversation[random.Next(conversation.Length)]);
            else if (dice > 0.03 * wrong + wrong * 1.2)
                yield return message;
            if (dice > 1 - 0.2 * wrong)
                yield return message;
        }
    }


    internal static void AssertNothingEscaped() => Assert.True(Escaped.All.IsEmpty, String.Join("\n\n", Escaped.All.Take(5)));

    static bool IsClosed(Exception ex) => ex is HubDisconnectedException or IOException or ObjectDisposedException or OperationCanceledException or WebSocketException
        // the fake Nearby radio's word for it
        or InvalidOperationException { Message: "Not connected" };


    // code that trusted what it was sent ends in one of these. Two are the JSON reader's own, about text that isn't UTF-8 and
    // numbers that don't fit: it catches them and throws a JsonException. "packet" is what HubMedia.Send tells an app whose packet is over what the
    // other side takes - here an attacker that says it takes 1 byte.
    static bool IsBlunder(Exception ex) => ex
        is NullReferenceException or IndexOutOfRangeException or InvalidCastException or KeyNotFoundException
        or (ArgumentException and not (DecoderFallbackException or ArgumentException { ParamName: "packet" })) or OverflowException or OutOfMemoryException or DivideByZeroException or FormatException { Source: not "System.Text.Json.Rethrowable" };


    /// <summary>
    /// Collects the exceptions the library's own code threw, also those it caught again
    /// </summary>
    internal static IDisposable WatchForBlunders(ConcurrentDictionary<string, int> blunders)
    {
        // passed on, one is thrown again elsewhere: where it came from is what counts
        var seen = new ConditionalWeakTable<Exception, object>();
        void OnThrown(object? sender, FirstChanceExceptionEventArgs e)
        {
            if (!IsBlunder(e.Exception) || !seen.TryAdd(e.Exception, seen))
                return;

            var frames = new System.Diagnostics.StackTrace(1, true).GetFrames()
                .Select(x => (x.GetMethod()?.DeclaringType?.Assembly, Place: $"{Path.GetFileName(x.GetFileName())}:{x.GetFileLineNumber()}"))
                .Where(x => x.Assembly?.GetName().Name?.StartsWith("Shiny.UniversalHubs") == true)
                .ToList();
            var trace = frames.Select(x => x.Place).Take(3);
            // the hub's own: an app gets null where a client sent it, as in any web framework
            if (frames.Count > 0 && frames[0].Assembly != typeof(HostileInputTests).Assembly)
                blunders.AddOrUpdate($"{e.Exception.GetType().Name} {e.Exception.Message.ReplaceLineEndings(" ")} at {String.Join(" < ", trace)}", 1, (_, n) => n + 1);
        }

        AppDomain.CurrentDomain.FirstChanceException += OnThrown;
        return System.Reactive.Disposables.Disposable.Create(() => AppDomain.CurrentDomain.FirstChanceException -= OnThrown);
    }


    [Theory]
    [InlineData("Multipeer")]
    [InlineData("Nearby")]
    [InlineData("Bluetooth link")]
    [InlineData("Bluetooth GATT")]
    [InlineData("WebSocket")]
    [InlineData("ASP.NET Core WebSocket")]
    public async Task AHostSurvivesAnythingAClientSends(string transport)
    {
        var wire = await this.Open(transport);
        await this.UseEverything(wire);
        wire.IsRecording = false;
        var conversation = wire.ToHost;
        Assert.InRange(conversation.Length, 20, 5000);

        var blunders = new ConcurrentDictionary<string, int>();
        var random = new Random(Seed);
        var memory = GC.GetTotalMemory(true);
        using (WatchForBlunders(blunders))
        {
            for (var round = 0; round < Rounds; round++)
            {
                var (send, close) = await wire.Attack();
                try
                {
                    // mostly right gets the furthest in
                    foreach (var message in Garble(random, conversation, random.NextDouble() * 0.3))
                        await send(message);
                }
                catch (Exception ex) when (IsClosed(ex))
                {
                    // hung up on, as it should be
                }
                // what it sent is still being worked on when it leaves
                if (round % 5 == 0)
                    await Task.Delay(20, Token);
                close();
            }

            // whoever was here before is still served, on the same connection
            Assert.Equal(new Payload("still", 1), await wire.Client.Hub.Echo(new Payload("still", 1)).WaitAsync(TimeSpan.FromSeconds(20), Token));
            // and nobody else is left behind
            await WaitFor(() => this.host.GetRequiredService<IHubContext<TargetHub>>().ConnectedClients.Count == 1);
        }
        Assert.True(blunders.IsEmpty, String.Join('\n', blunders.Take(20)));
        AssertNothingEscaped();
        Assert.InRange(GC.GetTotalMemory(true) - memory, Int64.MinValue, 200_000_000);
    }


    [Fact]
    public void ADeclaredLengthCostsNothingUntilItArrives()
    {
        var frames = new MessageReassembler(20_000_000, TimeSpan.FromSeconds(5));
        var first = FrameCodec.Encode(FrameKind.Invoke, 1, "Echo", new byte[10_000_000], 500)[0];
        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Null(frames.Add(first));
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 20_000);
    }


    [Fact]
    public async Task ASilentGattLinkIsLetGo()
    {
        this.host.GetRequiredService<UniversalServerOptions>().HandshakeTimeout = TimeSpan.FromMilliseconds(300);
        var hub = this.host.GetRequiredService<UniversalHubHost>().Hubs.Single();
        var session = this.host.GetRequiredService<BleHostTransport>().GetSession(hub);
        var characteristic = this.bluetooth.Characteristic(Characteristic);
        var told = 0;
        characteristic.Notified = (_, _) => Interlocked.Increment(ref told);
        var ping = FrameCodec.Encode(FrameKind.Ping, 1, null, [], 100)[0];

        // no more than there may be at once ...
        for (var i = 0; i < 200; i++)
        {
            var central = new FakeCentral($"silent-{i}");
            await characteristic.Subscribe(central);
            await characteristic.Write(central, ping);
            Assert.InRange(session.Links.Count(), 0, 32);
        }
        // ... and those not for long
        await WaitFor(() => !session.Links.Any());
        // each was told, beside its answer to the ping
        await WaitFor(() => Volatile.Read(ref told) >= 200);

        // one that does hand-shake stays past it
        var wire = await this.Open("Bluetooth GATT");
        await this.UseEverything(wire);
        await Task.Delay(500, Token);
        Assert.Equal(new Payload("still", 1), await wire.Client.Hub.Echo(new Payload("still", 1)));
        Assert.Single(session.Links);
    }


    /// <summary>
    /// One device that opens connection after connection and says nothing on them
    /// </summary>
    [Theory]
    [InlineData("Nearby")]
    [InlineData("Bluetooth link")]
    public async Task OneDeviceCantTakeEveryPlace(string transport)
    {
        var wire = await this.Open(transport);
        await wire.Client.Connect(wire.Host, new HubConnectOptions("Genuine"), Token);
        var (send, close) = await wire.Attack();
        for (uint id = 1; id <= 3000; id++)
        {
            await send(transport == "Nearby"
                ? NearbyProtocol.Frame(NearbyFrameKind.Open, true, id, [])
                : BleLinkProtocol.Frame(BleLinkFrameKind.Open, id, [BleLinkProtocol.Version]));
        }

        IPeerHostTransport host = transport == "Nearby"
            ? this.host.GetRequiredService<NearbyHostTransport>()
            : this.host.GetRequiredService<BleHostTransport>();
        await WaitFor(() => host.Sessions.Count(x => x.IsPending) <= 32);
        await WaitFor(() => host.Sessions.Count() <= 33);

        Assert.Equal(new Payload("still", 1), await wire.Client.Hub.Echo(new Payload("still", 1)));
        await wire.Client.Disconnect();
        await Connect(wire);
        close();
        await WaitFor(() => host.Sessions.Count() == 1);
    }


    /// <summary>
    /// What a radio or a socket hands over never throws back into it, and a goodbye counts whatever it says
    /// </summary>
    [Theory]
    [InlineData("Disconnect")]
    [InlineData("HostRenamed")]
    [InlineData("HandshakeReply")]
    [InlineData("nonsense")]
    public async Task AnUnreadableMessageEndsTheLinkCleanly(string what)
    {
        var wire = await this.Open("Multipeer");
        await wire.Client.Connect(wire.Host, new HubConnectOptions("Genuine"), Token);
        var ended = new TaskCompletionSource<HubDisconnect>();
        wire.Client.Disconnected += (_, x) => ended.TrySetResult(x);

        wire.ToGenuineClient!(what == "nonsense" ? [1, 2] : PeerProtocol.Encode(new PeerSend(Enum.Parse<PeerMessageKind>(what), 0, null, "{oops"u8.ToArray())));
        var reason = await ended.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        if (what == "Disconnect")
            Assert.Equal(HubDisconnectReason.ServerDisconnect, reason.Reason);
        AssertNothingEscaped();

        await Connect(wire);
        Assert.Equal(new Payload("still", 1), await wire.Client.Hub.Echo(new Payload("still", 1)));
    }


    [Theory]
    [InlineData("Multipeer")]
    [InlineData("Nearby")]
    [InlineData("Bluetooth link")]
    [InlineData("Bluetooth GATT")]
    public async Task AClientSurvivesAnythingAHostSends(string transport)
    {
        var wire = await this.Open(transport);
        await this.UseEverything(wire);
        wire.IsRecording = false;
        var conversation = wire.ToClient;
        await wire.Client.Disconnect();

        var blunders = new ConcurrentDictionary<string, int>();
        var random = new Random(Seed);
        using (WatchForBlunders(blunders))
        {
            for (var round = 0; round < Rounds / 4; round++)
            {
                wire.IsRecording = true;
                await Connect(wire);
                wire.IsRecording = false;
                // calls that wait for an answer while nonsense comes in
                var calls = new[] { Quietly(wire.Client.Hub.Echo(new Payload("a", 1))), Quietly(wire.Client.Hub.Download(1000)), Quietly(wire.Client.Hub.AskMe("b")) };
                try
                {
                    foreach (var message in Garble(random, conversation, random.NextDouble() * 0.3))
                        wire.ToGenuineClient!(message);
                }
                catch (Exception ex) when (IsClosed(ex))
                {
                }
                await wire.Client.Disconnect().WaitAsync(TimeSpan.FromSeconds(20), Token);
                await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(20), Token);
                wire.Cut();
            }
        }
        Assert.True(blunders.IsEmpty, String.Join('\n', blunders.Take(20)));
        AssertNothingEscaped();

        await Connect(wire);
        Assert.Equal(new Payload("still", 1), await wire.Client.Hub.Echo(new Payload("still", 1)));
        var said = new TaskCompletionSource<string>();
        wire.Client.Hub.Said += x => said.TrySetResult(x);
        await wire.Client.Hub.Shout("still");
        Assert.Equal("still", await said.Task.WaitAsync(TimeSpan.FromSeconds(10), Token));
    }


    // the link cut a moment ago may still be on its way out
    static async Task Connect(Wire wire)
    {
        for (var tries = 1; wire.Client.Status != HubClientStatus.Connected; tries++)
        {
            try
            {
                await wire.Client.Connect(wire.Host, new HubConnectOptions("Genuine"), Token).WaitAsync(TimeSpan.FromSeconds(20), Token);
            }
            catch (Exception ex) when (tries < 10 && ex is HubException or InvalidOperationException)
            {
                await Task.Delay(20, Token);
            }
        }
    }


    // more on request: HOSTILE_ROUNDS=2000 HOSTILE_SEED=5
    static int Rounds => Int32.TryParse(Environment.GetEnvironmentVariable("HOSTILE_ROUNDS"), out var x) ? x : 60;
    static int Seed => Int32.TryParse(Environment.GetEnvironmentVariable("HOSTILE_SEED"), out var x) ? x : 1;


    static async Task Quietly(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception)
        {
            // it can't succeed, but it has to end
        }
    }


    static async Task WaitFor(Func<bool> condition)
    {
        // looked at once each time: what is still going on may change it again
        var tries = 0;
        while (!condition())
        {
            Assert.True(tries++ < 1000, "condition not met in time");
            await Task.Delay(20, Token);
        }
    }
}
