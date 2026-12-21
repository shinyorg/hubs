using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Shiny.UniversalHubs;

/// <summary>
/// One hop of the mesh: two neighbours, one hosting the link hub and one connected to it. The neighbour that connected
/// says hello and joins, then envelopes go both ways - Forward up, Relayed down. Apps never call it; <see cref="IMesh"/> does.
/// Versioned by <see cref="MeshProtocol.Version"/>: a link with another version is refused.
/// </summary>
[UniversalHubContract]
internal interface IMeshLink
{
    /// <summary>
    /// The dialer's hello (with a nonce for the host to sign) in, the host's hello (signing it, with a nonce of its own) out
    /// </summary>
    Task<MeshHello> Hello(MeshHello hello);

    /// <summary>
    /// The dialer proves its key by signing the host's nonce; the host takes it as a neighbour or says why not
    /// </summary>
    Task<MeshJoinResult> Join(MeshJoin join);

    /// <summary>
    /// Dialer to host: one envelope
    /// </summary>
    Task Forward(MeshEnvelope envelope);

    /// <summary>
    /// Host to dialer: one envelope
    /// </summary>
    event Action<MeshEnvelope> Relayed;
}


/// <summary>
/// What an envelope is. Never renumber: the values travel.
/// </summary>
internal enum MeshKind : byte
{
    // between two neighbours only - never forwarded
    /// <summary>The newest broadcast seen per author, so the neighbour sends what is missing</summary>
    Summary = 1,
    /// <summary>How many neighbours the sender has</summary>
    LinkState = 2,

    // across the mesh. What is for one node and has something to say is sealed for it (MeshSeal).
    /// <summary>To every node its Ttl reaches; stored for catch-up, delivered in order per author. Payload: the arguments, readable</summary>
    Broadcast = 10,
    /// <summary>A message to one node; acked, retried, started in order per author. Sealed: the method and its arguments</summary>
    Direct = 11,
    /// <summary>Something arrived (Correlation = its id). A Request's only says that: its answer is a Reply</summary>
    Ack = 12,
    /// <summary>A call to one node; in order with Directs. Sealed: see MeshRequest</summary>
    Request = 13,
    /// <summary>A Request's answer (Correlation = its id); acked. Sealed: 1 and the result, or 0 and a PeerError</summary>
    Reply = 14,
    /// <summary>A lane message of a call (Correlation = the call, Sequence = its place); acked, and taken in order. Under the call's key</summary>
    Lane = 15,
    /// <summary>A live media packet of a call (Correlation = the call); best effort. Under the call's key</summary>
    LanePacket = 16,
    /// <summary>Asks a node for the key to seal messages for it with</summary>
    KeyRequest = 17,
    /// <summary>That key (Correlation = the KeyRequest's id). Payload: the seconds it is good for (u32), then the key</summary>
    KeyReply = 18,
    /// <summary>A message (Correlation = its id) was sealed with a key this node no longer has - ask again</summary>
    KeyUnknown = 19,
    /// <summary>Whether the other side of a call with open lanes (Correlation = the call) is still there; acked when it is</summary>
    Probe = 20,
    /// <summary>The caller gave up on a call (Correlation = its id); acked</summary>
    Cancel = 21
}


[Flags]
internal enum MeshFlags : byte
{
    None = 0,
    /// <summary>A broadcast nobody stores</summary>
    Transient = 1,
    /// <summary>A broadcast counted apart from its author's others, with those of the same method</summary>
    OwnLine = 2
}


/// <param name="Id">Unique per message; retries keep it</param>
/// <param name="Kind">What it is</param>
/// <param name="Flags">How a broadcast travels</param>
/// <param name="Origin">The author's node id - the start of SHA-256 of <paramref name="OriginKey"/>, so only the key travels</param>
/// <param name="OriginKey">The author's public key (P-256, SubjectPublicKeyInfo)</param>
/// <param name="Epoch">When the author's node started: sequences start again at 1 each epoch</param>
/// <param name="Sequence">Per author and epoch: broadcasts count on one line (or their method's), what goes to one node on another, a call's lanes on their own</param>
/// <param name="Destination">The node it is for; null for a broadcast</param>
/// <param name="Method">A broadcast's method. What is for one node keeps its method in the payload, sealed.</param>
/// <param name="Correlation">The message or call it belongs to</param>
/// <param name="Sent">When the author sent it, to the millisecond</param>
/// <param name="Payload">See <see cref="MeshKind"/></param>
/// <param name="Signature">The author's signature over everything but Ttl, Hops and Attempt</param>
/// <param name="Ttl">Hops it may still take - relays lower it</param>
/// <param name="Hops">Hops taken - relays raise it</param>
/// <param name="Attempt">The sender's try: 0 follows the learned route, a retry floods</param>
internal sealed record MeshEnvelope(
    Guid Id,
    MeshKind Kind,
    MeshFlags Flags,
    string Origin,
    byte[] OriginKey,
    long Epoch,
    long Sequence,
    string? Destination,
    string? Method,
    Guid? Correlation,
    DateTimeOffset Sent,
    byte[] Payload,
    byte[] Signature,
    byte Ttl,
    byte Hops,
    byte Attempt
)
{
    /// <summary>
    /// What orders a broadcast: "" for its author's common line
    /// </summary>
    public string Line => this.Flags.HasFlag(MeshFlags.OwnLine) ? this.Method ?? "" : "";
}


/// <summary>
/// An envelope as bytes:
/// <code>
/// [kind][flags][ttl][hops][attempt][present][id: 16][epoch: 8][sequence: 8][sent: 8]
/// [destination: 16]?[correlation: 16]?[method: varint length, UTF-8]?
/// [author's key: varint length][signature: varint length][payload: the rest]
/// </code>
/// Integers are big-endian; present says which of the optional ones are there.
/// </summary>
internal static class MeshEnvelopeCodec
{
    const int HasDestination = 1;
    const int HasCorrelation = 2;
    const int HasMethod = 4;
    const int NodeIdSize = 16;
    const int MaxMethod = 512;
    const int MaxKey = 256;


    public static byte[] Encode(MeshEnvelope e)
    {
        using var output = new PooledBuffer(256 + e.Payload.Length);
        var present = (e.Destination != null ? HasDestination : 0) | (e.Correlation != null ? HasCorrelation : 0) | (e.Method != null ? HasMethod : 0);
        output.Write([(byte)e.Kind, (byte)e.Flags, e.Ttl, e.Hops, e.Attempt, (byte)present]);
        Write(output, e.Id);
        Write(output, e.Epoch);
        Write(output, e.Sequence);
        Write(output, e.Sent.ToUnixTimeMilliseconds());
        if (e.Destination != null)
            output.Write(Convert.FromHexString(e.Destination));
        if (e.Correlation is { } correlation)
            Write(output, correlation);
        if (e.Method != null)
            WriteSized(output, Encoding.UTF8.GetBytes(e.Method));
        WriteSized(output, e.OriginKey);
        WriteSized(output, e.Signature);
        output.Write(e.Payload);
        return output.Written.ToArray();
    }


    /// <summary>
    /// Throws a <see cref="HubProtocolException"/> for anything <see cref="Encode"/> doesn't write
    /// </summary>
    public static MeshEnvelope Decode(ReadOnlySpan<byte> data)
    {
        var head = Cut(ref data, 6);
        var id = new Guid(Cut(ref data, 16), bigEndian: true);
        var epoch = BinaryPrimitives.ReadInt64BigEndian(Cut(ref data, 8));
        var sequence = BinaryPrimitives.ReadInt64BigEndian(Cut(ref data, 8));
        var sent = BinaryPrimitives.ReadInt64BigEndian(Cut(ref data, 8));
        var present = head[5];
        if (sent < DateTimeOffset.MinValue.ToUnixTimeMilliseconds() || sent > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds() || present > 7)
            throw Unreadable();

        var destination = (present & HasDestination) != 0 ? Convert.ToHexStringLower(Cut(ref data, NodeIdSize)) : null;
        Guid? correlation = (present & HasCorrelation) != 0 ? new Guid(Cut(ref data, 16), bigEndian: true) : null;
        var method = (present & HasMethod) != 0 ? Encoding.UTF8.GetString(CutSized(ref data, MaxMethod)) : null;
        var key = CutSized(ref data, MaxKey).ToArray();
        var signature = CutSized(ref data, MaxKey).ToArray();
        return new MeshEnvelope(
            id, (MeshKind)head[0], (MeshFlags)head[1], MeshIdentity.NodeIdFor(key), key, epoch, sequence, destination, method, correlation,
            DateTimeOffset.FromUnixTimeMilliseconds(sent), data.ToArray(), signature, head[2], head[3], head[4]
        );
    }


    public static HubProtocolException Unreadable() => new("Unreadable mesh message");


    public static ReadOnlySpan<byte> Cut(ref ReadOnlySpan<byte> data, int length)
    {
        if (length > data.Length)
            throw Unreadable();
        var part = data[..length];
        data = data[length..];
        return part;
    }


    public static ReadOnlySpan<byte> CutSized(ref ReadOnlySpan<byte> data, int max)
    {
        var at = 0;
        if (!VarInt.TryRead(data, ref at, out var length) || length > max)
            throw Unreadable();
        data = data[at..];
        return Cut(ref data, (int)length);
    }


    public static void WriteSized(PooledBuffer output, ReadOnlySpan<byte> value)
    {
        output.Advance(VarInt.Write(output.GetSpan(VarInt.MaxSize), (uint)value.Length));
        output.Write(value);
    }


    static void Write(PooledBuffer output, long value)
    {
        BinaryPrimitives.WriteInt64BigEndian(output.GetSpan(8), value);
        output.Advance(8);
    }


    static void Write(PooledBuffer output, Guid value)
    {
        value.TryWriteBytes(output.GetSpan(16), bigEndian: true, out var written);
        output.Advance(written);
    }
}


/// <summary>
/// What a sealed <see cref="MeshKind.Request"/> says:
/// <code>
/// [has lanes: 1][seconds the key is good for: u32][the caller's key: 65][lane secret: 32]?[method: varint length, UTF-8][arguments]
/// </code>
/// The key is what the answer is sealed with, so answering needs no asking first.
/// </summary>
internal sealed record MeshRequest(TimeSpan KeyLifetime, byte[] ReplyKey, byte[]? LaneSecret, string Method, byte[] Arguments)
{
    public const int SecretSize = 32;
    const int MaxMethod = 512;


    public byte[] ToBytes()
    {
        using var output = new PooledBuffer(256 + this.Arguments.Length);
        output.Write([(byte)(this.LaneSecret == null ? 0 : 1)]);
        output.Write(MeshSeal.Seconds(this.KeyLifetime));
        output.Write(this.ReplyKey);
        output.Write(this.LaneSecret ?? []);
        output.Write(Call(this.Method, this.Arguments));
        return output.Written.ToArray();
    }


    public static MeshRequest Read(ReadOnlySpan<byte> data)
    {
        var hasLanes = MeshEnvelopeCodec.Cut(ref data, 1)[0] == 1;
        var lifetime = TimeSpan.FromSeconds(BinaryPrimitives.ReadUInt32BigEndian(MeshEnvelopeCodec.Cut(ref data, 4)));
        var key = MeshEnvelopeCodec.Cut(ref data, NoiseHandshake.KeySize).ToArray();
        var secret = hasLanes ? MeshEnvelopeCodec.Cut(ref data, SecretSize).ToArray() : null;
        var (method, arguments) = ReadCall(data);
        return new MeshRequest(lifetime, key, secret, method, arguments);
    }


    /// <summary>
    /// A method and its arguments - all a Direct says
    /// </summary>
    public static byte[] Call(string method, byte[] arguments)
    {
        using var output = new PooledBuffer(64 + arguments.Length);
        MeshEnvelopeCodec.WriteSized(output, Encoding.UTF8.GetBytes(method));
        output.Write(arguments);
        return output.Written.ToArray();
    }


    public static (string Method, byte[] Arguments) ReadCall(ReadOnlySpan<byte> data)
    {
        var method = Encoding.UTF8.GetString(MeshEnvelopeCodec.CutSized(ref data, MaxMethod));
        return (method, data.ToArray());
    }
}


/// <param name="NodeId">The sender's node id</param>
/// <param name="PublicKey">The sender's public key - its node id is the start of the key's SHA-256</param>
/// <param name="Version">The sender's <see cref="MeshProtocol.Version"/></param>
/// <param name="Serializer">The name of what the sender's messages are written with</param>
/// <param name="Nonce">For the other side to sign</param>
/// <param name="Neighbors">How many neighbours the sender has now - 0 for a node with none, which a full host makes room for</param>
/// <param name="Proof">The host's signature over the dialer's nonce; null from the dialer</param>
internal sealed record MeshHello(int Version, string Serializer, string NodeId, byte[] PublicKey, byte[] Nonce, int Neighbors, byte[]? Proof);

/// <param name="Proof">The dialer's signature over the host's nonce</param>
internal sealed record MeshJoin(byte[] Proof);

internal sealed record MeshJoinResult(bool Accepted, string? Reason);

/// <summary>
/// The newest broadcast a node has delivered from one author, on one line (<see cref="MeshEnvelope.Line"/>)
/// </summary>
internal sealed record MeshSummaryEntry(string Origin, long Epoch, long Sequence, string Line = "");


[JsonSerializable(typeof(MeshHello))]
[JsonSerializable(typeof(MeshJoin))]
[JsonSerializable(typeof(MeshJoinResult))]
[JsonSerializable(typeof(List<MeshSummaryEntry>))]
internal partial class MeshJsonContext : JsonSerializerContext;


/// <summary>
/// The link hub's own serializer, whatever the app uses for its messages: envelopes as bytes, and the few messages that open
/// a link as JSON
/// </summary>
internal sealed class MeshHubSerializer : IHubSerializer
{
    public static readonly MeshHubSerializer Instance = new();

    public string Name => "mesh";

    public byte[] Serialize<T>(T value) => value is MeshEnvelope envelope
        ? MeshEnvelopeCodec.Encode(envelope)
        : JsonSerializer.SerializeToUtf8Bytes(value, Info<T>());

    public T Deserialize<T>(ReadOnlySpan<byte> data) => typeof(T) == typeof(MeshEnvelope)
        ? (T)(object)MeshEnvelopeCodec.Decode(data)
        : JsonSerializer.Deserialize(data, Info<T>())!;

    static JsonTypeInfo<T> Info<T>()
        => MeshJsonContext.Default.GetTypeInfo(typeof(T)) as JsonTypeInfo<T>
           ?? throw new InvalidOperationException($"{typeof(T).Name} isn't a mesh wire type");
}
