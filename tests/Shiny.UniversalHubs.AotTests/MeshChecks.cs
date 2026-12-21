using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Shiny.UniversalHubs.Tests;

namespace Shiny.UniversalHubs.AotTests;

public record Chat(string Text);
public record Answer(string Text);

[JsonSerializable(typeof(Chat))]
[JsonSerializable(typeof(Answer))]
[JsonSerializable(typeof(string))]
partial class MeshJson : JsonSerializerContext;


[MeshContract]
public interface ITalk
{
    Task Post(Chat chat);
    [MeshDirect] Task Note(Chat chat);
    [MeshBroadcast(MaxHops = 3, CatchUp = false)] Task Typing();
    Task<Answer> Ask(string text);
    Task Photo(HubFile photo);
    Task<HubFile> Fetch();
    Task Listen(HubMedia media);
}


public sealed class Inbox
{
    public ConcurrentQueue<string> Texts { get; } = new();
    public long FileBytes;
    public int Packets;
}


public sealed class TalkNode(Inbox inbox) : MeshNode<ITalk>
{
    public Task Post(Chat chat) => this.Heard(chat.Text);
    public Task Note(Chat chat) => this.Heard(chat.Text);
    public Task Typing() => this.Heard("typing");
    public Task<Answer> Ask(string text) => Task.FromResult(new Answer(text.ToUpperInvariant()));
    public Task<HubFile> Fetch() => Task.FromResult(HubFile.FromStream(new MemoryStream(new byte[50_000]), "fetched.bin", 50_000));

    public async Task Photo(HubFile photo)
    {
        using var bytes = new MemoryStream();
        await using (var stream = photo.OpenRead())
            await stream.CopyToAsync(bytes);
        Interlocked.Add(ref inbox.FileBytes, bytes.Length);
    }

    public async Task Listen(HubMedia media)
    {
        await foreach (var _ in media.Receive())
            Interlocked.Increment(ref inbox.Packets);
    }

    Task Heard(string text)
    {
        inbox.Texts.Enqueue(text);
        return Task.CompletedTask;
    }
}


/// <summary>
/// Three nodes in a line, so everything between the ends crosses the one in the middle
/// </summary>
static class MeshChecks
{
    public static async Task<int> Run()
    {
        Json.AddContext(MeshJson.Default);
        var air = new FakeMeshAir();
        air.InRange("A", "B");
        air.InRange("B", "C");
        ServiceProvider[] nodes = [Node(air, "A"), Node(air, "B"), Node(air, "C")];
        var meshes = nodes.Select(x => x.GetRequiredService<IMesh>()).ToArray();
        var last = nodes[2].GetRequiredService<Inbox>();
        var failed = 0;

        foreach (var mesh in meshes)
            await mesh.Start();
        var all = meshes[0].All<ITalk>();
        var far = meshes[0].Node<ITalk>(meshes[2].NodeId);

        failed += await Check("Mesh links", () => Until(() => meshes[1].Neighbors.Count == 2));
        failed += await Check("Mesh broadcast", async () =>
        {
            await all.Post(new Chat("hello"));
            await all.Typing();
            await Until(() => last.Texts.Contains("hello") && last.Texts.Contains("typing"));
        });
        failed += await Check("Mesh message to one node, encrypted", async () =>
        {
            await far.Note(new Chat("just you"));
            await Until(() => last.Texts.Contains("just you"));
        });
        failed += await Check("Mesh call", async () =>
        {
            var answer = await far.Ask("shout");
            if (answer.Text != "SHOUT")
                throw new InvalidOperationException($"answered {answer.Text}");
        });
        failed += await Check("Mesh files", async () =>
        {
            await far.Photo(HubFile.FromStream(new MemoryStream(new byte[100_000]), "photo.bin", 100_000));
            if (last.FileBytes != 100_000)
                throw new InvalidOperationException($"{last.FileBytes} bytes arrived");

            await using var fetched = await far.Fetch();
            using var bytes = new MemoryStream();
            await using (var stream = fetched.OpenRead())
                await stream.CopyToAsync(bytes);
            if (bytes.Length != 50_000)
                throw new InvalidOperationException($"{bytes.Length} bytes came back");
        });
        failed += await Check("Mesh media", async () =>
        {
            var media = new HubMedia(HubMediaMode.Reliable);
            var call = far.Listen(media);
            for (var i = 0; i < 50; i++)
                await media.Send(new byte[200]);
            await media.DisposeAsync();
            await call;
            if (last.Packets != 50)
                throw new InvalidOperationException($"{last.Packets} packets arrived");
        });

        foreach (var mesh in meshes)
            await mesh.Stop();
        foreach (var node in nodes)
            await node.DisposeAsync();
        return failed;
    }


    static ServiceProvider Node(FakeMeshAir air, string name) => new ServiceCollection()
        .AddLogging()
        .AddSingleton<Inbox>()
        .AddSingleton(air.Device(name))
        .AddUniversalServer(server => server
            .Mesh<ITalk, TalkNode>("aotmesh", mesh => mesh
                .UseMultipeer(displayName: name)
                .Identity(MeshIdentity.Create())))
        .BuildServiceProvider();


    static async Task<int> Check(string name, Func<Task> check)
    {
        try
        {
            await check();
            return Report.Check(name, true);
        }
        catch (Exception ex)
        {
            return Report.Check(name, false, ex.Message, ex.StackTrace);
        }
    }


    static async Task Until(Func<bool> condition)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!condition())
            await Task.Delay(20, cts.Token);
    }
}
