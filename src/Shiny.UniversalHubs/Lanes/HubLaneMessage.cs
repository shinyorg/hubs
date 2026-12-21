using System.ComponentModel;

namespace Shiny.UniversalHubs;

/// <summary>
/// What a lane message says. Values travel on the wire - never renumber.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public enum HubLaneMessageKind : byte
{
    /// <summary>The lane's next bytes: part of a file, a media packet, stream items</summary>
    Data = 1,

    /// <summary>The receiver takes more. Payload: how many bytes the sender may have sent in all (u64 little endian), then, on a media lane's first, the largest packet it takes (u32)</summary>
    Credit = 2,

    /// <summary>The sender is done. Payload: empty, or a <see cref="PeerError"/> saying why it gave up</summary>
    End = 3,

    /// <summary>The receiver needs nothing more. Payload: empty, or a <see cref="PeerError"/> saying why</summary>
    Stop = 4,

    /// <summary>On a new link after a drop. From the receiver: how many bytes it has, then how many the sender may have sent in all (both u64 little endian). From the sender, empty: it asks.</summary>
    Resume = 5,

    /// <summary>A call that outlives the link, with the lane as its id. Payload: the method's name (varint length, UTF-8) and its arguments - or empty after a drop, to ask what became of it</summary>
    Call = 6,

    /// <summary>How a <see cref="Call"/> ended. Payload: 1 and the result, or 0 and a <see cref="PeerError"/>. The caller answers with <see cref="Stop"/>.</summary>
    Reply = 7
}


/// <summary>
/// Which messages a lane message may wait behind, for a transport that can choose
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public enum HubLaneClass : byte
{
    /// <summary>Credit and such: small, and a sender waits for it</summary>
    Control,

    /// <summary>Live media: ahead of what can wait, and not worth queueing on a link that is behind</summary>
    Live,

    /// <summary>In turn with the hub's own messages</summary>
    Ordered,

    /// <summary>A file: whatever room is left</summary>
    Bulk
}


/// <summary>
/// One message of a lane. Lanes carry what doesn't fit in a call's arguments - files, media and streams - beside the calls,
/// by number: the client's are odd, the host's even. A transport only passes these on; the hub core runs the lanes.
/// </summary>
/// <param name="Lane">The lane's number</param>
/// <param name="Payload">See <see cref="HubLaneMessageKind"/></param>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly record struct HubLaneMessage(HubLaneMessageKind Kind, uint Lane, ReadOnlyMemory<byte> Payload)
{
    /// <summary>
    /// For the sending transport only - never on the wire
    /// </summary>
    public HubLaneClass Class { get; init; }
}


/// <summary>
/// What suits a transport that carries lanes
/// </summary>
/// <param name="ChunkSize">The largest piece of a file to send at once</param>
/// <param name="Window">How many bytes of a lane may be under way or waiting to be read. A fast link with a long round trip needs more.</param>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record HubLaneSettings(int ChunkSize, int Window)
{
    internal static HubLaneSettings Default { get; } = new(16 * 1024, 128 * 1024);
}


/// <summary>
/// What the hub allows its clients on lanes. The client has no such limits: it reads what it asked for.
/// </summary>
internal sealed record HubLaneLimits(long? MaxFileSize, int MaxPacketSize, int MaxMedia)
{
    public const int DefaultMaxPacketSize = 64 * 1024;
    public const int DefaultMaxMedia = 4;
    public const long DefaultMaxFileSize = 100 * 1024 * 1024;

    /// <summary>
    /// Lanes of any kind one connection may have open - each holds memory
    /// </summary>
    public const int MaxOpen = 64;

    public static HubLaneLimits None { get; } = new(null, 1024 * 1024, MaxOpen);
}
