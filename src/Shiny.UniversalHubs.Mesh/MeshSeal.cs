using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Shiny.UniversalHubs;

/// <summary>
/// The key others encrypt for this node with. It is only ever in memory and is replaced regularly, so what was recorded
/// earlier stays closed to whoever gets hold of the device later. The identity key signs the messages it travels in.
/// </summary>
internal sealed class MeshSealKeys(TimeSpan lifetime) : IDisposable
{
    sealed record Pair(ECDiffieHellman Secret, byte[] Public, byte[] Id, DateTimeOffset At);

    readonly object gate = new();
    Pair? current;
    Pair? previous;


    /// <summary>
    /// The public key to give out, and how long it is good for
    /// </summary>
    public (byte[] Key, TimeSpan Lifetime) Current(DateTimeOffset now)
    {
        lock (this.gate)
        {
            this.Rotate(now);
            return (this.current!.Public, this.current.At + lifetime - now);
        }
    }


    // under the gate. The one before stays as long again: whoever was given it may just have used it
    public void Rotate(DateTimeOffset now)
    {
        lock (this.gate)
        {
            if (this.current != null && now - this.current.At < lifetime)
                return;

            this.previous?.Secret.Dispose();
            this.previous = this.current != null && now - this.current.At < lifetime * 2 ? this.current : null;
            if (this.previous == null)
                this.current?.Secret.Dispose();

            var secret = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var key = NoiseHandshake.Export(secret);
            this.current = new Pair(secret, key, MeshSeal.KeyId(key), now);
        }
    }


    /// <summary>
    /// What a sealed payload says - null when it was sealed with a key this node doesn't have (any more). Throws a
    /// <see cref="CryptographicException"/> when it was changed, or isn't for this place.
    /// </summary>
    public byte[]? Open(ReadOnlySpan<byte> payload, byte[] context, DateTimeOffset now)
    {
        lock (this.gate)
        {
            this.Rotate(now);
            if (payload.Length < MeshSeal.Overhead)
                throw new CryptographicException("Too short to be sealed");

            var id = payload[..MeshSeal.KeyIdSize];
            var pair = id.SequenceEqual(this.current!.Id) ? this.current : null;
            if (pair == null && this.previous != null && id.SequenceEqual(this.previous.Id))
                pair = this.previous;
            return pair == null ? null : MeshSeal.Open(pair.Secret, pair.Public, payload[MeshSeal.KeyIdSize..], context);
        }
    }


    public void Dispose()
    {
        lock (this.gate)
        {
            this.current?.Secret.Dispose();
            this.previous?.Secret.Dispose();
            this.current = this.previous = null;
        }
    }
}


/// <summary>
/// A message only one node can open: a fresh key pair for each, ECDH P-256 with the node's key, HKDF-SHA256 and AES-256-GCM.
/// <code>
/// [the node's key id: 8][the one-time public key: 65][what it says, encrypted][tag: 16]
/// </code>
/// The author signs the envelope around it, and the context ties it to that envelope: nobody can put their own name to it.
/// </summary>
internal static class MeshSeal
{
    public const int KeyIdSize = 8;
    public const int Overhead = KeyIdSize + NoiseHandshake.KeySize + NoiseCipher.TagSize;
    const int NonceSize = 12;
    static readonly byte[] label = "shiny-mesh-seal-1"u8.ToArray();


    public static byte[] KeyId(ReadOnlySpan<byte> key) => SHA256.HashData(key)[..KeyIdSize];


    public static byte[] Seal(byte[] recipientKey, ReadOnlySpan<byte> text, byte[] context)
    {
        using var recipient = NoiseHandshake.Import(recipientKey);
        using var once = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var oncePublic = NoiseHandshake.Export(once);
        var material = Derive(once, recipient, oncePublic, recipientKey);

        var output = new byte[Overhead + text.Length];
        KeyId(recipientKey).CopyTo(output, 0);
        oncePublic.CopyTo(output, KeyIdSize);
        var body = output.AsSpan(KeyIdSize + NoiseHandshake.KeySize);
        using (var aes = new AesGcm(material.AsSpan(0, 32), NoiseCipher.TagSize))
            aes.Encrypt(material.AsSpan(32), text, body[..text.Length], body[text.Length..], context);
        CryptographicOperations.ZeroMemory(material);
        return output;
    }


    internal static byte[] Open(ECDiffieHellman secret, byte[] publicKey, ReadOnlySpan<byte> data, byte[] context)
    {
        var oncePublic = data[..NoiseHandshake.KeySize].ToArray();
        using var once = NoiseHandshake.Import(oncePublic);
        var material = Derive(secret, once, oncePublic, publicKey);
        var body = data[NoiseHandshake.KeySize..];
        var text = new byte[body.Length - NoiseCipher.TagSize];
        try
        {
            using var aes = new AesGcm(material.AsSpan(0, 32), NoiseCipher.TagSize);
            aes.Decrypt(material.AsSpan(32), body[..text.Length], body[text.Length..], text, context);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(material);
        }
        return text;
    }


    // the AES key, then the nonce: both are used once, as the one-time key is
    static byte[] Derive(ECDiffieHellman mine, ECDiffieHellman theirs, byte[] oncePublic, byte[] recipientKey)
    {
        using var publicKey = theirs.PublicKey;
        var shared = mine.DeriveRawSecretAgreement(publicKey);
        var material = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32 + NonceSize, [.. oncePublic, .. recipientKey], label);
        CryptographicOperations.ZeroMemory(shared);
        return material;
    }


    public static byte[] Seconds(TimeSpan time)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, (uint)Math.Clamp(time.TotalSeconds, 0, UInt32.MaxValue));
        return bytes;
    }
}


/// <summary>
/// The keys of one call's lanes, from the secret its request carried, sealed: one for each direction. A message's nonce is its
/// line (kept in order, or best effort) and its place in it, which is never used twice.
/// </summary>
internal sealed class MeshLaneKeys : IDisposable
{
    readonly object gate = new();
    readonly AesGcm sending;
    readonly AesGcm receiving;


    public MeshLaneKeys(byte[] secret, Guid call, bool isCaller)
    {
        var forCaller = Derive(secret, call, "shiny-mesh-lanes-1 caller"u8);
        var forAnswerer = Derive(secret, call, "shiny-mesh-lanes-1 answerer"u8);
        this.sending = new AesGcm(isCaller ? forCaller : forAnswerer, NoiseCipher.TagSize);
        this.receiving = new AesGcm(isCaller ? forAnswerer : forCaller, NoiseCipher.TagSize);
        CryptographicOperations.ZeroMemory(forCaller);
        CryptographicOperations.ZeroMemory(forAnswerer);
    }


    static byte[] Derive(byte[] secret, Guid call, ReadOnlySpan<byte> label)
    {
        var key = new byte[32];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, key, call.ToByteArray(bigEndian: true), label);
        return key;
    }


    public byte[] Seal(ReadOnlySpan<byte> text, MeshKind line, long sequence, byte[] context)
    {
        var output = new byte[text.Length + NoiseCipher.TagSize];
        Span<byte> nonce = stackalloc byte[12];
        WriteNonce(nonce, line, sequence);
        lock (this.gate)
            this.sending.Encrypt(nonce, text, output.AsSpan(0, text.Length), output.AsSpan(text.Length), context);
        return output;
    }


    public byte[] Open(ReadOnlySpan<byte> data, MeshKind line, long sequence, byte[] context)
    {
        if (data.Length < NoiseCipher.TagSize)
            throw new CryptographicException("Too short to be sealed");

        var text = new byte[data.Length - NoiseCipher.TagSize];
        Span<byte> nonce = stackalloc byte[12];
        WriteNonce(nonce, line, sequence);
        lock (this.gate)
            this.receiving.Decrypt(nonce, data[..text.Length], data[text.Length..], text, context);
        return text;
    }


    static void WriteNonce(Span<byte> nonce, MeshKind line, long sequence)
    {
        nonce.Clear();
        nonce[0] = (byte)line;
        BinaryPrimitives.WriteInt64BigEndian(nonce[4..], sequence);
    }


    public void Dispose()
    {
        lock (this.gate)
        {
            this.sending.Dispose();
            this.receiving.Dispose();
        }
    }
}


/// <summary>
/// Other nodes' keys to seal messages for them with, until they run out
/// </summary>
internal sealed class MeshPeerKeys
{
    sealed record Known(byte[] Key, DateTimeOffset Until);

    readonly ConcurrentDictionary<string, Known> keys = new();

    public byte[]? Find(string nodeId, DateTimeOffset now) => this.keys.TryGetValue(nodeId, out var known) && now < known.Until ? known.Key : null;
    public void Learn(string nodeId, byte[] key, TimeSpan lifetime, DateTimeOffset now) => this.keys[nodeId] = new Known(key, now + lifetime);

    /// <summary>
    /// The node no longer has the key - unless a newer one took its place
    /// </summary>
    public void Forget(string nodeId, byte[] key)
    {
        if (this.keys.TryGetValue(nodeId, out var known) && known.Key.AsSpan().SequenceEqual(key))
            this.keys.TryRemove(new(nodeId, known));
    }

    public void Prune(DateTimeOffset now)
    {
        foreach (var expired in this.keys.Where(x => now >= x.Value.Until).ToList())
            this.keys.TryRemove(expired);
    }
}
