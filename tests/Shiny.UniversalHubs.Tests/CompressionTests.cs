using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Shiny.UniversalHubs.Protocol;

namespace Shiny.UniversalHubs.Tests;

[UniversalHubContract]
public interface IBigHub
{
    Task<string> Echo(string text);
    Task Shout(string text);
    IAsyncEnumerable<string> Repeat(string text, int times);
    Task<int> AskBack(string text);
    [HubDelivery(HubDelivery.Latest)] void Note(string text);

    event Action<string> Shouted;
    Func<string, Task<string>> Question { get; set; }
}


public class BigHub : UniversalHub<IBigHub>
{
    public Task<string> Echo(string text) => Task.FromResult(text);
    public Task Shout(string text) => this.Clients.All.Shouted(text);
    public async Task<int> AskBack(string text) => (await this.Clients.Caller.Question(text)).Length;
    public void Note(string text) => _ = this.Clients.All.Shouted(text);

    public async IAsyncEnumerable<string> Repeat(string text, int times)
    {
        for (var i = 0; i < times; i++)
        {
            await Task.Yield();
            yield return text;
        }
    }
}


public class CompressionTests : IAsyncLifetime
{
    static readonly string Wordy = String.Concat(Enumerable.Range(0, 2000).Select(x => $"player {x % 7} moved; "));
    static CancellationToken Token => TestContext.Current.CancellationToken;

    readonly List<ServiceProvider> containers = new();
    readonly ConcurrentDictionary<string, long> bytes = new();
    readonly MeterListener meter = new();


    public ValueTask InitializeAsync()
    {
        this.meter.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Name == "shiny.hubs.io")
                listener.EnableMeasurementEvents(instrument);
        };
        this.meter.SetMeasurementEventCallback<long>((_, size, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "hub" && tag.Value is string hub)
                    this.bytes.AddOrUpdate(hub, size, (_, x) => x + size);
            }
        });
        this.meter.Start();
        return ValueTask.CompletedTask;
    }


    public async ValueTask DisposeAsync()
    {
        this.meter.Dispose();
        foreach (var container in Enumerable.Reverse(this.containers))
            await container.DisposeAsync();
    }


    async Task<IUniversalHubClient<IBigHub>> Http(string name, bool sse, Action<UniversalHubBuilder> configure)
    {
        var host = new ServiceCollection()
            .AddLogging()
            .AddUniversalServer(s =>
            {
                s.Http(o => o.Advertise = false);
                s.HttpServer(x =>
                {
                    x.Options.Address = IPAddress.Loopback;
                    x.Options.Port = 0;
                });
                s.AddHub<BigHub>(name, h =>
                {
                    h.AllowAnyone();
                    if (sse)
                        h.UseHttp(serverSentEvents: true);
                    else
                        h.UseHttp();
                    configure(h);
                });
            })
            .BuildServiceProvider();
        this.containers.Add(host);
        await host.GetRequiredService<IUniversalHubHost>().Start(Token);
        var url = new Uri(host.GetRequiredService<HttpHostTransport>().ListenUrls[0]);

        var services = new ServiceCollection()
            .AddLogging()
            .AddUniversalHubClient<IBigHub>(name, o => _ = sse ? o.UseHttpSse() : o.UseHttp())
            .BuildServiceProvider();
        this.containers.Add(services);
        var client = services.GetRequiredService<IUniversalHubClient<IBigHub>>();
        await client.Connect(HttpHubHost.FromUrl(url), new HubConnectOptions("Tester"), Token);
        return client;
    }


    static async Task Exercise(IUniversalHubClient<IBigHub> client)
    {
        Assert.Equal(Wordy, await client.Hub.Echo(Wordy));
        Assert.Equal("short", await client.Hub.Echo("short"));

        var shouted = new BlockingCollection<string>();
        client.Hub.Shouted += shouted.Add;
        await client.Hub.Shout(Wordy);
        Assert.Equal(Wordy, await Task.Run(() => shouted.Take(Token)));
        client.Hub.Note(Wordy);
        Assert.Equal(Wordy, await Task.Run(() => shouted.Take(Token)));

        client.Hub.Question = x => Task.FromResult(x + x);
        Assert.Equal(Wordy.Length * 2, await client.Hub.AskBack(Wordy));

        var items = 0;
        await foreach (var item in client.Hub.Repeat(Wordy, 3))
        {
            Assert.Equal(Wordy, item);
            items++;
        }
        Assert.Equal(3, items);
    }


    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EverythingOverTheSizeIsSmallerOnTheWire(bool sse)
    {
        // the metric's hub is the class, so one after the other
        await Exercise(await this.Http("plain", sse, _ => { }));
        var plain = this.bytes[nameof(BigHub)];
        await Exercise(await this.Http("packed", sse, h => _ = sse ? h.Compress<HttpSseHostTransport>() : h.Compress<HttpHostTransport>()));
        var packed = this.bytes[nameof(BigHub)] - plain;

        Assert.True(plain > Wordy.Length * 10, $"{plain} bytes");
        Assert.True(packed < plain / 5, $"{packed} bytes, {plain} without");
    }


    [Fact]
    public void CompressingOverATransportTheHubDoesntUseThrows()
    {
        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddUniversalServer(s => s
            .AddHub<BigHub>("big", h => h.UseHttp().Compress<HttpSseHostTransport>())));
        Assert.Contains("compresses over HttpSseHostTransport", error.Message);
    }


    // ---- the codec ----

    static byte[] Text(int length) => Enumerable.Range(0, length).Select(x => (byte)('a' + x % 5)).ToArray();

    [Fact]
    public void RoundTrips()
    {
        var packed = HubCompression.Pack(Text(5000), 1024);
        Assert.NotNull(packed);
        Assert.True(packed.Length < 500);
        Assert.Equal(Text(5000), HubCompression.Unpack(packed, 5000));
    }


    [Fact]
    public void SmallOrUnhelpfulStaysAsItIs()
    {
        Assert.Null(HubCompression.Pack(Text(1023), 1024));
        Assert.Null(HubCompression.Pack(Text(5000), null));
        var random = new byte[5000];
        new Random(1).NextBytes(random);
        Assert.Null(HubCompression.Pack(random, 1024));
    }


    [Fact]
    public void APushToManyIsCompressedOnce()
    {
        var push = Text(5000);
        Assert.Same(HubCompression.Pack(push, 1024, true), HubCompression.Pack(push, 1024, true));
    }


    [Fact]
    public void ABombIsRefusedByItsUnpackedSize()
    {
        var bomb = HubCompression.Pack(new byte[10_000_000], 1024)!;
        Assert.True(bomb.Length < 100_000);
        Assert.Contains("limit", Assert.Throws<HubProtocolException>(() => HubCompression.Unpack(bomb, 256 * 1024)).Message);

        // says it is small, and isn't
        var size = 0;
        VarInt.TryRead(bomb, ref size, out _);
        var liar = new byte[VarInt.Size(5000) + bomb.Length - size];
        bomb.AsSpan(size).CopyTo(liar.AsSpan(VarInt.Write(liar, 5000)));
        Assert.Contains("longer", Assert.Throws<HubProtocolException>(() => HubCompression.Unpack(liar, 256 * 1024)).Message);

        // says it is big, and can't be: refused before the memory is taken
        var empty = new byte[6];
        VarInt.Write(empty, 200_000);
        Assert.Contains("shorter", Assert.Throws<HubProtocolException>(() => HubCompression.Unpack(empty, 256 * 1024)).Message);
    }


    [Fact]
    public void DamagedDataIsAProtocolError()
    {
        var good = HubCompression.Pack(Text(5000), 1024)!;
        var random = new Random(7);
        for (var i = 0; i < 2000; i++)
        {
            var bad = good.ToArray()[..random.Next(1, good.Length + 1)];
            bad[random.Next(bad.Length)] ^= (byte)random.Next(1, 256);
            try
            {
                Assert.True(HubCompression.Unpack(bad, 100_000).Length <= 100_000);
            }
            catch (HubProtocolException)
            {
            }
        }
    }


    [Fact]
    public void OnlyWhatWasAgreedMayBeCompressed()
    {
        var push = PeerProtocol.Encode(PeerProtocol.Pack(new PeerSend(PeerMessageKind.Push, 0, "x", Text(5000)), 1024));
        Assert.Equal(Text(5000), PeerProtocol.Decode(push, null, 10_000).Payload.ToArray());
        Assert.Throws<HubProtocolException>(() => PeerProtocol.Decode(push));

        // lanes and control messages never are
        Assert.False(PeerProtocol.Pack(new PeerSend(PeerMessageKind.LaneData, 1, null, Text(5000)), 1024).Packed);
        push[1] = (byte)PeerMessageKind.Handshake | 0x80;
        Assert.Throws<HubProtocolException>(() => PeerProtocol.Decode(push, null, 10_000));

        var frame = FrameCodec.Pack(FrameKind.Push, Text(300), 100);
        var frames = FrameCodec.Encode(frame.Kind, 1, "x", frame.Payload.Span, 512);
        Assert.Equal(Text(300), new MessageReassembler(1000, TimeSpan.FromSeconds(5)) { TakesCompressed = true }.Add(frames[0])!.Payload.ToArray());
        Assert.Throws<HubProtocolException>(() => new MessageReassembler(1000, TimeSpan.FromSeconds(5)).Add(frames[0]));
    }
}
