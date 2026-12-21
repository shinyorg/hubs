using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs;

/// <summary>
/// The host's rooms for group calls: everyone in a room hears everyone else. In the container of every
/// <c>AddUniversalServer</c>.
/// <code>
/// public class ChatHub(IHubMediaRooms rooms) : UniversalHub&lt;IChatHub&gt;
/// {
///     public Task&lt;HubMedia&gt; JoinCall(string callId)
///         => Task.FromResult(rooms.Get(callId).Join(this.Context.ConnectionId));
/// }
/// </code>
/// </summary>
public interface IHubMediaRooms
{
    /// <summary>
    /// The room with this name - made when somebody joins it, and gone once the last one leaves
    /// </summary>
    HubMediaRoom Get(string name);
}


/// <summary>
/// Everyone in one call. What a member sends goes to all the others, and says who it is from
/// (<see cref="HubMediaPacket.From"/>).
/// </summary>
public sealed class HubMediaRoom
{
    readonly HubMediaRooms rooms;

    internal HubMediaRoom(HubMediaRooms rooms, string name)
    {
        this.rooms = rooms;
        this.Name = name;
    }


    public string Name { get; }

    /// <summary>
    /// Who is in it now
    /// </summary>
    public IReadOnlyCollection<string> Members => this.rooms.Members(this.Name);


    /// <summary>
    /// A place in the room, to return from a hub method. The member leaves when either side closes it. Joining again under
    /// the same id takes the earlier place.
    /// </summary>
    /// <param name="memberId">Who the others see it is from, eg. <c>Context.ConnectionId</c>. Not longer than 256 characters.</param>
    /// <param name="mode">Live: a member that can't keep up only loses its own packets. Reliable: it is let go once too much waits for it, so it never holds up the others.</param>
    /// <param name="maxPacketSize">The largest packet, when it should be less than the hub allows</param>
    public HubMedia Join(string memberId, HubMediaMode mode = HubMediaMode.Live, int? maxPacketSize = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(memberId);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(memberId.Length, 256);
        var media = new HubMedia(mode, maxPacketSize);
        this.rooms.Join(this.Name, memberId, media);
        return media;
    }
}


internal sealed class HubMediaRooms(ILogger<HubMediaRooms>? logger = null) : IHubMediaRooms
{
    readonly object gate = new();
    // replaced whole on every change: each packet goes through it without a lock
    readonly ConcurrentDictionary<string, Dictionary<string, HubMedia>> rooms = new(StringComparer.Ordinal);


    public HubMediaRoom Get(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return new HubMediaRoom(this, name);
    }


    public int Count => this.rooms.Count;

    public IReadOnlyCollection<string> Members(string room) => this.rooms.TryGetValue(room, out var members) ? members.Keys : [];


    public void Join(string room, string memberId, HubMedia media)
    {
        HubMedia? earlier;
        lock (this.gate)
        {
            var members = this.rooms.TryGetValue(room, out var known) ? new Dictionary<string, HubMedia>(known) : new();
            members.TryGetValue(memberId, out earlier);
            members[memberId] = media;
            this.rooms[room] = members;
        }
        if (earlier != null)
            _ = earlier.DisposeAsync().AsTask();
        _ = Task.Run(() => this.Serve(room, memberId, media));
        _ = DropUnopened(media);
    }


    // the method that joined may have failed before it returned the media
    static async Task DropUnopened(HubMedia media)
    {
        await Task.WhenAny(media.Completion, Task.Delay(TimeSpan.FromSeconds(60))).ConfigureAwait(false);
        if (!media.IsOpen)
            await media.DisposeAsync().ConfigureAwait(false);
    }


    async Task Serve(string room, string memberId, HubMedia media)
    {
        try
        {
            await foreach (var packet in media.Receive().ConfigureAwait(false))
            {
                var others = this.rooms.TryGetValue(room, out var members) ? members : [];
                foreach (var other in others.Where(x => !ReferenceEquals(x.Value, media)))
                    this.Pass(memberId, packet.Data, other.Value);
            }
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "{Member} left {Room}", memberId, room);
        }
        finally
        {
            this.Leave(room, memberId, media);
            await media.DisposeAsync().ConfigureAwait(false);
        }
    }


    void Pass(string from, ReadOnlyMemory<byte> packet, HubMedia to)
    {
        // smaller than the sender's: this one can't take it
        if (packet.Length > to.MaxPacketSize)
            return;

        if (!to.TrySend(from, packet))
            _ = to.DisposeAsync().AsTask();
    }


    void Leave(string room, string memberId, HubMedia media)
    {
        lock (this.gate)
        {
            if (!this.rooms.TryGetValue(room, out var known) || !known.TryGetValue(memberId, out var current) || !ReferenceEquals(current, media))
                return;

            var members = new Dictionary<string, HubMedia>(known);
            members.Remove(memberId);
            if (members.Count == 0)
                this.rooms.TryRemove(room, out _);
            else
                this.rooms[room] = members;
        }
    }
}
