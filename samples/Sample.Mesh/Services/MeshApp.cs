using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json.Serialization;
using Shiny.UniversalHubs;

namespace MeshSample.Services;

/// <summary>
/// The name a node goes by - broadcast when it joins and whenever it changes
/// </summary>
public record Profile(string Name, string Platform);

/// <summary>
/// A line in the room, broadcast to every node
/// </summary>
public record Post(string Text);

/// <summary>
/// A private message to one node
/// </summary>
public record Note(string Text);

public record Ping(DateTimeOffset Sent);
public record Pong(string Name, int Neighbors);

[JsonSerializable(typeof(Profile))]
[JsonSerializable(typeof(Post))]
[JsonSerializable(typeof(Note))]
[JsonSerializable(typeof(Ping))]
[JsonSerializable(typeof(Pong))]
public partial class MeshJson : JsonSerializerContext;


/// <summary>One line in the room</summary>
/// <param name="Hops">How many devices it crossed: 1 straight from its author, 0 for this device's own</param>
public record RoomLine(string Author, string Text, int Hops, DateTimeOffset At)
{
    public string Detail => this.Hops switch
    {
        0 => $"you · {this.At.ToLocalTime():t}",
        1 => $"direct · {this.At.ToLocalTime():t}",
        _ => $"{this.Hops - 1} hop{(this.Hops == 2 ? "" : "s")} away · {this.At.ToLocalTime():t}"
    };
}


/// <summary>One thing that happened with one node - a note, a ping, a file, a stream</summary>
public record NodeEvent(string Text, bool Mine, DateTimeOffset At)
{
    public string Time => this.At.ToLocalTime().ToString("T");
}


/// <summary>
/// The app's side of the mesh: it handles every topic (the mesh resolves it from DI as their handler) and keeps what
/// came in for the pages.
/// </summary>
public class MeshApp(IMesh mesh) :
    IMeshHandler<Profile>,
    IMeshHandler<Post>,
    IMeshHandler<Note>,
    IMeshRequestHandler<Ping, Pong>,
    IMeshFileHandler
{
    const int StreamPacketsPerSecond = 20;
    const int StreamSeconds = 5;
    const int StreamPacketSize = 512;

    readonly object gate = new();
    readonly List<RoomLine> room = new();
    readonly Dictionary<string, Profile> profiles = new();
    readonly Dictionary<string, List<NodeEvent>> events = new();
    bool started;

    public IMesh Mesh => mesh;

    /// <summary>
    /// Something changed - a post, a profile, a node event. Raised on whatever thread it happened on.
    /// </summary>
    public event EventHandler? Changed;

    /// <summary>
    /// The node the node page shows
    /// </summary>
    public string? Selected { get; set; }


    public string MyName
    {
        get => Preferences.Get(nameof(this.MyName), DeviceInfo.Current.Name);
        set => Preferences.Set(nameof(this.MyName), value);
    }


    public async Task Start()
    {
        lock (this.gate)
        {
            if (this.started)
                return;
            this.started = true;
        }
        mesh.MediaChannelOpened += this.OnStream;
        await mesh.Start();
        await this.AnnounceMe();
    }


    /// <summary>
    /// Tells every node this one's name. Late comers get it too: broadcasts are kept, and handed to nodes that link up later.
    /// </summary>
    public Task AnnounceMe() => mesh.Broadcast(new Profile(this.MyName, DeviceInfo.Current.Platform.ToString()));


    public string NameOf(string nodeId)
    {
        lock (this.gate)
            return this.profiles.TryGetValue(nodeId, out var p) ? p.Name : nodeId[..6];
    }


    public string? PlatformOf(string nodeId)
    {
        lock (this.gate)
            return this.profiles.TryGetValue(nodeId, out var p) ? p.Platform : null;
    }


    public IReadOnlyList<RoomLine> Room
    {
        get
        {
            lock (this.gate)
                return this.room.ToList();
        }
    }


    public IReadOnlyList<NodeEvent> EventsOf(string nodeId)
    {
        lock (this.gate)
            return this.events.TryGetValue(nodeId, out var list) ? list.ToList() : [];
    }


    // ---------------------------------------------------------------- sending

    public async Task Post(string text)
    {
        await mesh.Broadcast(new Post(text));
        this.AddLine(new RoomLine(this.MyName, text, 0, DateTimeOffset.Now));
    }


    /// <summary>
    /// Returns once the node has it - or throws MeshDeliveryException when it can't be reached in time
    /// </summary>
    public async Task SendNote(string nodeId, string text)
    {
        await mesh.SendTo(nodeId, new Note(text));
        this.AddEvent(nodeId, $"✉️ {text}", true);
    }


    public async Task PingNode(string nodeId)
    {
        var watch = Stopwatch.StartNew();
        var pong = await mesh.Ask<Ping, Pong>(nodeId, new Ping(DateTimeOffset.Now));
        this.AddEvent(nodeId, $"🏓 {pong.Name} answered in {watch.ElapsedMilliseconds} ms - it has {pong.Neighbors} neighbour{(pong.Neighbors == 1 ? "" : "s")}", true);
    }


    public async Task SendFile(string nodeId, FileResult file, IProgress<HubTransferProgress> progress)
    {
        // the mesh reads from a path: copy the picked file somewhere it can
        var path = Path.Combine(FileSystem.CacheDirectory, file.FileName);
        await using (var source = await file.OpenReadAsync())
        await using (var target = File.Create(path))
            await source.CopyToAsync(target);

        try
        {
            var result = await mesh.SendFile(nodeId, path, file.FileName, progress);
            var kb = result.Size / 1024.0;
            var seconds = Math.Max(result.Elapsed.TotalSeconds, 0.001);
            this.AddEvent(nodeId, $"📎 Sent {result.FileName} ({kb:N0} KB in {result.Elapsed.TotalSeconds:N1} s, {kb / seconds:N0} KB/s)", true);
        }
        finally
        {
            File.Delete(path);
        }
    }


    /// <summary>
    /// Opens a media channel and sends numbered packets for a few seconds - the other end counts what arrived. Media is
    /// best effort: nothing is retried, so a busy hop shows up as loss rather than delay.
    /// </summary>
    public async Task Stream(string nodeId)
    {
        var total = StreamPacketsPerSecond * StreamSeconds;
        await using var channel = await mesh.OpenMediaChannel(nodeId);
        var packet = new byte[Math.Min(StreamPacketSize, channel.MaxPacketSize)];
        var interval = TimeSpan.FromSeconds(1.0 / StreamPacketsPerSecond);

        for (var i = 0; i < total; i++)
        {
            BinaryPrimitives.WriteInt32BigEndian(packet, i);
            BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(4), total);
            await channel.Send(packet);
            await Task.Delay(interval);
        }
        this.AddEvent(nodeId, $"📡 Streamed {total} packets of {packet.Length} bytes", true);
    }


    async void OnStream(object? sender, MeshMediaChannelEventArgs args)
    {
        var received = 0;
        var expected = 0;
        try
        {
            await using var channel = args.Channel;
            await foreach (var packet in channel.Receive())
            {
                received++;
                expected = packet.Length >= 8 ? BinaryPrimitives.ReadInt32BigEndian(packet.Span[4..]) : expected;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Stream from {args.NodeId} ended: {ex.Message}");
        }

        var lost = expected == 0 ? "" : $" of {expected} ({100.0 * (expected - received) / expected:N0}% lost)";
        this.AddEvent(args.NodeId, $"📡 Stream ended: {received} packets{lost}", false);
    }


    // ---------------------------------------------------------------- handlers (the mesh calls these)

    public Task OnMessage(MeshMessage<Profile> message, CancellationToken cancellationToken)
    {
        lock (this.gate)
            this.profiles[message.From] = message.Body;
        this.Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }


    public Task OnMessage(MeshMessage<Post> message, CancellationToken cancellationToken)
    {
        this.AddLine(new RoomLine(this.NameOf(message.From), message.Body.Text, message.Hops, message.Sent));
        return Task.CompletedTask;
    }


    public Task OnMessage(MeshMessage<Note> message, CancellationToken cancellationToken)
    {
        this.AddEvent(message.From, $"✉️ {message.Body.Text}", false);
        return Task.CompletedTask;
    }


    public Task<Pong> OnRequest(MeshMessage<Ping> request, CancellationToken cancellationToken)
    {
        this.AddEvent(request.From, "🏓 Pinged you", false);
        return Task.FromResult(new Pong(this.MyName, mesh.Neighbors.Count));
    }


    public ValueTask<bool> Accept(MeshFileOffer offer, CancellationToken cancellationToken)
        => ValueTask.FromResult(offer.Size <= 50 * 1024 * 1024);


    public Task Received(MeshReceivedFile file, CancellationToken cancellationToken)
    {
        this.AddEvent(file.From, $"📎 Received {file.FileName} ({file.Size / 1024.0:N0} KB)", false);
        return Task.CompletedTask;
    }


    // ----------------------------------------------------------------

    void AddLine(RoomLine line)
    {
        lock (this.gate)
            this.room.Add(line);
        this.Changed?.Invoke(this, EventArgs.Empty);
    }


    void AddEvent(string nodeId, string text, bool mine)
    {
        lock (this.gate)
        {
            if (!this.events.TryGetValue(nodeId, out var list))
            {
                list = new();
                this.events[nodeId] = list;
            }
            list.Add(new NodeEvent(text, mine, DateTimeOffset.Now));
        }
        this.Changed?.Invoke(this, EventArgs.Empty);
    }
}
