using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Shiny.UniversalHubs;

/// <summary>
/// Compressed payloads of calls, results and pushes: <c>[size once unpacked:varint][raw Deflate]</c>. Deflate rather than
/// Brotli, which .NET doesn't have in a browser. Each message stands alone, so a lost or replaced one costs nothing.
/// </summary>
internal static class HubCompression
{
    /// <summary>
    /// What a client offers in its handshake
    /// </summary>
    public const string Deflate = "deflate";

    public const int DefaultMinSize = 1024;

    // Deflate can't do better than this, so a message claiming more is lying
    const int MaxRatio = 1032;

    // a push goes to every client from the same array: compressed once. Null when it didn't get smaller.
    static readonly ConditionalWeakTable<byte[], Packed> shared = new();
    sealed record Packed(byte[]? Data);


    /// <summary>
    /// <paramref name="payload"/> compressed, null when it is under <paramref name="minSize"/> or wouldn't get smaller
    /// </summary>
    /// <param name="keep">The same array is likely to be sent to others too</param>
    public static byte[]? Pack(ReadOnlyMemory<byte> payload, int? minSize, bool keep = false)
    {
        if (minSize is not { } from || payload.Length < from || payload.Length == 0)
            return null;

        if (keep && MemoryMarshal.TryGetArray(payload, out var array) && array.Offset == 0 && array.Array!.Length == payload.Length)
            return shared.GetValue(array.Array, static x => new Packed(Pack(x))).Data;

        return Pack(payload.Span);
    }


    static byte[]? Pack(ReadOnlySpan<byte> payload)
    {
        using var output = new MemoryStream(payload.Length / 2);
        Span<byte> size = stackalloc byte[5];
        output.Write(size[..VarInt.Write(size, (uint)payload.Length)]);
        using (var deflate = new DeflateStream(output, CompressionLevel.Fastest, true))
            deflate.Write(payload);

        return output.Length < payload.Length ? output.ToArray() : null;
    }


    /// <summary>
    /// What <see cref="Pack(ReadOnlyMemory{byte}, int?, bool)"/> was given. The limit is on the unpacked size: a small message can't fill the memory.
    /// </summary>
    public static byte[] Unpack(ReadOnlyMemory<byte> packed, int maxSize)
    {
        var at = 0;
        if (!VarInt.TryRead(packed.Span, ref at, out var size))
            throw new HubProtocolException("Compressed message has no size");
        if (size > maxSize)
            throw new HubProtocolException($"Compressed message holds {size} bytes, more than the {maxSize} byte limit");
        if (size > (long)(packed.Length - at) * MaxRatio)
            throw new HubProtocolException("Compressed message is shorter than it says");

        var payload = new byte[size];
        try
        {
            using var deflate = new DeflateStream(Open(packed[at..]), CompressionMode.Decompress);
            deflate.ReadExactly(payload);
            if (deflate.ReadByte() != -1)
                throw new HubProtocolException("Compressed message is longer than it says");
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            throw new HubProtocolException($"Compressed message is damaged ({ex.Message})");
        }
        return payload;
    }


    static MemoryStream Open(ReadOnlyMemory<byte> data)
        => MemoryMarshal.TryGetArray(data, out var array)
            ? new MemoryStream(array.Array!, array.Offset, array.Count, false)
            : new MemoryStream(data.ToArray(), false);
}
