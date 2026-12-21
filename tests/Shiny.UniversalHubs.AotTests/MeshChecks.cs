using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Shiny.UniversalHubs.Tests;

namespace Shiny.UniversalHubs.AotTests;

public record Chat(string Text);
public record Ask(string Text);
public record Answer(string Text);

[JsonSerializable(typeof(Chat))]
[JsonSerializable(typeof(Ask))]
[JsonSerializable(typeof(Answer))]
partial class MeshJson : JsonSerializerContext;


sealed class Inbox : IMeshHandler<Chat>, IMeshRequestHandler<Ask, Answer>, IMeshFileHandler
{
    public ConcurrentQueue<string> Texts { get; } = new();
    public ConcurrentQueue<MeshReceivedFile> Files { get; } = new();

    public Task OnMessage(MeshMessage<Chat> message, CancellationToken cancellationToken)
    {
        this.Texts.Enqueue(message.Body.Text);
        return Task.CompletedTask;
    }

    public Task<Answer> OnRequest(MeshMessage<Ask> request, CancellationToken cancellationToken)
        => Task.FromResult(new Answer(request.Body.Text.ToUpperInvariant()));

    public ValueTask<bool> Accept(MeshFileOffer offer, CancellationToken cancellationToken) => ValueTask.FromResult(true);

    public Task Received(MeshReceivedFile file, CancellationToken cancellationToken)
    {
        this.Files.Enqueue(file);
        return Task.CompletedTask;
    }
}


/// <summary>
/// Three nodes in a line, so everything between the ends crosses the one in the middle
/// </summary>
static class MeshChecks
{
    const string ServiceType = "aot-mc";

    public static async Task<int> Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "universalhubs-aot-mesh", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var air = new FakeMeshAir();
        air.InRange("A", "B");
        air.InRange("B", "C");
        ServiceProvider[] nodes = [Node(air, "A", root), Node(air, "B", root), Node(air, "C", root)];
        var meshes = nodes.Select(x => x.GetRequiredService<IMesh>()).ToArray();
        var last = nodes[2].GetRequiredService<Inbox>();
        var lastId = meshes[2].NodeId;
        var failed = 0;

        foreach (var mesh in meshes)
            await mesh.Start();

        failed += await Check("Mesh links", () => Until(() => meshes[1].Neighbors.Count == 2));
        failed += await Check("Mesh broadcast", async () =>
        {
            await meshes[0].Broadcast(new Chat("hello"));
            await Until(() => last.Texts.Contains("hello"));
        });
        failed += await Check("Mesh direct", async () =>
        {
            await meshes[0].SendTo(lastId, new Chat("just you"));
            await Until(() => last.Texts.Contains("just you"));
        });
        failed += await Check("Mesh request", async () =>
        {
            var answer = await meshes[0].Ask<Ask, Answer>(lastId, new Ask("shout"));
            if (answer.Text != "SHOUT")
                throw new InvalidOperationException($"answered {answer.Text}");
        });
        failed += await Check("Mesh file", async () =>
        {
            var path = Path.Combine(root, "photo.bin");
            await File.WriteAllBytesAsync(path, new byte[100_000]);
            await meshes[0].SendFile(lastId, path);
            await Until(() => last.Files.Any(x => x.Size == 100_000));
        });
        failed += await Check("Mesh media", async () =>
        {
            var arrived = 0;
            meshes[2].MediaChannelOpened += async (_, e) =>
            {
                await foreach (var packet in e.Channel.Receive())
                    Interlocked.Increment(ref arrived);
            };
            await using var channel = await meshes[0].OpenMediaChannel(lastId);
            await channel.Send(new byte[200]);
            await Until(() => Volatile.Read(ref arrived) == 1);
        });

        foreach (var mesh in meshes)
            await mesh.Stop();
        foreach (var node in nodes)
            await node.DisposeAsync();
        Directory.Delete(root, true);
        return failed;
    }


    static ServiceProvider Node(FakeMeshAir air, string name, string root) => new ServiceCollection()
        .AddLogging()
        .AddSingleton(air.Device(name))
        .AddUniversalServer(server => server
            .Multipeer(ServiceType, o => o.DisplayName = name)
            .Mesh("aotmesh", MeshIdentity.Create(), mesh => mesh
                .Hub(h => h.UseMultipeer())
                .Links(o => o.UseMultipeer(ServiceType, mc => mc.DisplayName = name))
                .Topic<Chat, Inbox>("chat", MeshJson.Default.Chat)
                .Request<Ask, Answer, Inbox>("ask", MeshJson.Default.Ask, MeshJson.Default.Answer)
                .Files<Inbox>(Path.Combine(root, name))
                .MediaChannels()))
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
