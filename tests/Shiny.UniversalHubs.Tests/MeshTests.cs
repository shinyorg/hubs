using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Shiny.UniversalHubs;

namespace Shiny.UniversalHubs.Tests;

public record MeshChat(string Text);
public record MeshEcho(string Text);
public record MeshEchoReply(string Text, string From);

[JsonSerializable(typeof(MeshChat))]
[JsonSerializable(typeof(MeshEcho))]
[JsonSerializable(typeof(MeshEchoReply))]
public partial class MeshTestJson : JsonSerializerContext;


/// <summary>
/// One node's app side: what reached it
/// </summary>
public sealed class MeshInbox : IMeshHandler<MeshChat>, IMeshRequestHandler<MeshEcho, MeshEchoReply>, IMeshFileHandler
{
    public ConcurrentQueue<MeshMessage<MeshChat>> Messages { get; } = new();
    public ConcurrentQueue<MeshReceivedFile> Files { get; } = new();
    public bool TakeFiles { get; set; } = true;

    public List<string> Texts => this.Messages.Select(x => x.Body.Text).ToList();

    public Task OnMessage(MeshMessage<MeshChat> message, CancellationToken cancellationToken)
    {
        this.Messages.Enqueue(message);
        return Task.CompletedTask;
    }

    public Task<MeshEchoReply> OnRequest(MeshMessage<MeshEcho> request, CancellationToken cancellationToken)
    {
        if (request.Body.Text == "boom")
            throw new InvalidOperationException("boom");
        return Task.FromResult(new MeshEchoReply(request.Body.Text.ToUpperInvariant(), request.From));
    }

    public ValueTask<bool> Accept(MeshFileOffer offer, CancellationToken cancellationToken) => ValueTask.FromResult(this.TakeFiles);

    public Task Received(MeshReceivedFile file, CancellationToken cancellationToken)
    {
        this.Files.Enqueue(file);
        return Task.CompletedTask;
    }
}


/// <summary>
/// The mesh over the real Multipeer host and client transports, on an in-memory radio where each test decides who is in
/// range of whom
/// </summary>
public class MeshTests : IAsyncLifetime
{
    const string ServiceType = "meshtest-mc";
    const string MeshName = "fieldnet";

    readonly FakeMeshAir air = new();
    readonly List<Node> nodes = new();
    readonly string root = Path.Combine(Path.GetTempPath(), "universalhubs-mesh-tests", Guid.NewGuid().ToString("N"));


    sealed class Node(string name, ServiceProvider services)
    {
        public string Name => name;
        public ServiceProvider Services => services;
        public IMesh Mesh => services.GetRequiredService<IMesh>();
        public MeshInbox Inbox => services.GetRequiredService<MeshInbox>();
        public string Id => this.Mesh.NodeId;
        public bool IsLinkedTo(Node other) => this.Mesh.Neighbors.Any(x => x.NodeId == other.Id);
        public int HubConnections => services.GetRequiredService<IHubContext<MeshLinkHub>>().ConnectedClients.Count;
    }


    public ValueTask InitializeAsync() => ValueTask.CompletedTask;


    public async ValueTask DisposeAsync()
    {
        foreach (var node in this.nodes)
        {
            await node.Mesh.Stop();
            await node.Services.DisposeAsync();
        }
        if (Directory.Exists(this.root))
            Directory.Delete(this.root, true);
    }


    Node Create(string name, Action<MeshBuilder>? also = null, Action<MeshOptions>? options = null, bool files = true, bool media = true, MeshIdentity? identity = null, string? hostId = null)
    {
        identity ??= MeshIdentity.Create();
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(this.air.Device(name))
            .AddUniversalServer(server => server
                .Configure(o => o.HostId = hostId ?? o.HostId)
                .Multipeer(ServiceType, o => o.DisplayName = name)
                .Mesh(MeshName, identity, mesh =>
                {
                    mesh.Hub(h => h.UseMultipeer())
                        .Links(o => o.UseMultipeer(ServiceType, mc => mc.DisplayName = name))
                        .Configure(o =>
                        {
                            o.RetryInterval = TimeSpan.FromMilliseconds(200);
                            o.OrderingWindow = TimeSpan.FromMilliseconds(300);
                            o.DeliveryTimeout = TimeSpan.FromSeconds(8);
                            o.TickInterval = TimeSpan.FromMilliseconds(50);
                            o.FileChunkSize = 4 * 1024;
                            options?.Invoke(o);
                        })
                        .Topic<MeshChat, MeshInbox>("chat", MeshTestJson.Default.MeshChat)
                        .Request<MeshEcho, MeshEchoReply, MeshInbox>("echo", MeshTestJson.Default.MeshEcho, MeshTestJson.Default.MeshEchoReply);
                    if (files)
                        mesh.Files<MeshInbox>(Path.Combine(this.root, name));
                    if (media)
                        mesh.MediaChannels();
                    also?.Invoke(mesh);
                }))
            .BuildServiceProvider();

        var node = new Node(name, services);
        this.nodes.Add(node);
        return node;
    }


    async Task StartAll(params Node[] start)
    {
        foreach (var node in start)
            await node.Mesh.Start(TestContext.Current.CancellationToken);
    }


    void Line(params Node[] line)
    {
        for (var i = 1; i < line.Length; i++)
            this.air.InRange(line[i - 1].Name, line[i].Name);
    }


    static Task Linked(Node a, Node b) => WaitFor(() => a.IsLinkedTo(b) && b.IsLinkedTo(a));


    static async Task WaitFor(Func<bool> condition, int timeoutMs = 10000)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (waited.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException("Condition was not met in time");
            await Task.Delay(20);
        }
    }


    // ------------------------------------------------------------------ links

    [Fact]
    public async Task NeighboursLinkOncePerPair()
    {
        var a = this.Create("A");
        var b = this.Create("B");
        this.Line(a, b);
        await this.StartAll(a, b);

        await Linked(a, b);
        // both dialed: whichever link lost was closed on both ends
        await WaitFor(() => a.HubConnections + b.HubConnections == 1);
        await Task.Delay(500);
        Assert.Single(a.Mesh.Neighbors);
        Assert.Single(b.Mesh.Neighbors);
        Assert.Equal(1, a.HubConnections + b.HubConnections);
    }


    [Fact]
    public async Task AFullNodeMakesRoomForOneWithNoLinks()
    {
        var host = this.Create("H", options: o => o.MaxNeighbors = 2);
        var x = this.Create("X", options: o => o.MaxNeighbors = 2);
        var y = this.Create("Y", options: o => o.MaxNeighbors = 2);
        this.air.InRange("H", "X");
        this.air.InRange("H", "Y");
        this.air.InRange("X", "Y");
        await this.StartAll(host, x, y);
        await WaitFor(() => host.Mesh.Neighbors.Count == 2 && x.Mesh.Neighbors.Count == 2 && y.Mesh.Neighbors.Count == 2);
        await WaitFor(() => host.Mesh.Neighbors.All(n => n.Neighbors == 2));

        // N can only reach H, which is full
        var stranded = this.Create("N", options: o => o.MaxNeighbors = 2);
        this.air.InRange("N", "H");
        await this.StartAll(stranded);
        await Linked(stranded, host);
        Assert.Equal(2, host.Mesh.Neighbors.Count);

        // nobody is cut off: X reaches N however it is linked now
        await x.Mesh.Broadcast(new MeshChat("from X"), TestContext.Current.CancellationToken);
        await WaitFor(() => stranded.Inbox.Texts.Contains("from X"));
    }


    // ------------------------------------------------------------------ broadcasts

    [Fact]
    public async Task BroadcastsCrossHopsInOrder()
    {
        var a = this.Create("A");
        var b = this.Create("B");
        var c = this.Create("C");
        this.Line(a, b, c);
        await this.StartAll(a, b, c);
        await Linked(a, b);
        await Linked(b, c);

        for (var i = 0; i < 30; i++)
            await a.Mesh.Broadcast(new MeshChat($"m{i}"), TestContext.Current.CancellationToken);

        await WaitFor(() => c.Inbox.Messages.Count == 30 && b.Inbox.Messages.Count == 30);
        Assert.Equal(Enumerable.Range(0, 30).Select(i => $"m{i}"), c.Inbox.Texts);
        Assert.All(c.Inbox.Messages, m => Assert.Equal(2, m.Hops));
        Assert.All(c.Inbox.Messages, m => Assert.Equal(a.Id, m.From));
        Assert.All(b.Inbox.Messages, m => Assert.Equal(1, m.Hops));
        Assert.Equal(Enumerable.Range(1, 30).Select(i => (long)i), c.Inbox.Messages.Select(x => x.Sequence));

        // nobody gets its own, and nobody gets one twice
        await Task.Delay(300);
        Assert.Empty(a.Inbox.Messages);
        Assert.Equal(30, c.Inbox.Messages.Count);
    }


    [Fact]
    public async Task ABroadcastGoesNoFurtherThanItsTtl()
    {
        var a = this.Create("A", also: m => m.Topic<MeshEcho>("near", MeshTestJson.Default.MeshEcho, ttl: 1));
        var b = this.Create("B", also: m => m.Topic<MeshEcho>("near", MeshTestJson.Default.MeshEcho, ttl: 1));
        var c = this.Create("C", options: o => o.DefaultTtl = 1);
        this.Line(a, b, c);
        await this.StartAll(a, b, c);
        await Linked(a, b);
        await Linked(b, c);

        // A's own DefaultTtl is 8; C's 1 means C's own broadcasts stop at its neighbours
        await c.Mesh.Broadcast(new MeshChat("one hop"), TestContext.Current.CancellationToken);
        await a.Mesh.Broadcast(new MeshChat("far"), TestContext.Current.CancellationToken);
        await WaitFor(() => b.Inbox.Texts.Contains("one hop") && c.Inbox.Texts.Contains("far"));
        await Task.Delay(300);
        Assert.DoesNotContain("one hop", a.Inbox.Texts);
    }


    [Fact]
    public async Task ANodeCatchesUpAfterASplit()
    {
        var a = this.Create("A");
        var b = this.Create("B");
        var c = this.Create("C");
        this.Line(a, b, c);
        await this.StartAll(a, b, c);
        await Linked(a, b);
        await Linked(b, c);

        await a.Mesh.Broadcast(new MeshChat("before"), TestContext.Current.CancellationToken);
        await WaitFor(() => c.Inbox.Texts.Contains("before"));

        this.air.OutOfRange("B", "C");
        await WaitFor(() => !b.IsLinkedTo(c) && !c.IsLinkedTo(b));

        await a.Mesh.Broadcast(new MeshChat("during 1"), TestContext.Current.CancellationToken);
        await a.Mesh.Broadcast(new MeshChat("during 2"), TestContext.Current.CancellationToken);
        await c.Mesh.Broadcast(new MeshChat("from C alone"), TestContext.Current.CancellationToken);
        await WaitFor(() => b.Inbox.Texts.Contains("during 2"));
        Assert.Equal(["before"], c.Inbox.Texts);

        this.air.InRange("B", "C");
        await Linked(b, c);
        await WaitFor(() => c.Inbox.Messages.Count == 3 && a.Inbox.Texts.Contains("from C alone"));
        Assert.Equal(["before", "during 1", "during 2"], c.Inbox.Texts);
    }


    [Fact]
    public async Task AnUntrustedAuthorIsNeitherDeliveredNorRelayed()
    {
        var aIdentity = MeshIdentity.Create();
        var a = this.Create("A", identity: aIdentity);
        var b = this.Create("B", also: m => m.Trust((id, _, _) => ValueTask.FromResult(id != aIdentity.NodeId)));
        var c = this.Create("C");
        this.Line(a, b, c);
        await this.StartAll(a, b, c);
        await Linked(a, b);
        await Linked(b, c);

        await a.Mesh.Broadcast(new MeshChat("from A"), TestContext.Current.CancellationToken);
        await b.Mesh.Broadcast(new MeshChat("from B"), TestContext.Current.CancellationToken);
        await WaitFor(() => c.Inbox.Texts.Contains("from B"));
        await Task.Delay(300);
        Assert.Empty(b.Inbox.Messages);
        Assert.Equal(["from B"], c.Inbox.Texts);
    }


    // ------------------------------------------------------------------ direct messages and requests

    [Fact]
    public async Task DirectMessagesAndRequestsCrossHops()
    {
        var a = this.Create("A");
        var b = this.Create("B");
        var c = this.Create("C");
        this.Line(a, b, c);
        await this.StartAll(a, b, c);
        await Linked(a, b);
        await Linked(b, c);

        for (var i = 0; i < 5; i++)
            await a.Mesh.SendTo(c.Id, new MeshChat($"d{i}"), TestContext.Current.CancellationToken);
        Assert.Equal(["d0", "d1", "d2", "d3", "d4"], c.Inbox.Texts);
        Assert.All(c.Inbox.Messages, m => Assert.False(m.IsBroadcast));
        Assert.Empty(b.Inbox.Messages);

        var reply = await a.Mesh.Ask<MeshEcho, MeshEchoReply>(c.Id, new MeshEcho("hello"), TestContext.Current.CancellationToken);
        Assert.Equal(new MeshEchoReply("HELLO", a.Id), reply);

        var failed = await Assert.ThrowsAsync<MeshRequestException>(() => a.Mesh.Ask<MeshEcho, MeshEchoReply>(c.Id, new MeshEcho("boom"), TestContext.Current.CancellationToken));
        Assert.Equal("boom", failed.Message);
        Assert.Equal(typeof(InvalidOperationException).FullName, failed.RemoteErrorType);

        // C's traffic taught A the way: through B, two hops
        var route = a.Mesh.Nodes.Single(x => x.NodeId == c.Id);
        Assert.Equal(b.Id, route.Via);
        Assert.Equal(2, route.Hops);
    }


    [Fact]
    public async Task ARetryFloodsAroundABrokenRoute()
    {
        var a = this.Create("A");
        var b = this.Create("B");
        var c = this.Create("C");
        var d = this.Create("D");
        this.Line(a, b, d);
        await this.StartAll(a, b, d);
        await Linked(a, b);
        await Linked(b, d);

        await d.Mesh.Broadcast(new MeshChat("I am D"), TestContext.Current.CancellationToken);
        await WaitFor(() => a.Inbox.Texts.Contains("I am D"));
        Assert.Equal(b.Id, a.Mesh.Nodes.Single(x => x.NodeId == d.Id).Via);

        // a second way round, then the first one breaks - A's route still says B
        this.Line(a, c, d);
        await this.StartAll(c);
        await Linked(a, c);
        await Linked(c, d);
        this.air.OutOfRange("B", "D");
        await WaitFor(() => !b.IsLinkedTo(d));
        Assert.Equal(b.Id, a.Mesh.Nodes.Single(x => x.NodeId == d.Id).Via);

        await a.Mesh.SendTo(d.Id, new MeshChat("around"), TestContext.Current.CancellationToken);
        Assert.Contains("around", d.Inbox.Texts);
    }


    [Fact]
    public async Task ANodeNobodyReachesTimesOut()
    {
        var a = this.Create("A", options: o => o.DeliveryTimeout = TimeSpan.FromSeconds(1));
        await this.StartAll(a);

        var nobody = MeshIdentity.Create().NodeId;
        var ex = await Assert.ThrowsAsync<MeshDeliveryException>(() => a.Mesh.SendTo(nobody, new MeshChat("hello?"), TestContext.Current.CancellationToken));
        Assert.Equal(nobody, ex.NodeId);
        await Assert.ThrowsAsync<MeshDeliveryException>(() => a.Mesh.Ask<MeshEcho, MeshEchoReply>(nobody, new MeshEcho("?"), TestContext.Current.CancellationToken));
    }


    // ------------------------------------------------------------------ files and media

    [Fact]
    public async Task FilesCrossHops()
    {
        var a = this.Create("A");
        var b = this.Create("B");
        var c = this.Create("C");
        this.Line(a, b, c);
        await this.StartAll(a, b, c);
        await Linked(a, b);
        await Linked(b, c);

        Directory.CreateDirectory(this.root);
        var source = Path.Combine(this.root, "photo.bin");
        var bytes = RandomNumberGenerator.GetBytes(50_000);
        await File.WriteAllBytesAsync(source, bytes, TestContext.Current.CancellationToken);

        var reports = new ConcurrentQueue<HubTransferProgress>();
        var result = await a.Mesh.SendFile(c.Id, source, "../../holiday.bin", new SyncProgress(reports), TestContext.Current.CancellationToken);

        Assert.Equal(50_000, result.Size);
        var received = Assert.Single(c.Inbox.Files);
        Assert.Equal(a.Id, received.From);
        Assert.Equal("holiday.bin", received.FileName);
        Assert.Equal(Path.Combine(this.root, "C", "holiday.bin"), received.FilePath);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(received.FilePath, TestContext.Current.CancellationToken));
        Assert.Equal(50_000, reports.Max(x => x.BytesTransferred));
        Assert.Empty(Directory.GetFiles(Path.Combine(this.root, "C"), ".mesh-*"));
    }


    [Fact]
    public async Task AFileANodeWontTakeIsRefusedBeforeItIsSent()
    {
        var a = this.Create("A");
        var b = this.Create("B");
        var c = this.Create("C", files: false);
        this.Line(a, b, c);
        await this.StartAll(a, b, c);
        await Linked(a, b);
        await Linked(b, c);

        Directory.CreateDirectory(this.root);
        var source = Path.Combine(this.root, "note.txt");
        await File.WriteAllTextAsync(source, "hi", TestContext.Current.CancellationToken);

        b.Inbox.TakeFiles = false;
        var refused = await Assert.ThrowsAsync<MeshRequestException>(() => a.Mesh.SendFile(b.Id, source, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("Refused", refused.Message);

        var none = await Assert.ThrowsAsync<MeshRequestException>(() => a.Mesh.SendFile(c.Id, source, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("takes no files", none.Message);
    }


    [Fact]
    public async Task MediaChannelsCrossHops()
    {
        var a = this.Create("A");
        var b = this.Create("B");
        var c = this.Create("C");
        var shy = this.Create("S", media: false);
        this.Line(a, b, c);
        this.air.InRange("A", "S");
        await this.StartAll(a, b, c, shy);
        await Linked(a, b);
        await Linked(b, c);
        await Linked(a, shy);

        var opened = new TaskCompletionSource<MeshMediaChannelEventArgs>();
        c.Mesh.MediaChannelOpened += (_, e) => opened.TrySetResult(e);

        await using var channel = await a.Mesh.OpenMediaChannel(c.Id, TestContext.Current.CancellationToken);
        var other = await opened.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(a.Id, other.NodeId);
        Assert.Equal(c.Id, channel.ConnectionId);

        await channel.Send(Encoding.UTF8.GetBytes("ping"), TestContext.Current.CancellationToken);
        await using (var reading = other.Channel.Receive(TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken))
        {
            Assert.True(await reading.MoveNextAsync());
            Assert.Equal("ping", Encoding.UTF8.GetString(reading.Current.Span));
        }

        await other.Channel.Send(Encoding.UTF8.GetBytes("pong"), TestContext.Current.CancellationToken);
        await using (var reading = channel.Receive(TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken))
        {
            Assert.True(await reading.MoveNextAsync());
            Assert.Equal("pong", Encoding.UTF8.GetString(reading.Current.Span));
        }

        await Assert.ThrowsAsync<ArgumentException>(async () => await channel.Send(new byte[channel.MaxPacketSize + 1], TestContext.Current.CancellationToken));

        await channel.DisposeAsync();
        await other.Channel.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.False(other.Channel.IsOpen);

        await Assert.ThrowsAsync<MeshRequestException>(() => a.Mesh.OpenMediaChannel(shy.Id, TestContext.Current.CancellationToken));
    }


    // ------------------------------------------------------------------ registration

    [Fact]
    public void RegistrationMistakesThrow()
    {
        var identity = MeshIdentity.Create();
        void Mesh(Action<MeshBuilder> configure)
            => new ServiceCollection().AddUniversalServer(s => s.Multipeer(ServiceType).Mesh(MeshName, identity, configure));
        void Ok(MeshBuilder m) => m.Hub(h => h.UseMultipeer()).Links(o => o.UseMultipeer(ServiceType));

        Assert.Throws<InvalidOperationException>(() => Mesh(m => m.Links(o => o.UseMultipeer(ServiceType))));
        Assert.Throws<InvalidOperationException>(() => Mesh(m => m.Hub(h => h.UseMultipeer())));
        Assert.Throws<ArgumentException>(() => Mesh(m => Ok(m.Topic<MeshChat>("mesh.chat", MeshTestJson.Default.MeshChat))));
        Assert.Throws<InvalidOperationException>(() => Mesh(m => Ok(m.Topic<MeshChat>("a", MeshTestJson.Default.MeshChat).Topic<MeshChat>("b", MeshTestJson.Default.MeshChat))));
        Assert.Throws<InvalidOperationException>(() => Mesh(m => Ok(m.Topic<MeshChat>("a", MeshTestJson.Default.MeshChat).Topic<MeshEcho>("a", MeshTestJson.Default.MeshEcho))));
        Assert.Throws<ArgumentOutOfRangeException>(() => Mesh(m => Ok(m.Topic<MeshChat>("a", MeshTestJson.Default.MeshChat, ttl: 0))));
        Assert.Throws<InvalidOperationException>(() => Mesh(m => Ok(m.Configure(o => o.MaxNeighbors = 0))));
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddUniversalServer(s => s
            .Multipeer(ServiceType)
            .Mesh(MeshName, identity, Ok)
            .Mesh("other", identity, Ok)));
    }


    [Fact]
    public async Task SendingMistakesThrow()
    {
        var node = this.Create("A");
        await Assert.ThrowsAsync<InvalidOperationException>(() => node.Mesh.Broadcast(new MeshChat("not started")));

        await node.Mesh.Start(TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<ArgumentException>(() => node.Mesh.SendTo(node.Id, new MeshChat("me"), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => node.Mesh.Broadcast(new MeshEchoReply("no topic", "")));
    }


    [Fact]
    public async Task TheMeshLeavesTheServersHostIdAlone()
    {
        // the app's own HostId (its identity for its other hubs) stays; neighbours learn node ids when they link
        var a = this.Create("A", hostId: "install-a");
        var b = this.Create("B", hostId: "install-b");
        Assert.Equal("install-a", a.Services.GetRequiredService<UniversalServerOptions>().HostId);
        this.Line(a, b);
        await this.StartAll(a, b);
        await Linked(a, b);

        await a.Mesh.Broadcast(new MeshChat("hi"), TestContext.Current.CancellationToken);
        await WaitFor(() => b.Inbox.Texts.Contains("hi"));
    }


    // ------------------------------------------------------------------ pieces

    [Fact]
    public void IdentitiesSignAndProveTheirIds()
    {
        using var identity = MeshIdentity.Create();
        Assert.Equal(32, identity.NodeId.Length);
        Assert.Equal(identity.NodeId, MeshIdentity.NodeIdFor(identity.PublicKey));

        using var again = MeshIdentity.Import(identity.Export());
        Assert.Equal(identity.NodeId, again.NodeId);

        var file = Path.Combine(this.root, "id", "node.key");
        using var created = MeshIdentity.LoadOrCreate(file);
        using var loaded = MeshIdentity.LoadOrCreate(file);
        Assert.Equal(created.NodeId, loaded.NodeId);

        var envelope = new MeshEnvelope("1", MeshKind.Broadcast, identity.NodeId, identity.PublicKey, 1, 1, null, "chat", null,
            DateTimeOffset.FromUnixTimeMilliseconds(1000), [1, 2, 3], [], 8, 0, 0);
        envelope = envelope with { Signature = identity.Sign(MeshProtocol.SignedBytes(envelope)) };

        var keyring = new MeshKeyring();
        Assert.True(keyring.Verify(identity.NodeId, identity.PublicKey, MeshProtocol.SignedBytes(envelope), envelope.Signature));

        // relays may change the hop fields, nothing else
        var relayed = envelope with { Ttl = 3, Hops = 5, Attempt = 2 };
        Assert.True(keyring.Verify(identity.NodeId, identity.PublicKey, MeshProtocol.SignedBytes(relayed), relayed.Signature));
        var tampered = envelope with { Payload = [9] };
        Assert.False(keyring.Verify(identity.NodeId, identity.PublicKey, MeshProtocol.SignedBytes(tampered), tampered.Signature));

        // a key that isn't the id's is refused - and doesn't push the real key out
        using var impostor = MeshIdentity.Create();
        var forged = envelope with { OriginKey = impostor.PublicKey };
        forged = forged with { Signature = impostor.Sign(MeshProtocol.SignedBytes(forged)) };
        var fresh = new MeshKeyring();
        Assert.False(fresh.Verify(identity.NodeId, impostor.PublicKey, MeshProtocol.SignedBytes(forged), forged.Signature));
        Assert.True(fresh.Verify(identity.NodeId, identity.PublicKey, MeshProtocol.SignedBytes(envelope), envelope.Signature));
    }


    [Fact]
    public async Task OrderingWaitsForGapsThenGivesUp()
    {
        var ordering = new MeshOrdering(TimeSpan.FromSeconds(1));
        var delivered = new List<int>();
        Func<Task> D(int n) => () => { delivered.Add(n); return Task.CompletedTask; };
        var t0 = DateTimeOffset.FromUnixTimeSeconds(1000);

        async Task Run(List<Func<Task>> ready)
        {
            foreach (var r in ready)
                await r();
        }

        // an author's first message goes straight through; one after a gap waits
        await Run(ordering.Offer("x", true, 1, 1, D(1), t0));
        await Run(ordering.Offer("x", true, 1, 3, D(3), t0));
        Assert.Equal([1], delivered);
        await Run(ordering.Offer("x", true, 1, 2, D(2), t0));
        Assert.Equal([1, 2, 3], delivered);

        // a duplicate is dropped
        await Run(ordering.Offer("x", true, 1, 2, D(-2), t0));
        Assert.Equal([1, 2, 3], delivered);

        // a gap that never fills is given up on after the window
        await Run(ordering.Offer("x", true, 1, 6, D(6), t0));
        await Run(ordering.Offer("x", true, 1, 5, D(5), t0));
        Assert.Empty(ordering.Expire(t0 + TimeSpan.FromMilliseconds(500)));
        await Run(ordering.Expire(t0 + TimeSpan.FromSeconds(1)));
        Assert.Equal([1, 2, 3, 5, 6], delivered);
        await Run(ordering.Offer("x", true, 1, 4, D(4), t0));
        Assert.Equal([1, 2, 3, 5, 6], delivered);

        // heard first mid-way: waits for the window, in case earlier ones are on their way
        await Run(ordering.Offer("y", true, 1, 10, D(10), t0));
        await Run(ordering.Offer("y", true, 1, 9, D(9), t0));
        Assert.Equal([1, 2, 3, 5, 6], delivered);
        await Run(ordering.Expire(t0 + TimeSpan.FromSeconds(2)));
        Assert.Equal([1, 2, 3, 5, 6, 9, 10], delivered);

        // the author started again: counting starts over; an older run's message is dropped
        await Run(ordering.Offer("x", true, 2, 1, D(100), t0));
        await Run(ordering.Offer("x", true, 1, 7, D(-7), t0));
        Assert.Equal([1, 2, 3, 5, 6, 9, 10, 100], delivered);

        // broadcasts and direct messages count apart
        await Run(ordering.Offer("x", false, 2, 1, D(200), t0));
        Assert.Equal(200, delivered[^1]);

        var summary = ordering.Summary().ToDictionary(x => x.Origin);
        Assert.Equal(new MeshSummaryEntry("x", 2, 1), summary["x"]);
        Assert.Equal(new MeshSummaryEntry("y", 1, 10), summary["y"]);
    }


    sealed class SyncProgress(ConcurrentQueue<HubTransferProgress> reports) : IProgress<HubTransferProgress>
    {
        public void Report(HubTransferProgress value) => reports.Enqueue(value);
    }
}
