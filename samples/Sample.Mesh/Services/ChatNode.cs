using System.Text.Json.Serialization;
using Shiny.UniversalHubs;

namespace MeshSample.Services;

/// <summary>
/// What phones in the mesh can call on each other
/// </summary>
[MeshContract]
public interface IChat
{
    /// <summary>
    /// The name a node goes by - sent to everyone when it joins and whenever it changes. Late comers get it too.
    /// </summary>
    Task Introduce(Profile profile);

    /// <summary>
    /// A line in the room
    /// </summary>
    Task Post(string text);

    /// <summary>
    /// Someone is typing - of no interest to a phone that turns up later
    /// </summary>
    [MeshBroadcast(CatchUp = false)]
    Task Typing();

    /// <summary>
    /// A private message: to one node only, and encrypted for it
    /// </summary>
    [MeshDirect]
    Task Note(string text);

    Task<Pong> Ping();
    Task SendFile(HubFile file);

    /// <summary>
    /// A stream of numbered packets, best effort. Answers with how many arrived once it ends.
    /// </summary>
    Task<int> Stream(HubMedia media, int packets);
}

public record Profile(string Name, string Platform);
public record Pong(string Name, int Neighbors);

[JsonSerializable(typeof(Profile))]
[JsonSerializable(typeof(Pong))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
public partial class MeshJson : JsonSerializerContext;


/// <summary>
/// What this phone does when another one calls. There is a new one for each call, so what has to last is in <see cref="MeshApp"/>.
/// </summary>
public class ChatNode(MeshApp app) : MeshNode<IChat>
{
    public Task Introduce(Profile profile)
    {
        app.Met(this.Context.NodeId, profile);
        return Task.CompletedTask;
    }


    public Task Post(string text)
    {
        app.AddLine(new RoomLine(app.NameOf(this.Context.NodeId), text, this.Context.Hops, this.Context.Sent));
        return Task.CompletedTask;
    }


    public Task Typing()
    {
        app.SomeoneTypes(this.Context.NodeId);
        return Task.CompletedTask;
    }


    public Task Note(string text)
    {
        app.AddEvent(this.Context.NodeId, $"✉️ {text}", false);
        return Task.CompletedTask;
    }


    public Task<Pong> Ping()
    {
        app.AddEvent(this.Context.NodeId, "🏓 Pinged you", false);
        return Task.FromResult(new Pong(app.MyName, this.Mesh.Neighbors.Count));
    }


    public async Task SendFile(HubFile file)
    {
        // the name comes from another phone: only its last part is taken
        var name = Path.GetFileName(file.Name);
        await file.SaveTo(Path.Combine(app.ReceivedFolder, name));
        app.AddEvent(this.Context.NodeId, $"📎 Received {name} ({file.Length / 1024.0:N0} KB)", false);
    }


    public async Task<int> Stream(HubMedia media, int packets)
    {
        var received = 0;
        await foreach (var _ in media.Receive())
            received++;

        app.AddEvent(this.Context.NodeId, $"📡 Stream ended: {received} of {packets} packets", false);
        return received;
    }
}
