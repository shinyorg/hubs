using System.Buffers.Binary;
using System.Diagnostics;
using Shiny.UniversalHubs;

namespace MeshSample.Services;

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
/// What this phone knows and does in the mesh: what came in (<see cref="ChatNode"/> puts it here) and the calls the pages make
/// </summary>
public class MeshApp(IMesh mesh)
{
    const int StreamPacketsPerSecond = 20;
    const int StreamSeconds = 5;
    const int StreamPacketSize = 512;

    readonly object gate = new();
    readonly List<RoomLine> room = new();
    readonly Dictionary<string, Profile> profiles = new();
    readonly Dictionary<string, List<NodeEvent>> events = new();
    bool started;
    DateTimeOffset typedAt;
    (string NodeId, DateTimeOffset At)? typing;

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
        await mesh.Start();
        await this.AnnounceMe();
    }


    /// <summary>
    /// Tells every node this one's name. Late comers get it too: broadcasts are kept, and handed to nodes that link up later.
    /// </summary>
    public Task AnnounceMe() => mesh.All<IChat>().Introduce(new Profile(this.MyName, DeviceInfo.Current.Platform.ToString()));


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
        await mesh.All<IChat>().Post(text);
        this.AddLine(new RoomLine(this.MyName, text, 0, DateTimeOffset.Now));
    }


    /// <summary>
    /// Returns once the node has it - or throws MeshDeliveryException when it can't be reached in time
    /// </summary>
    public async Task SendNote(string nodeId, string text)
    {
        await mesh.Node<IChat>(nodeId).Note(text);
        this.AddEvent(nodeId, $"✉️ {text}", true);
    }


    public async Task PingNode(string nodeId)
    {
        var watch = Stopwatch.StartNew();
        var pong = await mesh.Node<IChat>(nodeId).Ping();
        this.AddEvent(nodeId, $"🏓 {pong.Name} answered in {watch.ElapsedMilliseconds} ms - it has {pong.Neighbors} neighbour{(pong.Neighbors == 1 ? "" : "s")}", true);
    }


    public async Task SendFile(string nodeId, FileResult picked, Action<HubTransferProgress> progress)
    {
        await using var source = await picked.OpenReadAsync();
        var file = HubFile.FromStream(source, picked.FileName, source.CanSeek ? source.Length : null);
        var sent = 0L;
        file.Progress += (_, p) =>
        {
            sent = p.BytesTransferred;
            progress(p);
        };

        // done once the other phone's method is, so once it has saved the file
        var watch = Stopwatch.StartNew();
        await mesh.Node<IChat>(nodeId).SendFile(file);
        var kb = sent / 1024.0;
        var seconds = Math.Max(watch.Elapsed.TotalSeconds, 0.001);
        this.AddEvent(nodeId, $"📎 Sent {picked.FileName} ({kb:N0} KB in {seconds:N1} s, {kb / seconds:N0} KB/s)", true);
    }


    /// <summary>
    /// Sends numbered packets for a few seconds, and hears how many arrived. Live media is best effort: nothing is retried, so
    /// a busy hop shows up as loss rather than delay.
    /// </summary>
    public async Task Stream(string nodeId)
    {
        var total = StreamPacketsPerSecond * StreamSeconds;
        var media = new HubMedia(maxPacketSize: StreamPacketSize);
        var call = mesh.Node<IChat>(nodeId).Stream(media, total);
        var interval = TimeSpan.FromSeconds(1.0 / StreamPacketsPerSecond);

        await using (media)
        {
            for (var i = 0; i < total && !call.IsCompleted; i++)
            {
                var packet = new byte[StreamPacketSize];
                BinaryPrimitives.WriteInt32BigEndian(packet, i);
                await media.Send(packet);
                await Task.Delay(interval);
            }
        }
        var arrived = await call;
        this.AddEvent(nodeId, $"📡 Streamed {total} packets of {StreamPacketSize} bytes, {arrived} arrived", true);
    }


    /// <summary>
    /// Tells everyone, but not at every key
    /// </summary>
    public async Task IAmTyping()
    {
        var now = DateTimeOffset.UtcNow;
        if (mesh.IsRunning && now - this.typedAt > TimeSpan.FromSeconds(2))
        {
            this.typedAt = now;
            await mesh.All<IChat>().Typing();
        }
    }


    // ---------------------------------------------------------------- what came in

    public string ReceivedFolder => Directory.CreateDirectory(Path.Combine(FileSystem.AppDataDirectory, "received")).FullName;

    /// <summary>
    /// Who typed within the last few seconds
    /// </summary>
    public string? Typist
    {
        get
        {
            lock (this.gate)
                return this.typing is { } x && DateTimeOffset.UtcNow - x.At < TimeSpan.FromSeconds(4) ? this.NameOf(x.NodeId) : null;
        }
    }


    public void SomeoneTypes(string nodeId)
    {
        lock (this.gate)
            this.typing = (nodeId, DateTimeOffset.UtcNow);
        this.Changed?.Invoke(this, EventArgs.Empty);
    }


    public void Met(string nodeId, Profile profile)
    {
        lock (this.gate)
            this.profiles[nodeId] = profile;
        this.Changed?.Invoke(this, EventArgs.Empty);
    }


    public void AddLine(RoomLine line)
    {
        lock (this.gate)
        {
            this.room.Add(line);
            this.typing = null;
        }
        this.Changed?.Invoke(this, EventArgs.Empty);
    }


    public void AddEvent(string nodeId, string text, bool mine)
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
