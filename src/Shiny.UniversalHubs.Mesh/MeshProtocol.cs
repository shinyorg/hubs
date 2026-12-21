using System.Buffers.Binary;
using System.Text;

namespace Shiny.UniversalHubs;

/// <summary>
/// The mesh's wire: <see cref="Version"/> covers the link hub's contract, the envelope layout, <c>MeshKind</c> values
/// (never renumber), what is signed, and how messages are sealed. Two nodes of different versions never link.
/// </summary>
public static class MeshProtocol
{
    /// <summary>
    /// The mesh wire version. A breaking change bumps it; a link between nodes of different versions is refused.
    /// </summary>
    public const int Version = 1;

    /// <summary>
    /// The handshake property a dialer puts its node id in, for the app's acceptor - a claim; the link's own
    /// Hello / Join proves it
    /// </summary>
    public const string NodeIdProperty = "mesh.node";

    internal const int NonceSize = 32;
    internal const int MaxAttempts = 8;

    static readonly byte[] envelopeLabel = "shiny-mesh-envelope-v1"u8.ToArray();
    static readonly byte[] sealLabel = "shiny-mesh-context-v1"u8.ToArray();
    static readonly byte[] proofLabel = "shiny-mesh-proof-v1"u8.ToArray();


    /// <summary>
    /// What an envelope's signature covers: everything but Ttl, Hops and Attempt, which relays change
    /// </summary>
    internal static byte[] SignedBytes(MeshEnvelope e)
    {
        using var ms = new MemoryStream(256 + e.Payload.Length);
        ms.Write(envelopeLabel);
        WriteHead(ms, e);
        WriteBytes(ms, e.Payload);
        return ms.ToArray();
    }


    /// <summary>
    /// What a sealed payload is tied to: the envelope it is in, author and destination included
    /// </summary>
    internal static byte[] SealContext(MeshEnvelope e)
    {
        using var ms = new MemoryStream(256);
        ms.Write(sealLabel);
        WriteHead(ms, e);
        return ms.ToArray();
    }


    static void WriteHead(MemoryStream ms, MeshEnvelope e)
    {
        ms.Write(e.Id.ToByteArray(bigEndian: true));
        ms.WriteByte((byte)e.Kind);
        ms.WriteByte((byte)e.Flags);
        WriteBytes(ms, e.OriginKey);
        WriteLong(ms, e.Epoch);
        WriteLong(ms, e.Sequence);
        WriteString(ms, e.Destination);
        WriteString(ms, e.Method);
        WriteString(ms, e.Correlation?.ToString("N"));
        WriteLong(ms, e.Sent.ToUnixTimeMilliseconds());
    }


    /// <summary>
    /// What a link proof signs: the other side's nonce, who signs and who for - a proof is good for one link only
    /// </summary>
    internal static byte[] ProofBytes(byte[] nonce, string signer, string other)
    {
        using var ms = new MemoryStream();
        ms.Write(proofLabel);
        WriteBytes(ms, nonce);
        WriteString(ms, signer);
        WriteString(ms, other);
        return ms.ToArray();
    }


    static void WriteString(MemoryStream ms, string? value)
    {
        if (value is null)
        {
            WriteInt(ms, -1);
        }
        else
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            WriteBytes(ms, bytes);
        }
    }

    static void WriteBytes(MemoryStream ms, byte[] value)
    {
        WriteInt(ms, value.Length);
        ms.Write(value);
    }

    static void WriteInt(MemoryStream ms, int value)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(b, value);
        ms.Write(b);
    }

    static void WriteLong(MemoryStream ms, long value)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(b, value);
        ms.Write(b);
    }
}
