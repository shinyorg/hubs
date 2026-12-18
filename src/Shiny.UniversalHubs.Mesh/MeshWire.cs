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

    // across the mesh
    /// <summary>To every node its Ttl reaches; stored for catch-up, delivered in order per author</summary>
    Broadcast = 10,
    /// <summary>To one node; acked, retried, delivered in order per author</summary>
    Direct = 11,
    /// <summary>A Direct or FileChunk arrived (Correlation = its id)</summary>
    Ack = 12,
    /// <summary>Asks a node; answered by a Reply, retried until then</summary>
    Request = 13,
    /// <summary>A Request's answer (Correlation = its id)</summary>
    Reply = 14,
    /// <summary>A piece of a file (Correlation = the transfer, Sequence = the piece); acked</summary>
    FileChunk = 15,
    /// <summary>A media channel packet (Correlation = the channel); best effort</summary>
    MediaPacket = 16
}


/// <param name="Id">Unique per message; retries keep it</param>
/// <param name="Kind">What it is</param>
/// <param name="Origin">The author's node id - the start of SHA-256 of <paramref name="OriginKey"/></param>
/// <param name="OriginKey">The author's public key (P-256, SubjectPublicKeyInfo)</param>
/// <param name="Epoch">When the author's node started: sequences start again at 1 each epoch</param>
/// <param name="Sequence">Per author and epoch: broadcasts count on one line, each destination's directs on another; a file piece's index</param>
/// <param name="Destination">The node it is for; null for a broadcast</param>
/// <param name="Topic">The app's (or the mesh's own) topic, for messages and requests</param>
/// <param name="Correlation">What it answers or belongs to: the acked or asked message, the file transfer, the media channel</param>
/// <param name="Sent">When the author sent it, to the millisecond</param>
/// <param name="Payload">The body</param>
/// <param name="Signature">The author's signature over everything but Ttl, Hops and Attempt</param>
/// <param name="Ttl">Hops it may still take - relays lower it</param>
/// <param name="Hops">Hops taken - relays raise it</param>
/// <param name="Attempt">The sender's try: 0 follows the learned route, a retry floods</param>
internal sealed record MeshEnvelope(
    string Id,
    MeshKind Kind,
    string Origin,
    byte[] OriginKey,
    long Epoch,
    long Sequence,
    string? Destination,
    string? Topic,
    string? Correlation,
    DateTimeOffset Sent,
    byte[] Payload,
    byte[] Signature,
    byte Ttl,
    byte Hops,
    byte Attempt
);


/// <param name="NodeId">The sender's node id</param>
/// <param name="PublicKey">The sender's public key - its node id is the start of the key's SHA-256</param>
/// <param name="Version">The sender's <see cref="MeshProtocol.Version"/></param>
/// <param name="Nonce">For the other side to sign</param>
/// <param name="Neighbors">How many neighbours the sender has now - 0 for a node with none, which a full host makes room for</param>
/// <param name="Proof">The host's signature over the dialer's nonce; null from the dialer</param>
internal sealed record MeshHello(int Version, string NodeId, byte[] PublicKey, byte[] Nonce, int Neighbors, byte[]? Proof);

/// <param name="Proof">The dialer's signature over the host's nonce</param>
internal sealed record MeshJoin(byte[] Proof);

internal sealed record MeshJoinResult(bool Accepted, string? Reason);

/// <summary>
/// The newest broadcast a node has delivered from one author
/// </summary>
internal sealed record MeshSummaryEntry(string Origin, long Epoch, long Sequence);

internal sealed record MeshFileOfferWire(string TransferId, string Name, long Size, byte[] Sha256, int ChunkSize);
internal sealed record MeshAnswer(bool Accepted, string? Reason);
internal sealed record MeshMediaOpenWire(string ChannelId, int MaxPacketSize);
internal sealed record MeshReplyWire(bool Failed, string? ErrorType, string? Error, byte[]? Result);


[JsonSerializable(typeof(MeshEnvelope))]
[JsonSerializable(typeof(MeshHello))]
[JsonSerializable(typeof(MeshJoin))]
[JsonSerializable(typeof(MeshJoinResult))]
[JsonSerializable(typeof(List<MeshSummaryEntry>))]
[JsonSerializable(typeof(MeshFileOfferWire))]
[JsonSerializable(typeof(MeshAnswer))]
[JsonSerializable(typeof(MeshMediaOpenWire))]
[JsonSerializable(typeof(MeshReplyWire))]
[JsonSerializable(typeof(string))]
internal partial class MeshJsonContext : JsonSerializerContext;


/// <summary>
/// The link hub's own serializer, whatever the app uses for its hubs: JSON over the mesh's source generated context.
/// Named "json", so it reads and writes what any JSON hub serializer does.
/// </summary>
internal sealed class MeshHubSerializer : IHubSerializer
{
    public static readonly MeshHubSerializer Instance = new();

    public string Name => JsonHubSerializer.FormatName;

    public byte[] Serialize<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Info<T>());
    public T Deserialize<T>(ReadOnlySpan<byte> data) => JsonSerializer.Deserialize(data, Info<T>())!;

    static JsonTypeInfo<T> Info<T>()
        => MeshJsonContext.Default.GetTypeInfo(typeof(T)) as JsonTypeInfo<T>
           ?? throw new InvalidOperationException($"{typeof(T).Name} isn't a mesh wire type");
}
