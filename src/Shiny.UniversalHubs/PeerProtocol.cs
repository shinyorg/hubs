using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Shiny.UniversalHubs;

/// <summary>
/// The hub session shared by HTTP (one WebSocket per hub connection), Multipeer and Nearby (one radio session or channel
/// per hub connection), carrying reliable, ordered messages:
/// <code>
/// [1]       protocol version
/// [1]       kind - with the high bit set, the payload is compressed (<see cref="PeerHandshakeReply.CompressFrom"/>)
/// [varint]  message id - correlates replies, stream items and cancels with their call, 0 when there is none
/// [varint]  0 no name; even: twice the length of the name that follows; odd: the name's number * 2 + 1
/// [...]     name (UTF-8): the hub's name (handshake, resume), method or event
/// [...]     payload: hub arguments and results exactly as IHubSerializer wrote them, or a control record as JSON
/// </code>
/// The host numbers its hub's methods and events in the handshake reply (<see cref="PeerHandshakeReply.Names"/>), from 1.
/// Names are what a contract is matched by: a name without a number is sent as text.
/// Values are never re-framed, so any IHubSerializer works. Files travel as the link's own file transfers (radio resources,
/// or chunks on the WebSocket), named <see cref="FileResourcePrefix"/> + the request's message id.
/// </summary>
public static class PeerProtocol
{
    /// <summary>
    /// Bumped on a breaking change to anything here. The host refuses a handshake from another version, and each radio
    /// advertises it so clients skip hosts they can't talk to.
    /// </summary>
    public const int Version = 3;

    /// <summary>
    /// File transfers are named with the file request's message id
    /// </summary>
    public const string FileResourcePrefix = "hubfile-";

    // the smallest message: version, kind, id 0, no name
    const int MinSize = 4;


    internal static byte[] Encode(PeerMessageKind kind, uint id, string? name, ReadOnlySpan<byte> payload)
    {
        var header = new PeerSend(kind, id, name, default);
        var size = Measure(header);
        var message = new byte[size + payload.Length];
        Write(header, message);
        payload.CopyTo(message.AsSpan(size));
        return message;
    }


    internal static byte[] Encode(in PeerSend message)
    {
        var bytes = new byte[Measure(message)];
        Write(message, bytes);
        return bytes;
    }


    /// <summary>
    /// The size of a message once written
    /// </summary>
    internal static int Measure(in PeerSend message)
    {
        var name = 0;
        if (message.Number == 0 && message.Name != null)
        {
            name = Encoding.UTF8.GetByteCount(message.Name);
            if (name > byte.MaxValue)
                throw new ArgumentException($"'{message.Name}' is longer than {byte.MaxValue} UTF-8 bytes");
        }
        return 2 + VarInt.Size(message.Id) + VarInt.Size(NameTag(message.Number, name)) + name + message.Payload.Length;
    }


    /// <summary>
    /// Writes a message into <paramref name="output"/>, which holds at least <see cref="Measure"/> bytes
    /// </summary>
    internal static void Write(in PeerSend message, Span<byte> output)
    {
        output[0] = Version;
        output[1] = (byte)((byte)message.Kind | (message.Packed ? PackedFlag : 0));
        var at = 2 + VarInt.Write(output[2..], message.Id);
        var name = message.Number == 0 && message.Name != null ? Encoding.UTF8.GetByteCount(message.Name) : 0;
        at += VarInt.Write(output[at..], NameTag(message.Number, name));
        if (name > 0)
            at += Encoding.UTF8.GetBytes(message.Name, output[at..]);
        message.Payload.Span.CopyTo(output[at..]);
    }


    // over the kind, whose values stay below it
    const byte PackedFlag = 0x80;


    /// <summary>
    /// <paramref name="message"/> with its payload compressed, when it is a call, result or push that gets smaller
    /// </summary>
    internal static PeerSend Pack(in PeerSend message, int? minSize)
    {
        var packed = minSize != null && IsPackable(message.Kind) ? HubCompression.Pack(message.Payload, minSize, message.Kind == PeerMessageKind.Push) : null;
        return packed == null ? message : message with { Payload = packed, Packed = true };
    }


    static bool IsPackable(PeerMessageKind kind) => kind
        is PeerMessageKind.Invoke or PeerMessageKind.Send or PeerMessageKind.Stream
        or PeerMessageKind.Completion or PeerMessageKind.StreamItem or PeerMessageKind.Push
        or PeerMessageKind.ClientCall or PeerMessageKind.ClientCallResult;


    // 0x70 + HubLaneMessageKind
    const byte LaneKinds = 0x70;

    internal static PeerSend ToSend(in HubLaneMessage message)
        => new((PeerMessageKind)(LaneKinds + (byte)message.Kind), message.Lane, null, message.Payload) { Lane = message.Class };


    /// <summary>
    /// The lane message in <paramref name="message"/> - false when it is something else
    /// </summary>
    internal static bool TryReadLane(in PeerMessage message, out HubLaneMessage lane)
    {
        var isLane = message.Kind is >= PeerMessageKind.LaneData and <= PeerMessageKind.LaneReply;
        lane = isLane ? new HubLaneMessage((HubLaneMessageKind)((byte)message.Kind - LaneKinds), message.Id, message.Payload) : default;
        return isLane;
    }


    static uint NameTag(int number, int length) => number > 0 ? (uint)number * 2 + 1 : (uint)length * 2;


    internal static byte[] Encode<T>(PeerMessageKind kind, uint id, string? name, T value, JsonTypeInfo<T> type)
        => Encode(kind, id, name, JsonSerializer.SerializeToUtf8Bytes(value, type));


    /// <param name="names">What the host numbered, from 1 - null before the handshake is done</param>
    /// <param name="maxUnpacked">The largest compressed payload taken, unpacked - 0 when the two sides didn't agree on compression</param>
    internal static PeerMessage Decode(ReadOnlyMemory<byte> message, IReadOnlyList<string>? names = null, int maxUnpacked = 0)
    {
        var span = message.Span;
        if (span.Length > 0 && span[0] != Version)
            throw new HubProtocolException($"Unsupported peer-link protocol version {span[0]}");
        if (span.Length < MinSize)
            throw new HubProtocolException($"Peer-link message is too short ({span.Length} bytes)");

        var at = 2;
        if (!VarInt.TryRead(span, ref at, out var id) || !VarInt.TryRead(span, ref at, out var tag))
            throw new HubProtocolException("Peer-link message has an unreadable header");

        string? name = null;
        if ((tag & 1) == 1)
        {
            var number = tag >> 1;
            if (names == null || number == 0 || number > names.Count)
                throw new HubProtocolException($"Peer-link message has an unknown name ({number})");

            name = names[(int)number - 1];
        }
        else if (tag > 0)
        {
            var length = tag >> 1;
            if (length > span.Length - at)
                throw new HubProtocolException("Peer-link message is shorter than its name");

            name = Encoding.UTF8.GetString(span.Slice(at, (int)length));
            at += (int)length;
        }
        var kind = (PeerMessageKind)(span[1] & ~PackedFlag);
        var payload = message[at..];
        if ((span[1] & PackedFlag) != 0)
        {
            if (maxUnpacked == 0 || !IsPackable(kind))
                throw new HubProtocolException($"Peer-link message ({kind}) must not be compressed");

            payload = HubCompression.Unpack(payload, maxUnpacked);
        }
        return new PeerMessage(kind, id, name, payload);
    }


    internal static T Read<T>(this PeerMessage message, JsonTypeInfo<T> type)
        => JsonSerializer.Deserialize(message.Payload.Span, type) ?? throw new HubProtocolException($"{message.Kind} has no body");

    internal static string FileResourceName(uint id) => FileResourcePrefix + id;

    internal static uint? ReadFileResourceId(string resourceName)
        => resourceName.StartsWith(FileResourcePrefix, StringComparison.Ordinal) && UInt32.TryParse(resourceName.AsSpan(FileResourcePrefix.Length), out var id) ? id : null;
}


/// <summary>
/// What a peer-link message is. Values travel on the wire - never renumber.
/// </summary>
public enum PeerMessageKind : byte
{
    // client -> host
    Handshake = 0x01,           // name = characteristic UUID, payload = HubHandshake
    Invoke = 0x10,              // name = method, payload = arguments
    Stream = 0x11,              // name = method, payload = arguments
    Cancel = 0x12,              // id = the call to cancel
    Rename = 0x13,              // payload = PeerRename
    Resume = 0x14,              // name = characteristic UUID, payload = PeerResume - a dropped client back on a new session; answered with a HandshakeReply
    FileRequest = 0x50,         // payload = PeerFileRequest
    MediaOpen = 0x60,
    Ping = 0x15,                // a latency probe, empty; answered with a Pong of the same id - only to a host whose reply says Ping
    ClientCallResult = 0x16,    // the answer to a ClientCall - id = the call's, payload = the result (empty for Task)
    ClientCallError = 0x17,     // the client's handler failed - id = the call's, payload = PeerError
    Send = 0x18,                // a one-way call: name = method, payload = arguments - never answered, not even with an error

    // both ways, on a link of paired devices: everything goes in these (SecureLink)
    Secure = 0x04,

    ResumeProof = 0x19,         // the signature over a ResumeChallenge - id = the Resume's; answered with a HandshakeReply

    // host -> client
    ResumeChallenge = 0x03,     // instead of a reply to a Resume: what to sign, id = the Resume's - only when the handshake had a ResumeKey
    HandshakeReply = 0x02,      // payload = PeerHandshakeReply
    Completion = 0x20,          // payload = the result, empty for Task
    StreamItem = 0x21,          // payload = the item
    StreamEnd = 0x22,
    Error = 0x23,               // payload = PeerError
    Push = 0x30,                // name = event, payload = arguments
    HostRenamed = 0x31,         // payload = PeerRename
    ClientCall = 0x32,          // name = the call, payload = arguments - only to a client whose handshake says ClientCalls
    ClientCallCancel = 0x33,    // id = the ClientCall the host stopped waiting for
    FileReply = 0x51,           // payload = PeerFileReply - id = the request's
    FileDone = 0x52,            // payload = PeerFileDone - id = the request's
    MediaOpened = 0x61,
    Pong = 0x24,                // the answer to a Ping, payload = the host's clock (i64 little endian, microseconds)

    // both ways
    Disconnect = 0x40,          // payload = HubHangUp. Host: the hub ended the session. Client: it is leaving.
    MediaPacket = 0x62,         // payload = one packet
    MediaClose = 0x63,

    // both ways: files, media and streams of the contract - id = the lane, payload as HubLaneMessageKind says
    LaneData = 0x71,
    LaneCredit = 0x72,
    LaneEnd = 0x73,
    LaneStop = 0x74,
    LaneResume = 0x75,
    LaneCall = 0x76,            // client -> host
    LaneReply = 0x77            // host -> client
}


internal readonly record struct PeerMessage(PeerMessageKind Kind, uint Id, string? Name, ReadOnlyMemory<byte> Payload);


/// <summary>
/// The host's answer to a handshake
/// </summary>
/// <param name="Accepted">Whether the client may use the hub</param>
/// <param name="Reason">Why it was refused</param>
/// <param name="HostName">The host's name - the same local name it advertises over BLE</param>
/// <param name="HostId">Identifies the host across transports</param>
/// <param name="Files">Whether the host serves file transfers</param>
/// <param name="MediaMaxPacketSize">The largest media packet, null when the host has no media channels</param>
/// <param name="ResumeToken">Secret proof of this connection, sent back in a <see cref="PeerResume"/> after the session drops. Null when the host won't hold the client (it doesn't hold dropped clients, or the client didn't say it could resume). Absent from hosts older than peer-link resume.</param>
/// <param name="ResumeWindowSeconds">How long the host holds a dropped client</param>
public sealed record PeerHandshakeReply(bool Accepted, string? Reason, string? HostName, string? HostId, bool Files, int? MediaMaxPacketSize, string? ResumeToken = null, int? ResumeWindowSeconds = null)
{
    /// <summary>
    /// The host answers <see cref="PeerMessageKind.Ping"/> - an older host ignores it, so a client only pings a host that
    /// says so
    /// </summary>
    public bool? Ping { get; init; }

    /// <summary>
    /// The format the host picked for this connection - absent from an older host, which only takes the client's first
    /// </summary>
    public string? Serializer { get; init; }

    /// <summary>
    /// The hub's methods, events and client calls, numbered from 1 in this order - either side may send a number in place of
    /// its name from here on
    /// </summary>
    public IReadOnlyList<string>? Names { get; init; }

    /// <summary>
    /// Both sides compress calls, results and pushes of at least this many bytes - null when they don't. Only sent to a
    /// client that offered it (<see cref="HubHandshake.Compression"/>).
    /// </summary>
    public int? CompressFrom { get; init; }
}

/// <summary>
/// A client whose session dropped, back on a new one (<see cref="PeerMessageKind.Resume"/>). Accepted, it carries on as the
/// same connection - same id, groups and Items - and the pushes it missed follow the reply.
/// </summary>
public sealed record PeerResume(string Token)
{
    /// <summary>
    /// The user's access token, checked again
    /// </summary>
    public string? AccessToken { get; init; }

    public override string ToString() => nameof(PeerResume);
}

/// <summary>
/// A hub failure relayed to the caller - becomes HubRemoteException on the client
/// </summary>
public sealed record PeerError(string Type, string Message);

/// <summary>
/// A client's new name (Rename) or the host's (HostRenamed)
/// </summary>
public sealed record PeerRename(string? Name);

/// <summary>
/// The client wants to move a file. Uploads follow as a file (a Multipeer resource, a Nearby file payload) once the host accepts.
/// </summary>
public sealed record PeerFileRequest(bool Upload, string Name, long? Size);

/// <summary>
/// The host's answer to a file request. <paramref name="Status"/> uses HTTP's status codes:
/// 200 accepted, 400 bad name, 403 refused, 404 missing or no files, 409 exists, 413 too big.
/// </summary>
public sealed record PeerFileReply(int Status, string? Message, long? Length);

/// <summary>
/// An upload finished on the host - stored, or why not
/// </summary>
public sealed record PeerFileDone(bool Succeeded, string? Message, long Bytes);


[JsonSerializable(typeof(HubHandshake))]
[JsonSerializable(typeof(HubHangUp))]
[JsonSerializable(typeof(PeerHandshakeReply))]
[JsonSerializable(typeof(PeerError))]
[JsonSerializable(typeof(PeerRename))]
[JsonSerializable(typeof(PeerResume))]
[JsonSerializable(typeof(PeerFileRequest))]
[JsonSerializable(typeof(PeerFileReply))]
[JsonSerializable(typeof(PeerFileDone))]
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
internal partial class PeerJsonContext : JsonSerializerContext;
