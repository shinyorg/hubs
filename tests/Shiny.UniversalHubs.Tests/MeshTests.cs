using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Shiny.UniversalHubs;

namespace Shiny.UniversalHubs.Tests;

public record FieldNote(string Text, int Priority);

[JsonSerializable(typeof(FieldNote))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
public partial class MeshTestJson : JsonSerializerContext;


[MeshContract]
public interface IField
{
    Task Say(string text);
    Task Leave(FieldNote note);
    [MeshDirect] Task Whisper(string text);
    [MeshBroadcast(MaxHops = 1)] Task Near(string text);
    [MeshBroadcast(CatchUp = false)] Task Typing(string text);
    Task<string> Shout(string text, CancellationToken cancellationToken);
    Task<string> WhoAmI();
    Task Photo(HubFile file);
    Task<HubFile?> Fetch(int size);
    Task<string> Talk(HubMedia media);
    Task<HubMedia> Listen(int packets);
}


public record Heard(string Method, string Text, MeshCallerContext Context);

/// <summary>
/// What reached one node
/// </summary>
public sealed class MeshInbox
{
    public ConcurrentQueue<Heard> Heard { get; } = new();
    public ConcurrentQueue<(string Name, byte[] Bytes)> Files { get; } = new();
    public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Hold { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int Running;
    public int MostRunning;

    public List<string> Texts(string method) => this.Heard.Where(x => x.Method == method).Select(x => x.Text).ToList();
    public List<string> Said => this.Texts("Say");
}


public class FieldNode(MeshInbox inbox) : MeshNode<IField>
{
    Task Hear(string method, string text)
    {
        inbox.Heard.Enqueue(new Heard(method, text, this.Context));
        return Task.CompletedTask;
    }

    public Task Say(string text) => this.Hear("Say", text);
    public Task Leave(FieldNote note) => this.Hear("Leave", $"{note.Text}/{note.Priority}");
    public Task Near(string text) => this.Hear("Near", text);
    public Task Typing(string text) => this.Hear("Typing", text);

    public async Task Whisper(string text)
    {
        await this.Hear("Whisper", text);
        if (text == "answer me")
            await this.Sender.Whisper("here you are");
    }

    public async Task<string> Shout(string text, CancellationToken cancellationToken)
    {
        await this.Hear("Shout", text);
        switch (text)
        {
            case "boom":
                throw new HubException("boom");

            case "secret":
                throw new InvalidOperationException("/Users/me/secret");

            case "hang":
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    inbox.Cancelled.TrySetResult();
                    throw;
                }
                break;

            case "hold":
                var running = Interlocked.Increment(ref inbox.Running);
                inbox.MostRunning = Math.Max(inbox.MostRunning, running);
                await inbox.Hold.Task.WaitAsync(cancellationToken);
                break;
        }
        return text.ToUpperInvariant();
    }

    public Task<string> WhoAmI() => Task.FromResult(this.Context.NodeId);

    public async Task Photo(HubFile file)
    {
        if (file.Name == "no.bin")
            throw new HubException("No thanks");

        using var bytes = new MemoryStream();
        await using (var stream = file.OpenRead())
            await stream.CopyToAsync(bytes);
        inbox.Files.Enqueue((file.Name, bytes.ToArray()));
    }

    public Task<HubFile?> Fetch(int size)
        => Task.FromResult(size == 0 ? null : HubFile.FromStream(new MemoryStream(MeshTests.Bytes(size)), "fetched.bin", size));

    public async Task<string> Talk(HubMedia media)
    {
        await foreach (var packet in media.Receive())
        {
            await media.Send(packet.Data.ToArray().Reverse().ToArray());
            return "heard " + packet.Data.Length;
        }
        return "nothing";
    }

    public Task<HubMedia> Listen(int packets)
    {
        var media = new HubMedia(HubMediaMode.Reliable);
        _ = Task.Run(async () =>
        {
            for (var i = 0; i < packets; i++)
                await media.Send(BitConverter.GetBytes(i));
            await media.DisposeAsync();
        });
        return Task.FromResult(media);
    }
}


/// <summary>
/// The mesh over the real Multipeer host and client transports, on an in-memory radio where each test decides who is in
/// range of whom
/// </summary>
public abstract class MeshTestBase : IAsyncLifetime
{
    private protected const string MeshName = "fieldnet";

    private protected readonly FakeMeshAir air = new();
    private protected readonly List<Node> nodes = new();
    private protected readonly string root = Path.Combine(Path.GetTempPath(), "universalhubs-mesh-tests", Guid.NewGuid().ToString("N"));

    static MeshTestBase() => Json.AddContext(MeshTestJson.Default);
    private protected static CancellationToken Token => TestContext.Current.CancellationToken;
    internal static byte[] Bytes(int size) => Enumerable.Range(0, size).Select(x => (byte)(x * 31 + x / 251)).ToArray();


    private protected sealed class Node(string name, ServiceProvider services)
    {
        public string Name => name;
        public ServiceProvider Services => services;
        public IMesh Mesh => services.GetRequiredService<IMesh>();
        public MeshAll<IField> All => this.Mesh.All<IField>();
        public MeshInbox Inbox => services.GetRequiredService<MeshInbox>();
        public string Id => this.Mesh.NodeId;
        public IField To(Node other) => this.Mesh.Node<IField>(other.Id);
        public bool IsLinkedTo(Node other) => this.Mesh.Neighbors.Any(x => x.NodeId == other.Id);
        public int HubConnections => services.GetRequiredService<IHubContext<MeshLinkHub>>().ConnectedClients.Count;
    }


    public ValueTask InitializeAsync() => ValueTask.CompletedTask;


    public async ValueTask DisposeAsync()
    {
        foreach (var node in this.nodes)
            await this.Remove(node);
        if (Directory.Exists(this.root))
            Directory.Delete(this.root, true);
    }


    private protected async Task Remove(Node node)
    {
        await node.Mesh.Stop();
        await node.Services.DisposeAsync();
    }


    private protected Node Create(string name, Action<MeshBuilder>? also = null, Action<MeshOptions>? options = null, MeshIdentity? identity = null, string? hostId = null)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<MeshInbox>()
            .AddSingleton(this.air.Device(name))
            .AddUniversalServer(server => server
                .Configure(o => o.HostId = hostId ?? o.HostId)
                .Mesh<IField, FieldNode>(MeshName, mesh =>
                {
                    mesh.UseMultipeer(displayName: name)
                        .Identity(identity ?? MeshIdentity.Create())
                        .Configure(o =>
                        {
                            o.RetryInterval = TimeSpan.FromMilliseconds(200);
                            o.OrderingWindow = TimeSpan.FromMilliseconds(300);
                            o.DeliveryTimeout = TimeSpan.FromSeconds(8);
                            o.TickInterval = TimeSpan.FromMilliseconds(50);
                            o.FileChunkSize = 4 * 1024;
                            options?.Invoke(o);
                        });
                    also?.Invoke(mesh);
                }))
            .BuildServiceProvider();

        var node = new Node(name, services);
        this.nodes.Add(node);
        return node;
    }


    private protected async Task StartAll(params Node[] start)
    {
        foreach (var node in start)
            await node.Mesh.Start(Token);
    }


    private protected void Line(params Node[] line)
    {
        for (var i = 1; i < line.Length; i++)
            this.air.InRange(line[i - 1].Name, line[i].Name);
    }


    /// <summary>
    /// A, B and C, where A and C only reach each other through B
    /// </summary>
    private protected async Task<(Node A, Node B, Node C)> Three(Action<MeshOptions>? options = null)
    {
        var a = this.Create("A", options: options);
        var b = this.Create("B", options: options);
        var c = this.Create("C", options: options);
        this.Line(a, b, c);
        await this.StartAll(a, b, c);
        await Linked(a, b);
        await Linked(b, c);
        return (a, b, c);
    }


    private protected static Task Linked(Node a, Node b) => WaitFor(() => a.IsLinkedTo(b) && b.IsLinkedTo(a));


    private protected static async Task WaitFor(Func<bool> condition, int timeoutMs = 10000)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (waited.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException("Condition was not met in time");
            await Task.Delay(20);
        }
    }
}


public class MeshTests : MeshTestBase
{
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
        await x.All.Say("from X");
        await WaitFor(() => stranded.Inbox.Said.Contains("from X"));
    }


    // ------------------------------------------------------------------ broadcasts

    [Fact]
    public async Task BroadcastsCrossHopsInOrder()
    {
        var (a, b, c) = await this.Three();
        for (var i = 0; i < 30; i++)
            await a.All.Say($"m{i}");

        await WaitFor(() => c.Inbox.Heard.Count == 30 && b.Inbox.Heard.Count == 30);
        Assert.Equal(Enumerable.Range(0, 30).Select(i => $"m{i}"), c.Inbox.Said);
        Assert.All(c.Inbox.Heard, m => Assert.Equal(2, m.Context.Hops));
        Assert.All(c.Inbox.Heard, m => Assert.Equal(a.Id, m.Context.NodeId));
        Assert.All(c.Inbox.Heard, m => Assert.True(m.Context.IsBroadcast));
        Assert.All(b.Inbox.Heard, m => Assert.Equal(1, m.Context.Hops));

        // nobody gets its own, and nobody gets one twice
        await Task.Delay(300, Token);
        Assert.Empty(a.Inbox.Heard);
        Assert.Equal(30, c.Inbox.Heard.Count);

        await a.All.Leave(new FieldNote("gate", 2));
        await WaitFor(() => c.Inbox.Texts("Leave").SequenceEqual(["gate/2"]));
    }


    [Fact]
    public async Task ABroadcastGoesNoFurtherThanItIsAllowed()
    {
        var a = this.Create("A");
        var b = this.Create("B");
        var c = this.Create("C", options: o => o.DefaultTtl = 1);
        this.Line(a, b, c);
        await this.StartAll(a, b, c);
        await Linked(a, b);
        await Linked(b, c);

        // the node's own limit
        await c.All.Say("one hop");
        // the method's
        await a.All.Near("only next door");
        // what one method leaves out is no gap in the others
        var clock = Stopwatch.StartNew();
        await a.All.Say("far");
        await WaitFor(() => b.Inbox.Said.Contains("one hop") && b.Inbox.Texts("Near").Count == 1 && c.Inbox.Said.Contains("far"));

        await Task.Delay(300, Token);
        Assert.DoesNotContain("one hop", a.Inbox.Said);
        Assert.Empty(c.Inbox.Texts("Near"));
    }


    [Fact]
    public async Task ANodeCatchesUpAfterASplit()
    {
        var (a, b, c) = await this.Three();
        await a.All.Say("before");
        await a.All.Typing("before");
        await WaitFor(() => c.Inbox.Said.Contains("before") && c.Inbox.Texts("Typing").Count == 1);

        this.air.OutOfRange("B", "C");
        await WaitFor(() => !b.IsLinkedTo(c) && !c.IsLinkedTo(b));

        await a.All.Say("during 1");
        await a.All.Typing("during");
        await a.All.Say("during 2");
        await c.All.Say("from C alone");
        await WaitFor(() => b.Inbox.Said.Contains("during 2") && b.Inbox.Texts("Typing").Count == 2);
        Assert.Equal(["before"], c.Inbox.Said);

        this.air.InRange("B", "C");
        await Linked(b, c);
        await WaitFor(() => c.Inbox.Said.Count == 3 && a.Inbox.Said.Contains("from C alone"));
        Assert.Equal(["before", "during 1", "during 2"], c.Inbox.Said);

        // what is only true for a moment isn't kept for later - and the next one doesn't wait for it for ever
        await a.All.Typing("after");
        await WaitFor(() => c.Inbox.Texts("Typing").Count == 2);
        Assert.Equal(["before", "after"], c.Inbox.Texts("Typing"));
    }


    [Fact]
    public async Task AnUntrustedAuthorIsNeitherDeliveredNorRelayed()
    {
        var stranger = MeshIdentity.Create();
        var a = this.Create("A", identity: stranger);
        var b = this.Create("B", also: m => m.Trust((id, _, _) => ValueTask.FromResult(id != stranger.NodeId)));
        var c = this.Create("C");
        this.Line(a, b, c);
        await this.StartAll(a, b, c);
        await Linked(a, b);
        await Linked(b, c);

        await a.All.Say("from A");
        await b.All.Say("from B");
        await WaitFor(() => c.Inbox.Said.Contains("from B"));
        await Task.Delay(300, Token);
        Assert.Empty(b.Inbox.Heard);
        Assert.Equal(["from B"], c.Inbox.Said);
    }


    // ------------------------------------------------------------------ to one node

    [Fact]
    public async Task MessagesAndCallsCrossHops()
    {
        var (a, b, c) = await this.Three();
        for (var i = 0; i < 5; i++)
            await a.To(c).Whisper($"d{i}");
        await WaitFor(() => c.Inbox.Heard.Count == 5);
        Assert.Equal(["d0", "d1", "d2", "d3", "d4"], c.Inbox.Texts("Whisper"));
        Assert.All(c.Inbox.Heard, m => Assert.False(m.Context.IsBroadcast));
        Assert.Empty(b.Inbox.Heard);

        Assert.Equal("HELLO", await a.To(c).Shout("hello", Token));
        Assert.Equal(a.Id, await a.To(c).WhoAmI());

        var failed = await Assert.ThrowsAsync<MeshRequestException>(() => a.To(c).Shout("boom", Token));
        Assert.Equal("boom", failed.Message);
        Assert.Equal(nameof(HubException), failed.RemoteErrorType);

        // what the app didn't write for others stays there
        var hidden = await Assert.ThrowsAsync<MeshRequestException>(() => a.To(c).Shout("secret", Token));
        Assert.DoesNotContain("/Users", hidden.Message);

        // C's traffic taught A the way: through B, two hops
        var route = a.Mesh.Nodes.Single(x => x.NodeId == c.Id);
        Assert.Equal(b.Id, route.Via);
        Assert.Equal(2, route.Hops);
    }


    [Fact]
    public async Task ANodeCallsItsCallerBack()
    {
        var (a, _, c) = await this.Three();
        await a.To(c).Whisper("answer me");
        await WaitFor(() => a.Inbox.Texts("Whisper").SequenceEqual(["here you are"]));
    }


    [Fact]
    public async Task MessagesSentAtOnceStartInOrder()
    {
        var (a, _, c) = await this.Three();
        // the first of them has to ask for C's key, and they all wait for it
        await Task.WhenAll(Enumerable.Range(0, 40).Select(i => a.To(c).Whisper($"{i}")));
        await WaitFor(() => c.Inbox.Heard.Count == 40);
        Assert.Equal(Enumerable.Range(0, 40).Select(i => $"{i}"), c.Inbox.Texts("Whisper"));
    }


    [Fact]
    public async Task ASlowCallHoldsNobodyUp()
    {
        var (a, _, c) = await this.Three(o => o.MaxConcurrentCalls = 2);
        var held = new[] { a.To(c).Shout("hold", Token), a.To(c).Shout("hold", Token), a.To(c).Shout("hold", Token) };
        await WaitFor(() => Volatile.Read(ref c.Inbox.Running) == 2);
        await Task.Delay(200, Token);
        Assert.Equal(2, c.Inbox.MostRunning);

        c.Inbox.Hold.SetResult();
        Assert.All(await Task.WhenAll(held), x => Assert.Equal("HOLD", x));
    }


    [Fact]
    public async Task CancellingACallCancelsTheMethod()
    {
        var (a, _, c) = await this.Three();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var call = a.To(c).Shout("hang", cts.Token);
        await WaitFor(() => c.Inbox.Heard.Count == 1);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        await c.Inbox.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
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

        await d.All.Say("I am D");
        await WaitFor(() => a.Inbox.Said.Contains("I am D"));
        Assert.Equal(b.Id, a.Mesh.Nodes.Single(x => x.NodeId == d.Id).Via);

        // a second way round, then the first one breaks - A's route still says B
        this.Line(a, c, d);
        await this.StartAll(c);
        await Linked(a, c);
        await Linked(c, d);
        this.air.OutOfRange("B", "D");
        await WaitFor(() => !b.IsLinkedTo(d));
        Assert.Equal(b.Id, a.Mesh.Nodes.Single(x => x.NodeId == d.Id).Via);

        await a.To(d).Whisper("around");
        await WaitFor(() => d.Inbox.Texts("Whisper").Contains("around"));
    }


    // a relay lost on a link that was going (two links switching over), and the neighbour's summary came after this node's: the
    // node asks for what the summary shows it lacks
    [Fact]
    public async Task ABroadcastLostOnTheWayIsAskedForWhenANeighbourHasIt()
    {
        var a = this.Create("A");
        var b = this.Create("B");
        var d = this.Create("D");
        this.Line(a, b, d);
        await this.StartAll(a, b, d);
        await Linked(a, b);
        await Linked(b, d);
        await a.All.Say("A here");
        await WaitFor(() => d.Inbox.Said.Contains("A here"));

        var gone = Encoding.UTF8.GetBytes("lost in the air");
        var dId = Encoding.UTF8.GetBytes(d.Id);
        var sequence = Encoding.UTF8.GetBytes("\"Sequence\"");
        var theirsSeen = 0;
        var relayLost = 0;
        this.air.Lost = (from, to, m) =>
        {
            var span = m.AsSpan();
            // the relay, once: what comes back when A asks gets through
            if (from == "B" && to == "A" && span.IndexOf(gone) >= 0)
                return Interlocked.Exchange(ref relayLost, 1) == 0;
            if (from == "B" && to == "A" && span.IndexOf(sequence) >= 0 && span.IndexOf(dId) >= 0)
                Volatile.Write(ref theirsSeen, 1);
            // what A has goes nowhere until B has said what it has
            return from == "A" && to == "B" && span.IndexOf(sequence) >= 0 && Volatile.Read(ref theirsSeen) == 0;
        };

        await d.All.Say("lost in the air");
        await WaitFor(() => b.Inbox.Said.Contains("lost in the air"));
        this.air.OutOfRange("A", "B");
        await WaitFor(() => !a.IsLinkedTo(b) && !b.IsLinkedTo(a));
        this.air.InRange("A", "B");
        await Linked(a, b);

        await WaitFor(() => a.Inbox.Said.Contains("lost in the air"));
    }


    // two links to one neighbour settle on one: what the other held - queued, or partway out when it went - goes on the one
    // that stays
    [Fact]
    public async Task WhatALinkHeldGoesOnTheLinkThatReplacedIt()
    {
        var a = this.Create("A");
        await this.StartAll(a);
        var runtime = (MeshRuntime)a.Mesh;
        var x = MeshIdentity.Create().NodeId;
        var old = new HeldLink(x) { Holds = true };
        Assert.Null(runtime.Register(old));

        for (var i = 0; i < 30; i++)
            await a.All.Say($"m{i}");
        await WaitFor(() => Volatile.Read(ref old.Started) == 16);

        var replacement = new HeldLink(x);
        Assert.Null(runtime.Register(replacement));
        old.Gate.SetException(new HubDisconnectedException("The link went"));

        static bool IsSaid(MeshEnvelope e) => e.Kind is not (MeshKind.Summary or MeshKind.LinkState);
        await WaitFor(() => replacement.Sent.Where(IsSaid).Select(e => e.Id).Distinct().Count() == 30);
        Assert.Empty(old.Sent.Where(IsSaid));
    }


    sealed class HeldLink(string nodeId) : MeshLink(nodeId, nodeId, DateTimeOffset.UtcNow)
    {
        public int Started;
        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<MeshEnvelope> Sent { get; } = new();
        public bool Holds { get; init; }
        public override bool Dialed => true;

        protected override async Task Send(MeshEnvelope envelope)
        {
            Interlocked.Increment(ref this.Started);
            if (this.Holds)
                await this.Gate.Task;
            this.Sent.Enqueue(envelope);
        }

        protected override Task Disconnect(string reason) => Task.CompletedTask;
    }


    [Fact]
    public async Task ANodeNobodyReachesTimesOut()
    {
        var a = this.Create("A", options: o => o.DeliveryTimeout = TimeSpan.FromSeconds(1));
        await this.StartAll(a);

        var nobody = MeshIdentity.Create().NodeId;
        var ex = await Assert.ThrowsAsync<MeshDeliveryException>(() => a.Mesh.Node<IField>(nobody).Whisper("hello?"));
        Assert.Equal(nobody, ex.NodeId);
        await Assert.ThrowsAsync<MeshDeliveryException>(() => a.Mesh.Node<IField>(nobody).Shout("?", Token));
        await Assert.ThrowsAsync<MeshDeliveryException>(() => a.Mesh.Node<IField>(nobody).Photo(HubFile.FromStream(new MemoryStream([1]), "a.bin")));
    }


    // ------------------------------------------------------------------ encryption

    [Fact]
    public async Task ARelayCantReadWhatIsForOneNode()
    {
        var (a, _, c) = await this.Three();
        var air = new ConcurrentQueue<byte[]>();
        this.air.Overheard = (_, _, bytes) => air.Enqueue(bytes);
        bool Overheard(string text) => air.Any(x => x.AsSpan().IndexOf(Encoding.UTF8.GetBytes(text)) >= 0);

        // everyone gets this one, so it is there to be read: the check below would find what isn't encrypted
        await a.All.Say("for-everyone");
        await WaitFor(() => c.Inbox.Said.Count == 1);
        Assert.True(Overheard("for-everyone"));

        await a.To(c).Whisper("for-C-only");
        Assert.Equal("CALL-FOR-C", await a.To(c).Shout("call-for-c", Token));
        await Assert.ThrowsAsync<MeshRequestException>(() => a.To(c).Shout("boom", Token));
        var secret = "file-for-C-" + new string('x', 5000);
        await a.To(c).Photo(HubFile.FromStream(new MemoryStream(Encoding.UTF8.GetBytes(secret)), "name-for-C.txt"));
        Assert.Equal(secret, Encoding.UTF8.GetString(c.Inbox.Files.Single().Bytes));

        foreach (var text in (string[])["for-C-only", "call-for-c", "CALL-FOR-C", "boom", "file-for-C-", "name-for-C.txt", "Whisper", "Shout", "Photo"])
            Assert.False(Overheard(text), text + " was readable on the way");
    }


    [Fact]
    public async Task ANodeThatStartedAgainIsAskedForItsNewKey()
    {
        var identity = MeshIdentity.Create();
        var (a, b) = (this.Create("A"), this.Create("B"));
        var c = this.Create("C", identity: identity);
        this.Line(a, b, c);
        await this.StartAll(a, b, c);
        await Linked(a, b);
        await Linked(b, c);
        await a.To(c).Whisper("one");

        await this.Remove(c);
        this.nodes.Remove(c);
        await WaitFor(() => b.Mesh.Neighbors.Count == 1);
        var again = this.Create("C", identity: MeshIdentity.Import(identity.Export()));
        await this.StartAll(again);
        await Linked(b, again);

        // sealed with the key C had before it stopped
        await a.To(again).Whisper("two");
        await WaitFor(() => again.Inbox.Texts("Whisper").SequenceEqual(["two"]));
        Assert.Equal("THREE", await a.To(again).Shout("three", Token));
    }


    [Fact]
    public void ASealedMessageOpensOnlyInItsPlace()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1000);
        using var keys = new MeshSealKeys(TimeSpan.FromHours(1));
        using var others = new MeshSealKeys(TimeSpan.FromHours(1));
        var (key, _) = keys.Current(now);
        var context = "from A to B"u8.ToArray();
        var text = "hello"u8.ToArray();

        var payload = MeshSeal.Seal(key, text, context);
        Assert.Equal(text, keys.Open(payload, context, now));
        // twice the same isn't the same twice
        Assert.NotEqual(payload, MeshSeal.Seal(key, text, context));
        // another node's
        Assert.Null(others.Open(payload, context, now));
        // another envelope's
        Assert.ThrowsAny<CryptographicException>(() => keys.Open(payload, "from X to B"u8.ToArray(), now));

        // changed anywhere: refused, or taken for one with a key this node doesn't have
        foreach (var i in Enumerable.Range(0, payload.Length))
        {
            var changed = payload.ToArray();
            changed[i] ^= 1;
            if (i < MeshSeal.KeyIdSize)
                Assert.Null(keys.Open(changed, context, now));
            else
                Assert.ThrowsAny<CryptographicException>(() => keys.Open(changed, context, now));
        }
        foreach (var length in Enumerable.Range(0, MeshSeal.Overhead))
            Assert.ThrowsAny<CryptographicException>(() => keys.Open(payload.AsSpan(0, length), context, now));
    }


    [Fact]
    public void KeysAreReplacedAndTheLastOneStaysAWhile()
    {
        var hour = TimeSpan.FromHours(1);
        var start = DateTimeOffset.FromUnixTimeSeconds(1000);
        using var keys = new MeshSealKeys(hour);
        var (first, lifetime) = keys.Current(start);
        Assert.Equal(hour, lifetime);
        Assert.Equal(hour / 2, keys.Current(start + hour / 2).Lifetime);
        var early = MeshSeal.Seal(first, "early"u8, []);

        var (second, _) = keys.Current(start + hour);
        Assert.NotEqual(first, second);
        Assert.Equal("early"u8.ToArray(), keys.Open(early, [], start + hour));
        Assert.Null(keys.Open(early, [], start + hour * 2));

        // nobody asked for days
        keys.Rotate(start + hour * 100);
        Assert.Null(keys.Open(MeshSeal.Seal(second, "old"u8, []), [], start + hour * 100));
    }


    [Fact]
    public void LanesHaveAKeyForEachDirection()
    {
        var secret = RandomNumberGenerator.GetBytes(32);
        var call = Guid.NewGuid();
        using var caller = new MeshLaneKeys(secret, call, true);
        using var answerer = new MeshLaneKeys(secret, call, false);

        var data = caller.Seal("hi"u8, MeshKind.Lane, 1, []);
        Assert.Equal("hi"u8.ToArray(), answerer.Open(data, MeshKind.Lane, 1, []));
        Assert.ThrowsAny<CryptographicException>(() => answerer.Open(data, MeshKind.Lane, 2, []));
        Assert.ThrowsAny<CryptographicException>(() => answerer.Open(data, MeshKind.LanePacket, 1, []));
        Assert.ThrowsAny<CryptographicException>(() => caller.Open(data, MeshKind.Lane, 1, []));
        Assert.NotEqual(data, answerer.Seal("hi"u8, MeshKind.Lane, 1, []));
        using var other = new MeshLaneKeys(secret, Guid.NewGuid(), false);
        Assert.ThrowsAny<CryptographicException>(() => other.Open(data, MeshKind.Lane, 1, []));
    }


    // ------------------------------------------------------------------ files and media

    [Fact]
    public async Task FilesCrossHopsBothWays()
    {
        var (a, _, c) = await this.Three();
        var bytes = Bytes(200_000);
        var reports = new ConcurrentQueue<long>();
        var photo = HubFile.FromStream(new MemoryStream(bytes), "photo.bin", bytes.Length);
        photo.Progress += (_, p) => reports.Enqueue(p.BytesTransferred);
        await a.To(c).Photo(photo);

        var (name, received) = Assert.Single(c.Inbox.Files);
        Assert.Equal("photo.bin", name);
        Assert.Equal(bytes, received);
        Assert.Equal(200_000, reports.Max());

        await using (var fetched = await a.To(c).Fetch(150_000))
        {
            Assert.Equal("fetched.bin", fetched!.Name);
            Directory.CreateDirectory(this.root);
            var path = Path.Combine(this.root, "fetched.bin");
            await fetched.SaveTo(path, Token);
            Assert.Equal(Bytes(150_000), await File.ReadAllBytesAsync(path, Token));
        }
        Assert.Null(await a.To(c).Fetch(0));

        // nothing is left of any of them
        await WaitFor(() => Open(a) == 0 && Open(c) == 0);
    }


    static int Open(Node node) => ((MeshRuntime)node.Mesh).OpenChannels;


    [Fact]
    public async Task AFileOutlivesABrokenRoute()
    {
        var (a, b, c) = await this.Three();
        var bytes = Bytes(3_000_000);
        var photo = HubFile.FromStream(new MemoryStream(bytes), "photo.bin", bytes.Length);
        var moving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        photo.Progress += (_, p) =>
        {
            if (p.BytesTransferred > 100_000)
                moving.TrySetResult();
        };
        var sending = a.To(c).Photo(photo);
        await moving.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);

        this.air.OutOfRange("B", "C");
        await WaitFor(() => !b.IsLinkedTo(c));
        Assert.False(sending.IsCompleted);
        this.air.InRange("B", "C");
        await sending.WaitAsync(TimeSpan.FromSeconds(30), Token);
        Assert.Equal(bytes, c.Inbox.Files.Single().Bytes);
    }


    [Fact]
    public async Task AFileANodeWontTakeIsRefused()
    {
        var a = this.Create("A");
        var b = this.Create("B", options: o => o.MaxFileSize = 1000);
        this.Line(a, b);
        await this.StartAll(a, b);
        await Linked(a, b);

        var refused = await Assert.ThrowsAsync<MeshRequestException>(() => a.To(b).Photo(HubFile.FromStream(new MemoryStream(Bytes(500)), "no.bin", 500)));
        Assert.Equal("No thanks", refused.Message);
        await Assert.ThrowsAnyAsync<HubException>(() => a.To(b).Photo(HubFile.FromStream(new MemoryStream(Bytes(5000)), "big.bin", 5000)));
        await a.To(b).Photo(HubFile.FromStream(new MemoryStream(Bytes(1000)), "fits.bin", 1000));
        Assert.Equal("fits.bin", b.Inbox.Files.Single().Name);
        await WaitFor(() => Open(a) == 0 && Open(b) == 0);
    }


    [Fact]
    public async Task MediaCrossesHopsBothWays()
    {
        var (a, _, c) = await this.Three();
        await using (var media = new HubMedia())
        {
            var call = a.To(c).Talk(media);
            // the first packets of live media may find nobody there yet
            using var sending = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var sender = Task.Run(async () =>
            {
                while (!sending.IsCancellationRequested)
                {
                    await media.Send(new byte[] { 1, 2, 3 });
                    await Task.Delay(20);
                }
            }, Token);

            await using (var reading = media.Receive(Token).GetAsyncEnumerator(Token))
            {
                Assert.True(await reading.MoveNextAsync());
                Assert.Equal([3, 2, 1], reading.Current.Data.ToArray());
            }
            sending.Cancel();
            await sender;
            Assert.Equal("heard 3", await call);
        }

        await using (var listening = await a.To(c).Listen(300))
        {
            var numbers = new List<int>();
            await foreach (var packet in listening.Receive(Token))
                numbers.Add(BitConverter.ToInt32(packet.Data.Span));
            Assert.Equal(Enumerable.Range(0, 300), numbers);
        }
        await WaitFor(() => Open(a) == 0 && Open(c) == 0);
    }


    [Fact]
    public async Task MediaEndsWhenTheOtherNodeIsGone()
    {
        var (a, b, c) = await this.Three(o => o.DeliveryTimeout = TimeSpan.FromSeconds(1));
        await using var listening = await a.To(c).Listen(0x7FFFFFFF);
        await using var reading = listening.Receive(Token).GetAsyncEnumerator(Token);
        Assert.True(await reading.MoveNextAsync());

        this.air.OutOfRange("B", "C");
        await WaitFor(() => !listening.IsOpen, 15000);
        await WaitFor(() => Open(a) == 0 && Open(c) == 0);
    }


    [Fact]
    public async Task LiveMediaGoesOnWhenPacketsAreLost()
    {
        var limits = new HubLaneLimits(null, 1024, 4);
        var settings = new HubLaneSettings(4096, 16 * 1024);
        var here = new HubLanes(false, limits, null) { LosesPackets = true };
        var there = new HubLanes(true, limits, null) { LosesPackets = true };
        var count = 0;
        here.Attach(settings, m =>
        {
            // every other one never arrives
            if (m.Class != HubLaneClass.Live || Interlocked.Increment(ref count) % 2 == 0)
                there.Received(m with { Payload = m.Payload.ToArray() });
            return ValueTask.CompletedTask;
        });
        there.Attach(settings, m =>
        {
            here.Received(m with { Payload = m.Payload.ToArray() });
            return ValueTask.CompletedTask;
        });

        await using var sender = new HubMedia(maxPacketSize: 1000);
        var writer = new HubArgumentWriter(new JsonHubSerializer()).WriteMedia(sender);
        await using var receiver = new HubArgumentReader(new JsonHubSerializer(), writer.ToArray(new JsonHubSerializer(), here), there).ReadMedia();

        // far more than the other side would have let out, had it been counted
        var received = 0;
        var reading = Task.Run(async () =>
        {
            await foreach (var _ in receiver!.Receive(Token))
                Interlocked.Increment(ref received);
        }, Token);
        for (var i = 0; i < 400; i++)
        {
            var before = Volatile.Read(ref count);
            await sender.Send(new byte[900], Token);
            await WaitFor(() => Volatile.Read(ref count) > before);
        }
        await WaitFor(() => Volatile.Read(ref received) >= 190);
        Assert.Equal(400, count);
        await sender.DisposeAsync();
        await reading;
    }


    // ------------------------------------------------------------------ registration

    [Fact]
    public void RegistrationMistakesThrow()
    {
        IServiceCollection Mesh(Action<MeshBuilder> configure, string name = MeshName)
            => new ServiceCollection().AddUniversalServer(s => s.Mesh<IField, FieldNode>(name, configure));

        Assert.Contains("transport", Assert.Throws<InvalidOperationException>(() => Mesh(_ => { })).Message);
        Assert.Throws<InvalidOperationException>(() => Mesh(m => m.UseHttp().Configure(o => o.MaxNeighbors = 0)));
        Assert.Throws<InvalidOperationException>(() => Mesh(m => m.UseHttp().Configure(o => o.EncryptionKeyLifetime = TimeSpan.Zero)));
        Assert.Throws<InvalidOperationException>(() => Mesh(m => m.UseHttp().UseHttp()));
        // longer than an mDNS service type may be
        Assert.ThrowsAny<ArgumentException>(() => Mesh(m => m.UseHttp(), "a-name-that-is-too-long"));
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddUniversalServer(s => s
            .Mesh<IField, FieldNode>(MeshName, m => m.UseHttp())
            .Mesh<IField, FieldNode>("other", m => m.UseHttp())));
        // a device has one Multipeer service type
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddUniversalServer(s => s
            .Multipeer("mine")
            .Mesh<IField, FieldNode>(MeshName, m => m.UseMultipeer("theirs"))));
        new ServiceCollection().AddUniversalServer(s => s
            .Multipeer("mine")
            .Mesh<IField, FieldNode>(MeshName, m => m.UseMultipeer()));

        // every transport at once, with nothing to say about any
        Mesh(m => m.UseHttp().UseBluetoothLE().UseMultipeer().UseNearby());
    }


    [Fact]
    public void ANamesBluetoothIdsNeverChange()
    {
        // deployed nodes find each other by these
        Assert.Equal("26a588b4-19c1-5365-95fd-8f43e69a5013", BleUuid.FromName(MeshName));
        Assert.NotEqual(BleUuid.FromName(MeshName), BleUuid.FromName(MeshName + "/hub"));
    }


    [Fact]
    public async Task SendingMistakesThrow()
    {
        var node = this.Create("A");
        Assert.Throws<InvalidOperationException>(() => node.Mesh.All<IMeshLinkLike>());
        await Assert.ThrowsAsync<InvalidOperationException>(() => node.All.Say("not started"));

        await this.StartAll(node);
        Assert.Throws<ArgumentException>(() => node.To(node));
        Assert.Throws<ArgumentException>(() => node.Mesh.Node<IField>("Bob"));
        var large = await Assert.ThrowsAsync<HubException>(() => node.All.Say(new string('x', 300_000)));
        Assert.Contains("HubFile", large.Message);
    }

    interface IMeshLinkLike;


    [Fact]
    public async Task NodesThatWriteDifferentlyDontLink()
    {
        var a = this.Create("A");
        var b = this.Create("B", also: m => m.Serializer(new OtherSerializer()));
        this.Line(a, b);
        await this.StartAll(a, b);
        await Task.Delay(500, Token);
        Assert.Empty(a.Mesh.Neighbors);
        Assert.Empty(b.Mesh.Neighbors);
    }

    sealed class OtherSerializer : IHubSerializer
    {
        readonly JsonHubSerializer json = new();
        public string Name => "other";
        public byte[] Serialize<T>(T value) => this.json.Serialize(value);
        public T Deserialize<T>(ReadOnlySpan<byte> data) => this.json.Deserialize<T>(data);
    }


    [Fact]
    public async Task ANodeKeepsItsIdWithoutBeingToldTo()
    {
        var keys = new Dictionary<string, byte[]>();
        async Task<string> Run()
        {
            await using var services = new ServiceCollection()
                .AddLogging()
                .AddSingleton<MeshInbox>()
                .AddSingleton<IHubKeyStore>(new Keys(keys))
                .AddSingleton(this.air.Device("K"))
                .AddUniversalServer(s => s.Mesh<IField, FieldNode>(MeshName, m => m.UseMultipeer()))
                .BuildServiceProvider();
            var mesh = services.GetRequiredService<IMesh>();
            Assert.Throws<InvalidOperationException>(() => mesh.NodeId);
            await mesh.Start(Token);
            var id = mesh.NodeId;
            await mesh.Stop();
            return id;
        }

        Assert.Equal(await Run(), await Run());
        Assert.Single(keys);
    }

    sealed class Keys(Dictionary<string, byte[]> keys) : IHubKeyStore
    {
        public ValueTask<byte[]?> Load(string name, CancellationToken cancellationToken) => ValueTask.FromResult(keys.GetValueOrDefault(name));
        public ValueTask Save(string name, byte[] key, CancellationToken cancellationToken)
        {
            keys[name] = key;
            return ValueTask.CompletedTask;
        }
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

        await a.All.Say("hi");
        await WaitFor(() => b.Inbox.Said.Contains("hi"));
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

        var envelope = Envelope(identity);
        envelope = envelope with { Signature = identity.Sign(MeshProtocol.SignedBytes(envelope)) };

        var keyring = new MeshKeyring();
        Assert.True(keyring.Verify(identity.NodeId, identity.PublicKey, MeshProtocol.SignedBytes(envelope), envelope.Signature));

        // relays may change the hop fields, nothing else
        var relayed = envelope with { Ttl = 3, Hops = 5, Attempt = 2 };
        Assert.True(keyring.Verify(identity.NodeId, identity.PublicKey, MeshProtocol.SignedBytes(relayed), relayed.Signature));
        var tampered = envelope with { Payload = [9] };
        Assert.False(keyring.Verify(identity.NodeId, identity.PublicKey, MeshProtocol.SignedBytes(tampered), tampered.Signature));

        var flagged = envelope with { Flags = MeshFlags.Transient };
        Assert.False(keyring.Verify(identity.NodeId, identity.PublicKey, MeshProtocol.SignedBytes(flagged), flagged.Signature));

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
        await Run(ordering.Offer(new MeshLine("x", ""), 1, 1, D(1), t0));
        await Run(ordering.Offer(new MeshLine("x", ""), 1, 3, D(3), t0));
        Assert.Equal([1], delivered);
        await Run(ordering.Offer(new MeshLine("x", ""), 1, 2, D(2), t0));
        Assert.Equal([1, 2, 3], delivered);

        // a duplicate is dropped
        await Run(ordering.Offer(new MeshLine("x", ""), 1, 2, D(-2), t0));
        Assert.Equal([1, 2, 3], delivered);

        // a gap that never fills is given up on after the window
        await Run(ordering.Offer(new MeshLine("x", ""), 1, 6, D(6), t0));
        await Run(ordering.Offer(new MeshLine("x", ""), 1, 5, D(5), t0));
        Assert.Empty(ordering.Expire(t0 + TimeSpan.FromMilliseconds(500)));
        await Run(ordering.Expire(t0 + TimeSpan.FromSeconds(1)));
        Assert.Equal([1, 2, 3, 5, 6], delivered);
        await Run(ordering.Offer(new MeshLine("x", ""), 1, 4, D(4), t0));
        Assert.Equal([1, 2, 3, 5, 6], delivered);

        // heard first mid-way: waits for the window, in case earlier ones are on their way
        await Run(ordering.Offer(new MeshLine("y", ""), 1, 10, D(10), t0));
        await Run(ordering.Offer(new MeshLine("y", ""), 1, 9, D(9), t0));
        Assert.Equal([1, 2, 3, 5, 6], delivered);
        await Run(ordering.Expire(t0 + TimeSpan.FromSeconds(2)));
        Assert.Equal([1, 2, 3, 5, 6, 9, 10], delivered);

        // the author started again: counting starts over; an older run's message is dropped
        await Run(ordering.Offer(new MeshLine("x", ""), 2, 1, D(100), t0));
        await Run(ordering.Offer(new MeshLine("x", ""), 1, 7, D(-7), t0));
        Assert.Equal([1, 2, 3, 5, 6, 9, 10, 100], delivered);

        // broadcasts and direct messages count apart
        await Run(ordering.Offer(new MeshLine("x", null), 2, 1, D(200), t0));
        Assert.Equal(200, delivered[^1]);

        var summary = ordering.Summary().ToDictionary(x => x.Origin);
        Assert.Equal(new MeshSummaryEntry("x", 2, 1), summary["x"]);
        Assert.Equal(new MeshSummaryEntry("y", 1, 10), summary["y"]);
    }


    static MeshEnvelope Envelope(MeshIdentity author) => new(
        Guid.NewGuid(), MeshKind.Broadcast, MeshFlags.None, author.NodeId, author.PublicKey, 1, 1, null, "Say", null,
        DateTimeOffset.FromUnixTimeMilliseconds(1000), [1, 2, 3], [], 8, 0, 0
    );


    [Fact]
    public void ADirectMessageAfterAGapIsHandedOverLate()
    {
        var ordering = new MeshOrdering(TimeSpan.FromSeconds(1));
        var line = new MeshLine("x", null);
        var t0 = DateTimeOffset.FromUnixTimeSeconds(1000);
        List<Func<Task>> Offer(long sequence, long epoch = 1) => ordering.Offer(line, epoch, sequence, () => Task.CompletedTask, t0);

        Assert.Single(Offer(1));
        Assert.Empty(Offer(4));
        Assert.Single(ordering.Expire(t0 + TimeSpan.FromSeconds(1)));
        // its author was told it arrived - once
        Assert.Single(Offer(2));
        Assert.Empty(Offer(2));
        Assert.Single(Offer(5));
        // not from before the author started again
        Assert.Single(Offer(1, 2));
        Assert.Empty(Offer(3));
        Assert.Empty(ordering.Summary());
    }


    [Fact]
    public void EnvelopesTravelAsBytes()
    {
        using var author = MeshIdentity.Create();
        using var other = MeshIdentity.Create();
        foreach (var envelope in (MeshEnvelope[])
        [
            Envelope(author) with { Signature = [9, 9] },
            Envelope(author) with { Kind = MeshKind.Lane, Method = null, Destination = other.NodeId, Correlation = Guid.NewGuid(), Payload = [], Hops = 3, Attempt = 2 }
        ])
        {
            var bytes = MeshEnvelopeCodec.Encode(envelope);
            var back = MeshEnvelopeCodec.Decode(bytes);
            Assert.Equal(bytes, MeshEnvelopeCodec.Encode(back));
            Assert.Equal(MeshProtocol.SignedBytes(envelope), MeshProtocol.SignedBytes(back));
            Assert.Equal((envelope.Origin, envelope.Ttl, envelope.Hops, envelope.Attempt), (back.Origin, back.Ttl, back.Hops, back.Attempt));

            // cut short or full of nonsense: refused, never anything else
            foreach (var length in Enumerable.Range(0, bytes.Length - envelope.Payload.Length))
                Assert.Throws<HubProtocolException>(() => MeshEnvelopeCodec.Decode(bytes.AsSpan(0, length)));
        }

        var random = new Random(7);
        for (var i = 0; i < 20_000; i++)
        {
            var bytes = new byte[random.Next(300)];
            random.NextBytes(bytes);
            Quietly(() => MeshEnvelopeCodec.Decode(bytes));
            Quietly(() => MeshRequest.Read(bytes));
        }
    }


    static void Quietly(Action decode)
    {
        try
        {
            decode();
        }
        catch (HubProtocolException)
        {
            // what every decoder says of nonsense
        }
    }
}
