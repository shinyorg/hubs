using System.Text.Json.Serialization;

namespace Shiny.UniversalHubs.Protocol;

/// <summary>
/// Sent by the client once it is subscribed to the outbox
/// </summary>
/// <param name="Resumable">The client can get back onto a dropped link (<see cref="FrameKind.Resume"/>), so the host may
/// hold it rather than let it go. Absent from clients older than resume - they are never held.</param>
public sealed record HandshakeInfo(
    int ProtocolVersion,
    string? Name,
    string? AppVersion,
    Dictionary<string, string>? Properties,
    bool Resumable = false,
    string? Serializer = null
)
{
    /// <summary>
    /// The client answers the host's client calls (contract delegate properties) - absent from older clients, which the
    /// host never calls
    /// </summary>
    public bool ClientCalls { get; init; }

    /// <summary>
    /// The formats the client can use on this transport, best first - the host picks the first it has and names it in the
    /// reply (<see cref="HandshakeAck.Serializer"/>). Null when it has only <see cref="Serializer"/>, as older clients do.
    /// </summary>
    public List<string>? Serializers { get; init; }

    /// <summary>
    /// The compression this client's transport can do ("deflate") - the host says from what size to use it, if the hub does
    /// (<see cref="HandshakeAck.CompressFrom"/>). Null for none.
    /// </summary>
    public string? Compression { get; init; }

    /// <summary>
    /// A public key the client made for this connection (P-256, SubjectPublicKeyInfo, base64). With one, only a client that
    /// signs the host's challenge resumes the connection. Null from a client that can't (a browser), whose token has to do.
    /// </summary>
    public string? ResumeKey { get; init; }

    /// <summary>
    /// The user's access token (<c>o.AccessToken(...)</c>), for the host's <see cref="IHubAuthenticator"/>. A transport asks
    /// <see cref="Tokens"/> for it once its link is open. Gone by the time ValidateClient runs: see <see cref="User"/>.
    /// </summary>
    public string? AccessToken { get; init; }

    /// <summary>
    /// On the client, where the transport gets <see cref="AccessToken"/> - null when the app set none
    /// </summary>
    [JsonIgnore]
    public HubAccessToken? Tokens { get; init; }

    // the client only talks to a paired host
    [JsonIgnore]
    internal HubPairingSide? Pairing { get; init; }

    /// <summary>
    /// On the host, who signed in - by token, or the HTTP request's own login. Null for nobody.
    /// </summary>
    [JsonIgnore]
    public System.Security.Claims.ClaimsPrincipal? User { get; init; }

    // the token stays out of logs
    public override string ToString() => $"{nameof(HandshakeInfo)} {this.Name}";

    /// <summary>
    /// Values the host app attached to the connection when it accepted it (eg. HttpHostTransport.AcceptAsync after the
    /// app authenticated the request) - trusted, unlike <see cref="Properties"/>, which the client sent. Never on the
    /// wire; null when the transport has none. Becomes <see cref="HubConnectedClient.HostProperties"/>.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyDictionary<string, string>? HostProperties { get; init; }
}

/// <summary>
/// The host's answer to a handshake
/// </summary>
/// <param name="Accepted">Whether the client may use the hub</param>
/// <param name="Reason">Why the client was refused</param>
/// <param name="HostName">The host's advertised local name</param>
/// <param name="FileTransferPsm">The L2CAP PSM serving file transfers, 0 when file transfers are not available</param>
/// <param name="FileTransferSecure">Whether the L2CAP channel must be opened secure (Android listens on secure and insecure channels separately)</param>
/// <param name="MediaChannelPsm">The L2CAP PSM serving media channels, 0 when media channels are not available. Absent from hosts older than media channels.</param>
/// <param name="MediaChannelSecure">Whether the media L2CAP channel must be opened secure</param>
/// <param name="MediaToken">This connection's media token - the client's first frame on the media channel (its UTF-8 bytes)</param>
/// <param name="MediaMaxPacketSize">The largest media packet either side may send</param>
/// <param name="ResumeToken">Secret proof of this connection: a client whose link drops sends it back (<see cref="FrameKind.Resume"/>) on a new link to carry on as the same connection. Null when the host doesn't hold dropped clients. Absent from hosts older than resume.</param>
/// <param name="ResumeWindowSeconds">How long the host holds a dropped client for it to come back, 0 when it doesn't</param>
public sealed record HandshakeAck(
    bool Accepted,
    string? Reason,
    string? HostName,
    ushort FileTransferPsm,
    bool FileTransferSecure,
    ushort MediaChannelPsm = 0,
    bool MediaChannelSecure = false,
    string? MediaToken = null,
    int MediaMaxPacketSize = 0,
    string? ResumeToken = null,
    int ResumeWindowSeconds = 0
)
{
    /// <summary>
    /// The host answers <see cref="FrameKind.Ping"/> - an older host answers it with an error, so a client only pings a
    /// host that says so
    /// </summary>
    public bool Ping { get; init; }

    /// <summary>
    /// The host takes <see cref="FrameKind.Lane"/> - files, media and streams as arguments and results. An older host
    /// answers it with an error.
    /// </summary>
    public bool Lanes { get; init; }

    /// <summary>
    /// The format the host picked for this connection (<see cref="IHubEndpoint.GetSerializer"/>) - null from an older host,
    /// which only takes the client's first
    /// </summary>
    public string? Serializer { get; init; }

    /// <summary>
    /// Both sides compress calls, results and pushes of at least this many bytes (<see cref="IHubEndpoint.GetCompression"/>) -
    /// null when they don't
    /// </summary>
    public int? CompressFrom { get; init; }
}


/// <summary>
/// A client whose link dropped, back on a new link (<see cref="FrameKind.Resume"/>). The host answers with a
/// <see cref="HandshakeAck"/>: accepted, the client carries on as the same connection - same id, groups and Items - and
/// the pushes it missed follow; refused (the window ran out, the token is unknown), it connects again from scratch.
/// </summary>
/// <param name="ProtocolVersion">The client's <see cref="FrameCodec.ProtocolVersion"/></param>
/// <param name="Token">The <see cref="HandshakeAck.ResumeToken"/> the host gave this connection</param>
public sealed record ResumeInfo(int ProtocolVersion, string Token)
{
    /// <summary>
    /// The user's access token, checked again (<see cref="HandshakeInfo.AccessToken"/>)
    /// </summary>
    public string? AccessToken { get; init; }

    public override string ToString() => nameof(ResumeInfo);
}

/// <summary>
/// A handler failure relayed to the caller
/// </summary>
public sealed record RemoteError(
    string ErrorType,
    string Message
);

/// <summary>
/// One side is ending the session. Host to client: the host disconnected the client. Client to host: the client is
/// leaving. <paramref name="Kind"/> is absent from peers older than it - read it through <see cref="ToDisconnect"/>.
/// </summary>
public sealed record DisconnectInfo(string? Reason, HubDisconnectReason? Kind = null)
{
    public static DisconnectInfo From(HubDisconnect disconnect) => new(disconnect.Message, disconnect.Reason);

    /// <summary>
    /// The disconnect this describes - <paramref name="fallback"/> when the sender didn't say why
    /// </summary>
    public HubDisconnect ToDisconnect(HubDisconnectReason fallback) => new(this.Kind ?? fallback, this.Reason);
}


/// <summary>
/// A name changed after the handshake. Client to host (<see cref="FrameKind.Rename"/>): the client's new name - the host
/// answers with a Completion, or an Error when it refuses. Host to client (<see cref="FrameKind.HostRenamed"/>): the
/// host's new name. Peers older than these frames refuse a Rename and ignore a HostRenamed.
/// </summary>
public sealed record RenameInfo(string? Name);


[JsonSerializable(typeof(HandshakeInfo))]
[JsonSerializable(typeof(HandshakeAck))]
[JsonSerializable(typeof(RemoteError))]
[JsonSerializable(typeof(DisconnectInfo))]
[JsonSerializable(typeof(RenameInfo))]
[JsonSerializable(typeof(ResumeInfo))]
internal partial class HubProtocolJsonContext : JsonSerializerContext;
