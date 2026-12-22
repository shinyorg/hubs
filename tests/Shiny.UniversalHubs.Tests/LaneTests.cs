using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs.Tests;

[UniversalHubContract]
public interface ILaneHub
{
    Task<string> Upload(HubFile file, string folder);
    Task<string?> UploadMaybe(HubFile? file);
    Task Refuse(HubFile file);
    Task<string> ReadSome(HubFile file, int bytes);
    Task<HubFile> Download(int size);
    Task<HubFile> Echo(HubFile file);
    Task Fail(HubFile file);

    Task<int> Sum(IAsyncEnumerable<int> numbers);
    Task<int> TakeFirst(IAsyncEnumerable<int> numbers);
    IAsyncEnumerable<int> Double(IAsyncEnumerable<int> numbers, CancellationToken cancellationToken = default);

    Task<HubMedia> OpenEcho(bool reliable);
    Task Send(HubMedia media, int packets);
    Task<HubMedia> JoinRoom(string room);

    Task<string> AskForFile();
    Func<string, Task<HubFile>> GiveFile { get; set; }
    Func<HubFile, Task<int>> TakeFile { get; set; }
    Task<int> SendMeFile(int size);
}


public sealed class LaneState
{
    public Channel<string> Events { get; } = Channel.CreateUnbounded<string>();
    public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int Runs;
    public bool Waits;
}


public class LaneHub(LaneState state, IHubMediaRooms rooms) : UniversalHub<ILaneHub>
{
    public async Task<string> Upload(HubFile file, string folder)
    {
        Interlocked.Increment(ref state.Runs);
        await using var reading = file.OpenRead();
        using var hash = SHA256.Create();
        var buffer = new byte[10_000];
        long total = 0;
        int read;
        while ((read = await reading.ReadAsync(buffer, this.Context.ConnectionAborted)) > 0)
        {
            hash.TransformBlock(buffer, 0, read, null, 0);
            total += read;
            if (state.Waits && total >= 1_000_000)
            {
                state.Waits = false;
                state.Events.Writer.TryWrite("halfway");
                await state.Continue.Task;
            }
        }
        hash.TransformFinalBlock([], 0, 0);
        return $"{folder}/{file.Name}:{total}:{Convert.ToHexString(hash.Hash!)}:{file.ContentType}:{file.Properties?["album"]}";
    }

    public Task<string?> UploadMaybe(HubFile? file) => Task.FromResult(file?.Name);
    public Task Refuse(HubFile file) => throw new HubException("Too big");
    public Task Fail(HubFile file) => throw new InvalidOperationException("secret");

    public async Task<string> ReadSome(HubFile file, int bytes)
    {
        await using var reading = file.OpenRead();
        var buffer = new byte[bytes];
        await reading.ReadExactlyAsync(buffer);
        return Convert.ToHexString(buffer);
    }

    public Task<HubFile> Download(int size) => Task.FromResult(HubFile.FromStream(new MemoryStream(LaneTests.Content(size)), "made.bin"));
    public Task<HubFile> Echo(HubFile file) => Task.FromResult(file);

    public async Task<int> Sum(IAsyncEnumerable<int> numbers)
    {
        var sum = 0;
        await foreach (var number in numbers)
            sum += number;
        return sum;
    }

    public async Task<int> TakeFirst(IAsyncEnumerable<int> numbers)
    {
        await foreach (var number in numbers)
            return number;
        return -1;
    }

    public async IAsyncEnumerable<int> Double(IAsyncEnumerable<int> numbers, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var number in numbers.WithCancellation(cancellationToken))
            yield return number * 2;
    }

    public Task<HubMedia> OpenEcho(bool reliable)
    {
        var media = new HubMedia(reliable ? HubMediaMode.Reliable : HubMediaMode.Live, 2000);
        _ = Task.Run(async () =>
        {
            await media.RelayTo(media);
            state.Events.Writer.TryWrite("media closed");
        });
        return Task.FromResult(media);
    }

    public async Task Send(HubMedia media, int packets)
    {
        for (var i = 0; i < packets; i++)
            await media.Send(BitConverter.GetBytes(i));
        await media.DisposeAsync();
    }

    public Task<HubMedia> JoinRoom(string room) => Task.FromResult(rooms.Get(room).Join(this.Context.Client.Name!));

    public async Task<string> AskForFile()
    {
        await using var file = await this.Clients.Caller.GiveFile("notes");
        using var reader = new StreamReader(file.OpenRead());
        return await reader.ReadToEndAsync();
    }

    public Task<int> SendMeFile(int size) => this.Clients.Caller.TakeFile(HubFile.FromStream(new MemoryStream(LaneTests.Content(size)), "pushed"));
}


/// <summary>
/// HubFile, HubMedia and client streams, over real loopback sockets
/// </summary>
public class LaneTests : IAsyncLifetime
{
    static LaneTests() => Json.AddContext(TestJsonContext.Default);

    readonly LogSink log = new();
    readonly List<ServiceProvider> containers = new();
    readonly List<DroppingRelay> relays = new();
    readonly string folder = Directory.CreateTempSubdirectory("lanes-").FullName;

    static CancellationToken Token => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var container in Enumerable.Reverse(this.containers))
            await container.DisposeAsync();
        foreach (var relay in this.relays)
            relay.Dispose();
        Directory.Delete(this.folder, true);
    }


    internal static byte[] Content(int size)
    {
        var content = new byte[size];
        new Random(size).NextBytes(content);
        return content;
    }


    string Write(string name, byte[] content)
    {
        var path = Path.Combine(this.folder, name);
        File.WriteAllBytes(path, content);
        return path;
    }


    static string Expected(string folder, string name, byte[] content, string? type = null, string? album = null)
        => $"{folder}/{name}:{content.Length}:{Convert.ToHexString(SHA256.HashData(content))}:{type}:{album}";


    async Task<(ServiceProvider Services, LaneState State, Uri Url)> Host(Action<UniversalHubBuilder>? hub = null, Action<UniversalServerOptions>? server = null)
    {
        var host = new ServiceCollection()
            .AddLogging(x => x.AddProvider(this.log).SetMinimumLevel(LogLevel.Debug))
            .AddSingleton<LaneState>()
            .AddUniversalServer(s => s
                .Configure(o => server?.Invoke(o))
                .HttpServer(x =>
                {
                    x.Options.Address = IPAddress.Loopback;
                    x.Options.Port = 0;
                })
                .Http(o => o.Advertise = false)
                .AddHub<LaneHub>("lanes", h =>
                {
                    h.UseHttp(serverSentEvents: true);
                    hub?.Invoke(h);
                }))
            .BuildServiceProvider();
        this.containers.Add(host);
        await host.GetRequiredService<IUniversalHubHost>().Start(Token);
        return (host, host.GetRequiredService<LaneState>(), new Uri(host.GetRequiredService<HttpHostTransport>().ListenUrls[0]));
    }


    async Task<IUniversalHubClient<ILaneHub>> Connect(Uri url, bool serverSentEvents = false, string name = "Tester", TimeSpan? timeout = null)
    {
        var services = new ServiceCollection()
            .AddLogging(x => x.AddProvider(this.log).SetMinimumLevel(LogLevel.Debug))
            .ConfigureHubProtocol(o => o.RequestTimeout = timeout ?? o.RequestTimeout)
            .AddUniversalHubClient<ILaneHub>("lanes", o => _ = serverSentEvents ? o.UseHttpSse() : o.UseHttp())
            .BuildServiceProvider();
        this.containers.Add(services);
        var client = services.GetRequiredService<IUniversalHubClient<ILaneHub>>();
        await client.Connect(HttpHubHost.FromUrl(url), new HubConnectOptions(name), Token);
        return client;
    }


    async Task<(LaneState State, IUniversalHubClient<ILaneHub> Client)> Start(Action<UniversalHubBuilder>? hub = null, bool serverSentEvents = false)
    {
        var (_, state, url) = await this.Host(hub);
        return (state, await this.Connect(url, serverSentEvents));
    }


    static async Task WaitFor(Func<bool> condition)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "Timed out waiting");
            await Task.Delay(10, Token);
        }
    }


    static HubLanes HostLanes(ServiceProvider host) => ((HubRuntime)host.GetRequiredService<IHubContext<LaneHub>>().TransportEndpoint).Peers.Single().Lanes!;


    // ---- files ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFileIsAnArgument(bool serverSentEvents)
    {
        var (_, client) = await this.Start(serverSentEvents: serverSentEvents);
        var content = Content(3_000_000);
        await using var file = HubFile.FromPath(this.Write("photo.jpg", content), "image/jpeg");
        var progress = new List<HubTransferProgress>();
        file.Progress += (_, x) => progress.Add(x);

        var stored = await client.Hub.Upload(file, "a");
        Assert.Equal(Expected("a", "photo.jpg", content, "image/jpeg"), stored);
        await file.Completion.WaitAsync(Token);
        Assert.Equal(content.Length, progress[^1].BytesTransferred);
        Assert.Equal(content.Length, file.Length);
    }


    [Fact]
    public async Task AFileFromAStreamCarriesItsProperties()
    {
        var (_, client) = await this.Start();
        var content = Content(100_000);
        await using var file = HubFile.FromStream(new MemoryStream(content), "x.bin");
        var titled = HubFile.FromStream(new OneWay(content), "x.bin", contentType: "t");
        Assert.Null(titled.Length);
        Assert.Equal(Expected("b", "x.bin", content), await client.Hub.Upload(file, "b"));
        Assert.Equal(Expected("c", "x.bin", content, "t"), await client.Hub.Upload(titled, "c"));

        var withProperties = HubFile.FromPath(this.Write("y", content));
        var copy = new Dictionary<string, string> { ["album"] = "holiday" };
        var named = HubFileWith(withProperties, copy);
        Assert.Equal(Expected("d", "y", content, null, "holiday"), await client.Hub.Upload(named, "d"));
    }

    HubFile HubFileWith(HubFile file, IReadOnlyDictionary<string, string> properties)
        => HubFile.FromPath(Path.Combine(this.folder, file.Name), properties: properties);


    [Fact]
    public async Task AnEmptyFileAndNoFile()
    {
        var (_, client) = await this.Start();
        Assert.Equal(Expected("e", "none", []), await client.Hub.Upload(HubFile.FromPath(this.Write("none", [])), "e"));
        Assert.Null(await client.Hub.UploadMaybe(null));
        Assert.Equal("none", await client.Hub.UploadMaybe(HubFile.FromPath(Path.Combine(this.folder, "none"))));
    }


    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFileIsAResult(bool serverSentEvents)
    {
        var (_, client) = await this.Start(serverSentEvents: serverSentEvents);
        await using var file = await client.Hub.Download(2_000_000);
        Assert.Equal("made.bin", file.Name);
        Assert.Equal(2_000_000, file.Length);

        var path = Path.Combine(this.folder, "sub", "saved.bin");
        await file.SaveTo(path, Token);
        Assert.Equal(Content(2_000_000), await File.ReadAllBytesAsync(path, Token));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!));
        await file.Completion.WaitAsync(Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => file.SaveTo(path, Token));
    }


    [Fact]
    public async Task AMethodCanPassOnTheFileItIsGiven()
    {
        var (_, client) = await this.Start();
        var content = Content(1_500_000);
        await using var back = await client.Hub.Echo(HubFile.FromStream(new MemoryStream(content), "echo"));
        using var copy = new MemoryStream();
        await using (var reading = back.OpenRead())
            await reading.CopyToAsync(copy, Token);
        Assert.Equal(content, copy.ToArray());
    }


    [Fact]
    public async Task ARefusedFileStopsBeingSent()
    {
        var (_, client) = await this.Start();
        var file = HubFile.FromPath(this.Write("big", Content(5_000_000)));
        var ex = await Assert.ThrowsAsync<HubRemoteException>(() => client.Hub.Refuse(file));
        Assert.Equal("Too big", ex.Message);
        await Assert.ThrowsAnyAsync<HubException>(() => file.Completion.WaitAsync(Token));

        // the same file again needs a new one
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.Hub.Refuse(file));

        // and other exceptions stay on the host
        ex = await Assert.ThrowsAsync<HubRemoteException>(() => client.Hub.Fail(HubFile.FromPath(Path.Combine(this.folder, "big"))));
        Assert.DoesNotContain("secret", ex.Message);
    }


    [Fact]
    public async Task AFileReadInPartStops()
    {
        var (state, client) = await this.Start();
        var content = Content(5_000_000);
        var file = HubFile.FromStream(new MemoryStream(content), "part");
        Assert.Equal(Convert.ToHexString(content.AsSpan(0, 100)), await client.Hub.ReadSome(file, 100));
        await Assert.ThrowsAnyAsync<HubException>(() => file.Completion.WaitAsync(Token));
    }


    [Fact]
    public async Task TheHubLimitsFileSizes()
    {
        var (state, client) = await this.Start(h => h.Files(1000));
        await Assert.ThrowsAsync<HubRemoteException>(() => client.Hub.Upload(HubFile.FromStream(new MemoryStream(Content(1001)), "big"), "f"));
        // one that doesn't say how big it is
        await Assert.ThrowsAsync<HubRemoteException>(() => client.Hub.Upload(HubFile.FromStream(new OneWay(Content(5000)), "big"), "f"));
        Assert.Equal(1, state.Runs);
        Assert.StartsWith("f/ok:1000", await client.Hub.Upload(HubFile.FromStream(new MemoryStream(Content(1000)), "ok"), "f"));
    }


    [Fact]
    public async Task AFileLargerThanItSaidIsRefused()
    {
        var (_, client) = await this.Start();
        await Assert.ThrowsAnyAsync<HubException>(() => client.Hub.Upload(HubFile.FromStream(new OneWay(Content(5000)), "liar", 3000), "f"));
        await Assert.ThrowsAnyAsync<HubException>(() => client.Hub.Upload(HubFile.FromStream(new OneWay(Content(2000)), "liar", 3000), "f"));
    }


    [Fact]
    public async Task ACancelledUploadLeavesNothingBehind()
    {
        var (host, state, url) = await this.Host();
        var client = await this.Connect(url);
        state.Waits = true;
        using var cts = new CancellationTokenSource();
        var file = HubFile.FromPath(this.Write("big", Content(5_000_000)));
        var upload = client.Hub.Upload(file, "x");
        await state.Events.Reader.ReadAsync(Token);
        await file.DisposeAsync();
        state.Continue.SetResult();
        await Assert.ThrowsAnyAsync<HubException>(() => upload.WaitAsync(Token));
        await WaitFor(() => HostLanes(host).Count == 0);
    }


    [Fact]
    public async Task ClientCallsTakeAndReturnFiles()
    {
        var (_, client) = await this.Start();
        client.Hub.GiveFile = name => Task.FromResult(HubFile.FromStream(new MemoryStream("from the client: "u8.ToArray().Concat(System.Text.Encoding.UTF8.GetBytes(name)).ToArray()), name));
        client.Hub.TakeFile = async file =>
        {
            var saved = Path.Combine(this.folder, "taken");
            await file.SaveTo(saved);
            return (int)new FileInfo(saved).Length;
        };
        Assert.Equal("from the client: notes", await client.Hub.AskForFile());
        Assert.Equal(700_000, await client.Hub.SendMeFile(700_000));
    }


    [Fact]
    public async Task AnUploadLongerThanTheRequestTimeoutIsFine()
    {
        var (_, _, url) = await this.Host();
        var client = await this.Connect(url, timeout: TimeSpan.FromMilliseconds(300));
        var content = Content(200_000);
        var file = HubFile.FromStream(new OneWay(content, TimeSpan.FromMilliseconds(100)), "slow");
        Assert.Equal(Expected("s", "slow", content), await client.Hub.Upload(file, "s"));
    }


    // ---- drops ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUploadCarriesOnAfterADrop(bool serverSentEvents)
    {
        var (host, state, url) = await this.Host();
        var relay = new DroppingRelay(url);
        this.relays.Add(relay);
        var client = await this.Connect(relay.Url, serverSentEvents);
        state.Waits = true;

        var content = Content(6_000_000);
        var file = HubFile.FromPath(this.Write("big", content));
        var upload = client.Hub.Upload(file, "x");
        await state.Events.Reader.ReadAsync(Token);
        var reconnected = new TaskCompletionSource();
        client.StatusChanged += (_, x) => _ = x.Status == HubClientStatus.Reconnecting && reconnected.TrySetResult();
        relay.Drop();
        await reconnected.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        state.Continue.SetResult();

        Assert.Equal(Expected("x", "big", content), await upload.WaitAsync(TimeSpan.FromSeconds(30), Token));
        Assert.Equal(1, state.Runs);
        await file.Completion.WaitAsync(Token);
        await WaitFor(() => HostLanes(host).Count == 0);
    }


    [Fact]
    public async Task ADownloadCarriesOnAfterADrop()
    {
        var (_, _, url) = await this.Host();
        var relay = new DroppingRelay(url);
        this.relays.Add(relay);
        var client = await this.Connect(relay.Url);
        var file = await client.Hub.Download(6_000_000);
        var content = Content(6_000_000);
        using var copy = new MemoryStream();
        await using var reading = file.OpenRead();
        var buffer = new byte[50_000];
        var drops = 0;
        int read;
        while ((read = await reading.ReadAsync(buffer, Token)) > 0)
        {
            copy.Write(buffer, 0, read);
            if (copy.Length > (drops + 1) * 1_500_000 && drops < 3)
            {
                drops++;
                await WaitFor(() => client.Status == HubClientStatus.Connected);
                relay.Drop();
            }
        }
        Assert.Equal(3, drops);
        Assert.Equal(content, copy.ToArray());
    }


    // found by the scenarios on a busy machine: the answer could be ahead of the file's own last report
    [Fact]
    public async Task AnAnsweredCallsFileIsDone()
    {
        var (_, client) = await this.Start();
        for (var i = 0; i < 50; i++)
        {
            double? last = null;
            var file = HubFile.FromStream(new MemoryStream(Content(100_000)), "x");
            file.Progress += (_, x) => last = x.Fraction;
            await client.Hub.Upload(file, "f");
            Assert.Equal(1.0, last);
            Assert.True(file.Completion.IsCompletedSuccessfully);
        }
    }


    // the host answers after a few bytes, while the source has nothing more to give yet
    [Fact]
    public async Task ASourceWithNothingYetDoesntHoldTheAnswer()
    {
        var (_, client) = await this.Start();
        var pipe = new System.IO.Pipelines.Pipe();
        await pipe.Writer.WriteAsync(new byte[1000], Token);
        var file = HubFile.FromStream(pipe.Reader.AsStream(), "endless");
        var timer = Stopwatch.StartNew();
        Assert.Equal(new string('0', 200), await client.Hub.ReadSome(file, 100));
        Assert.True(timer.Elapsed < TimeSpan.FromMilliseconds(800), $"took {timer.Elapsed}");
        await Assert.ThrowsAsync<HubException>(() => file.Completion.WaitAsync(TimeSpan.FromSeconds(5), Token));
    }


    // the resume is the hub core's, so Bluetooth gets it over its L2CAP link and over GATT frames alike
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABluetoothUploadCarriesOnAfterADrop(bool l2capLink)
    {
        const string service = "8f1c0001-6a3b-4c2d-9e10-0b5d2a7c4e21";
        const string characteristic = "8f1c0002-6a3b-4c2d-9e10-0b5d2a7c4e21";
        var hosting = new FakeHostingManager();
        var host = new ServiceCollection()
            .AddLogging(x => x.AddProvider(this.log).SetMinimumLevel(LogLevel.Debug))
            .AddSingleton<LaneState>()
            .AddSingleton<Shiny.BluetoothLE.Hosting.IBleHostingManager>(hosting)
            .AddUniversalServer(s => s
                .BluetoothLE(o => o.L2CapLink = l2capLink)
                .AddHub<LaneHub>("lanes", h => h.UseBluetoothLE(service, characteristic)))
            .BuildServiceProvider();
        this.containers.Add(host);
        await host.GetRequiredService<IUniversalHubHost>().Start(Token);
        var state = host.GetRequiredService<LaneState>();

        var services = new ServiceCollection()
            .AddLogging(x => x.AddProvider(this.log).SetMinimumLevel(LogLevel.Debug))
            .AddSingleton<Shiny.BluetoothLE.IBleManager>(new FakeBleManager())
            .AddUniversalHubClient<ILaneHub>("lanes", o => o.UseBluetoothLE(service, characteristic))
            .BuildServiceProvider();
        this.containers.Add(services);
        var device = new FakeBlePeripheral(hosting, "lanes-host", "LanesHost");
        var client = services.GetRequiredService<IUniversalHubClient<ILaneHub>>();
        await client.Connect(new HubHostInfo("LanesHost", "LanesHost", null).With(typeof(BleClientTransport), new BleHubEndpoint(device, "LanesHost", -50), []), new HubConnectOptions("Tester"), Token);

        state.Waits = true;
        var content = Content(1_200_000);
        var upload = client.Hub.Upload(HubFile.FromPath(this.Write("big", content)), "x");
        await state.Events.Reader.ReadAsync(Token);
        device.Drop();
        state.Continue.SetResult();

        Assert.Equal(Expected("x", "big", content), await upload.WaitAsync(TimeSpan.FromSeconds(20), Token));
        Assert.Equal(1, state.Runs);
    }


    [Fact]
    public async Task ACallWhoseAnswerWasLostGetsIt()
    {
        var (_, state, url) = await this.Host();
        var relay = new DroppingRelay(url);
        this.relays.Add(relay);
        var client = await this.Connect(relay.Url);
        state.Waits = true;
        var content = Content(1_000_000);
        var upload = client.Hub.Upload(HubFile.FromPath(this.Write("big", content)), "x");
        await state.Events.Reader.ReadAsync(Token);
        // everything has arrived: the method finishes while the client is away
        relay.Drop();
        state.Continue.SetResult();
        Assert.Equal(Expected("x", "big", content), await upload.WaitAsync(TimeSpan.FromSeconds(30), Token));
        Assert.Equal(1, state.Runs);
    }


    // no drop at all: the end of a file that changed meanwhile isn't sent as if it were the same one
    [Fact]
    public async Task AFileChangedWhileItIsSentFails()
    {
        var (state, client) = await this.Start();
        state.Waits = true;
        var path = this.Write("touched", Content(6_000_000));
        var upload = client.Hub.Upload(HubFile.FromPath(path), "x");
        await state.Events.Reader.ReadAsync(Token);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
        state.Continue.SetResult();
        var error = await Assert.ThrowsAnyAsync<HubException>(() => upload.WaitAsync(TimeSpan.FromSeconds(30), Token));
        Assert.Contains("changed", error.Message);
    }


    [Fact]
    public async Task AFileChangedDuringTheDropIsNotJoined()
    {
        var (_, state, url) = await this.Host();
        var relay = new DroppingRelay(url);
        this.relays.Add(relay);
        var client = await this.Connect(relay.Url);
        state.Waits = true;
        var path = this.Write("big", Content(6_000_000));
        var upload = client.Hub.Upload(HubFile.FromPath(path), "x");
        await state.Events.Reader.ReadAsync(Token);
        relay.Drop();
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
        state.Continue.SetResult();
        await Assert.ThrowsAnyAsync<HubException>(() => upload.WaitAsync(TimeSpan.FromSeconds(30), Token));
    }


    // ---- streams ----

    static async IAsyncEnumerable<int> Numbers(int count, Action? ended = null, TimeSpan? delay = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        try
        {
            for (var i = 1; i <= count; i++)
            {
                if (delay is { } d)
                    await Task.Delay(d, cancellationToken);
                yield return i;
            }
        }
        finally
        {
            ended?.Invoke();
        }
    }


    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStreamIsAnArgument(bool serverSentEvents)
    {
        var (_, client) = await this.Start(serverSentEvents: serverSentEvents);
        Assert.Equal(50_005_000, await client.Hub.Sum(Numbers(10_000)));
        Assert.Equal(6, await client.Hub.Sum(Numbers(3, delay: TimeSpan.FromMilliseconds(20))));
        Assert.Equal(0, await client.Hub.Sum(Numbers(0)));
    }


    [Fact]
    public async Task BothWaysAtOnce()
    {
        var (_, client) = await this.Start();
        var source = Channel.CreateUnbounded<int>();
        source.Writer.TryWrite(1);
        var got = new List<int>();
        await foreach (var number in client.Hub.Double(source.Reader.ReadAllAsync(Token)))
        {
            got.Add(number);
            if (got.Count < 5)
                source.Writer.TryWrite(got.Count + 1);
            else
                source.Writer.Complete();
        }
        Assert.Equal([2, 4, 6, 8, 10], got);
    }


    [Fact]
    public async Task AMethodThatReturnsEarlyStopsTheSource()
    {
        var (_, client) = await this.Start();
        var ended = false;
        Assert.Equal(1, await client.Hub.TakeFirst(Numbers(Int32.MaxValue, () => ended = true)));
        await WaitFor(() => ended);
    }


    [Fact]
    public async Task ALeavingReaderOfBothStopsTheSource()
    {
        var (_, client) = await this.Start();
        var ended = false;
        await foreach (var _ in client.Hub.Double(Numbers(Int32.MaxValue, () => ended = true)))
            break;
        await WaitFor(() => ended);
    }


    [Fact]
    public async Task AFailingSourceFailsTheMethod()
    {
        var (_, client) = await this.Start();
        static async IAsyncEnumerable<int> Bad()
        {
            yield return 1;
            await Task.Yield();
            throw new HubException("out of numbers");
        }
        var ex = await Assert.ThrowsAsync<HubRemoteException>(() => client.Hub.Sum(Bad()));
        Assert.Contains("out of numbers", ex.Message);
    }


    [Fact]
    public async Task AStreamEndsWithItsLink()
    {
        var (host, _, url) = await this.Host();
        var relay = new DroppingRelay(url);
        this.relays.Add(relay);
        var client = await this.Connect(relay.Url);
        var started = new TaskCompletionSource();
        var ended = false;
        async IAsyncEnumerable<int> Slow([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            try
            {
                yield return 1;
                started.TrySetResult();
                await Task.Delay(-1, cancellationToken);
            }
            finally
            {
                ended = true;
            }
        }
        var resumed = false;
        var seenReconnecting = false;
        client.StatusChanged += (_, e) =>
        {
            seenReconnecting |= e.Status == HubClientStatus.Reconnecting;
            resumed |= seenReconnecting && e.Status == HubClientStatus.Connected;
        };
        var sum = client.Hub.Sum(Slow());
        await started.Task.WaitAsync(Token);
        relay.Drop();
        await Assert.ThrowsAnyAsync<HubException>(() => sum.WaitAsync(Token));
        // back after the drop - not still Connected because the client hasn't noticed it yet
        await WaitFor(() => ended && resumed);
        await WaitFor(() => HostLanes(host).Count == 0);
        Assert.Equal(6, await client.Hub.Sum(Numbers(3)));
    }


    // ---- media ----

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task MediaGoesBothWays(bool reliable, bool serverSentEvents)
    {
        var (state, client) = await this.Start(serverSentEvents: serverSentEvents);
        var media = await client.Hub.OpenEcho(reliable);
        Assert.True(media.IsOpen);
        Assert.Equal(reliable ? HubMediaMode.Reliable : HubMediaMode.Live, media.Mode);
        Assert.Equal(2000, media.MaxPacketSize);
        await Assert.ThrowsAsync<ArgumentException>(async () => await media.Send(new byte[2001]));

        await using var packets = media.Receive(Token).GetAsyncEnumerator();
        for (var i = 0; i < 50; i++)
        {
            await media.Send(BitConverter.GetBytes(i));
            Assert.True(await packets.MoveNextAsync());
            Assert.Equal(i, BitConverter.ToInt32(packets.Current.Data.Span));
            Assert.Null(packets.Current.From);
        }

        await media.DisposeAsync();
        Assert.False(await packets.MoveNextAsync());
        Assert.Equal("media closed", await state.Events.Reader.ReadAsync(Token));
        await Assert.ThrowsAsync<HubDisconnectedException>(async () => await media.Send(new byte[1]));
    }


    [Fact]
    public async Task ReliableMediaLosesNothing()
    {
        var (_, client) = await this.Start();
        var media = new HubMedia(HubMediaMode.Reliable);
        var sending = client.Hub.Send(media, 5000);
        var got = new List<int>();
        await foreach (var packet in media.Receive(Token))
            got.Add(BitConverter.ToInt32(packet.Data.Span));
        await sending;
        Assert.Equal(Enumerable.Range(0, 5000), got);
        await media.Completion.WaitAsync(Token);
    }


    [Fact]
    public async Task LiveMediaDropsTheOldestBeforeItOpens()
    {
        var media = new HubMedia();
        var dropped = 0;
        media.Dropped += (_, _) => dropped++;
        for (var i = 0; i < 100; i++)
            await media.Send(BitConverter.GetBytes(i), Token);
        Assert.Equal(36, dropped);
        Assert.False(media.IsOpen);
    }


    [Fact]
    public async Task ARoomSendsEachMemberTheOthers()
    {
        var (host, _, url) = await this.Host();
        var rooms = host.GetRequiredService<IHubMediaRooms>();
        var names = new[] { "ann", "bob", "cat" };
        var members = new List<HubMedia>();
        foreach (var name in names)
            members.Add(await (await this.Connect(url, name: name)).Hub.JoinRoom("call"));
        await WaitFor(() => rooms.Get("call").Members.Count == 3);

        for (var i = 0; i < 3; i++)
            await members[i].Send(new[] { (byte)i });

        for (var i = 0; i < 3; i++)
        {
            var got = new Dictionary<string, byte>();
            await foreach (var packet in members[i].Receive(Token))
            {
                got[packet.From!] = packet.Data.Span[0];
                if (got.Count == 2)
                    break;
            }
            Assert.Equal(Enumerable.Range(0, 3).Where(x => x != i).ToDictionary(x => names[x], x => (byte)x), got);
        }

        await members[0].DisposeAsync();
        await WaitFor(() => rooms.Get("call").Members.Count == 2);
        await members[1].DisposeAsync();
        await members[2].DisposeAsync();
        await WaitFor(() => ((HubMediaRooms)rooms).Count == 0);
    }


    [Fact]
    public async Task TheHubLimitsHowMuchMediaIsOpen()
    {
        var (_, client) = await this.Start(h => h.Media(1000, 2));
        var first = await client.Hub.OpenEcho(false);
        Assert.Equal(1000, first.MaxPacketSize);
        await client.Hub.OpenEcho(false);
        await Assert.ThrowsAsync<HubRemoteException>(() => client.Hub.OpenEcho(false));
        await first.DisposeAsync();
        var opened = false;
        await WaitForAsync(async () =>
        {
            try
            {
                await client.Hub.OpenEcho(false);
                opened = true;
            }
            catch (HubRemoteException)
            {
            }
            return opened;
        });
    }


    static async Task WaitForAsync(Func<Task<bool>> condition)
    {
        var sw = Stopwatch.StartNew();
        while (!await condition())
        {
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "Timed out waiting");
            await Task.Delay(10, Token);
        }
    }


    [Fact]
    public async Task MediaClosesWithItsLink()
    {
        var (_, _, url) = await this.Host();
        var relay = new DroppingRelay(url);
        this.relays.Add(relay);
        var client = await this.Connect(relay.Url);
        var media = await client.Hub.OpenEcho(false);
        relay.Drop();
        await media.Completion.WaitAsync(Token);
        Assert.False(media.IsOpen);
        await foreach (var _ in media.Receive(Token))
            Assert.Fail("Nothing more should arrive");
    }


    /// <summary>
    /// A stream that can't go back, eg. a camera or a pipe
    /// </summary>
    sealed class OneWay(byte[] content, TimeSpan delay = default) : MemoryStream(content)
    {
        public override bool CanSeek => false;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, cancellationToken);
            return await base.ReadAsync(buffer[..Math.Min(buffer.Length, 20_000)], cancellationToken);
        }
    }
}
