using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Shiny.UniversalHubs;

/// <summary>
/// The Noise Protocol Framework's XX handshake (https://noiseprotocol.org/noise.html, revision 34), with the functions
/// .NET ships on every platform: P-256, AES-256-GCM and SHA-256. Both sides end up knowing each other's long-term key, and
/// sharing keys nobody else has - fresh ones each time, so a key stolen later opens nothing recorded before.
/// <code>
/// XX:
///   -> e
///   &lt;- e, ee, s, es
///   -> s, se
/// </code>
/// </summary>
/// <remarks>
/// Noise names no P-256 of its own. As others who use it with Noise do: public keys are uncompressed points (65 bytes) and a
/// shared secret is the x coordinate (32 bytes).
/// </remarks>
[UnsupportedOSPlatform("browser")]
internal sealed class NoiseHandshake : IDisposable
{
    internal const int KeySize = 65;
    internal const int HashSize = 32;
    const string ProtocolName = "Noise_XX_P256_AESGCM_SHA256";

    readonly bool initiator;
    readonly ECDiffieHellman identity;
    readonly ECDiffieHellman ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
    byte[] chain;
    byte[] hash;
    NoiseCipher? cipher;
    byte[]? remoteEphemeral;
    int step;


    /// <param name="identity">This device's long-term key - the caller keeps it</param>
    /// <param name="prologue">What both sides must agree on already, or the handshake fails</param>
    public NoiseHandshake(bool initiator, ECDiffieHellman identity, ReadOnlySpan<byte> prologue)
    {
        this.initiator = initiator;
        this.identity = identity;

        // a name shorter than a hash is padded with zeros
        this.hash = new byte[HashSize];
        Encoding.ASCII.GetBytes(ProtocolName, this.hash);
        this.chain = this.hash;
        this.MixHash(prologue);
    }


    /// <summary>
    /// The other side's long-term key - proven once every message has been read
    /// </summary>
    public byte[]? RemoteIdentity { get; private set; }

    /// <summary>
    /// Everything said so far. The same on both sides, and different with anyone in between.
    /// </summary>
    public byte[] Hash => this.hash;


    /// <summary>
    /// The next message of this side, carrying <paramref name="payload"/>
    /// </summary>
    public byte[] Write(ReadOnlySpan<byte> payload)
    {
        this.Take(writing: true);
        using var output = new MemoryStream();
        if (this.step <= 2)
        {
            var key = Export(this.ephemeral);
            output.Write(key);
            this.MixHash(key);
        }
        if (this.step == 2)
            this.MixKey(this.ephemeral, this.remoteEphemeral!);
        if (this.step >= 2)
        {
            output.Write(this.Seal(Export(this.identity)));
            this.MixKey(this.identity, this.remoteEphemeral!);
        }
        output.Write(this.Seal(payload));
        return output.ToArray();
    }


    /// <summary>
    /// Takes in the other side's next message and returns its payload. Throws a <see cref="CryptographicException"/> for
    /// anything but what an honest peer sends; the handshake is over then.
    /// </summary>
    public byte[] Read(ReadOnlySpan<byte> message)
    {
        this.Take(writing: false);
        if (this.step <= 2)
        {
            this.remoteEphemeral = Cut(ref message, KeySize).ToArray();
            this.MixHash(this.remoteEphemeral);
        }
        if (this.step == 2)
            this.MixKey(this.ephemeral, this.remoteEphemeral!);
        if (this.step >= 2)
        {
            this.RemoteIdentity = this.Open(Cut(ref message, KeySize + NoiseCipher.TagSize));
            this.MixKey(this.ephemeral, this.RemoteIdentity);
        }
        return this.Open(message);
    }


    /// <summary>
    /// The keys for everything after the handshake
    /// </summary>
    public (NoiseCipher Sending, NoiseCipher Receiving) Split()
    {
        if (this.step != 3)
            throw new CryptographicException("The handshake isn't finished");

        var (first, second) = Derive(this.chain, []);
        return this.initiator
            ? (new NoiseCipher(first), new NoiseCipher(second))
            : (new NoiseCipher(second), new NoiseCipher(first));
    }


    // messages alternate, the initiator's first
    void Take(bool writing)
    {
        if (this.step == 3 || (this.step % 2 == 0) != (writing == this.initiator))
            throw new CryptographicException("Not this side's turn in the handshake");

        this.step++;
    }


    static ReadOnlySpan<byte> Cut(ref ReadOnlySpan<byte> message, int size)
    {
        if (message.Length < size)
            throw new CryptographicException("The handshake message is too short");

        var part = message[..size];
        message = message[size..];
        return part;
    }


    void MixHash(ReadOnlySpan<byte> data) => this.hash = SHA256.HashData([.. this.hash, .. data]);


    void MixKey(ECDiffieHellman mine, ReadOnlySpan<byte> theirs)
    {
        using var other = Import(theirs);
        using var publicKey = other.PublicKey;
        var shared = mine.DeriveRawSecretAgreement(publicKey);
        (this.chain, var key) = Derive(this.chain, shared);
        CryptographicOperations.ZeroMemory(shared);
        this.cipher?.Dispose();
        this.cipher = new NoiseCipher(key);
    }


    // Noise's HKDF with two outputs is RFC 5869's, with an empty info
    static (byte[] First, byte[] Second) Derive(byte[] chain, byte[] input)
    {
        var output = HKDF.DeriveKey(HashAlgorithmName.SHA256, input, 2 * HashSize, chain, []);
        return (output[..HashSize], output[HashSize..]);
    }


    // in the clear until there is a key, as Noise has it - only the first message's payload, which is empty here
    byte[] Seal(ReadOnlySpan<byte> text)
    {
        var output = this.cipher == null ? text.ToArray() : this.cipher.Seal(text, this.hash);
        this.MixHash(output);
        return output;
    }


    byte[] Open(ReadOnlySpan<byte> data)
    {
        var text = this.cipher == null ? data.ToArray() : this.cipher.Open(data, this.hash);
        this.MixHash(data);
        return text;
    }


    public static byte[] Export(ECDiffieHellman key)
    {
        var point = key.ExportParameters(false).Q;
        return [4, .. point.X!, .. point.Y!];
    }


    static readonly BigInteger P = BigInteger.Parse("00FFFFFFFF00000001000000000000000000000000FFFFFFFFFFFFFFFFFFFFFFFF", System.Globalization.NumberStyles.HexNumber);
    static readonly BigInteger B = BigInteger.Parse("005AC635D8AA3A93E7B3EBBD55769886BC651D06B0CC53B0F63BCE3C3E27D2604B", System.Globalization.NumberStyles.HexNumber);

    /// <summary>
    /// Reads a public key. A point that isn't on the curve can give a private key away, and not every platform's crypto
    /// says it checks - so it is checked here.
    /// </summary>
    internal static ECDiffieHellman Import(ReadOnlySpan<byte> key)
    {
        if (key.Length != KeySize || key[0] != 4)
            throw new CryptographicException("Not a P-256 public key");

        var x = new BigInteger(key[1..33], isUnsigned: true, isBigEndian: true);
        var y = new BigInteger(key[33..], isUnsigned: true, isBigEndian: true);
        if (x >= P || y >= P || (y * y - (x * x * x - 3 * x + B)) % P != 0)
            throw new CryptographicException("The public key isn't on the curve");

        return ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = key[1..33].ToArray(), Y = key[33..].ToArray() }
        });
    }


    public void Dispose()
    {
        this.ephemeral.Dispose();
        this.cipher?.Dispose();
        CryptographicOperations.ZeroMemory(this.chain);
    }
}


/// <summary>
/// One direction's key: AES-256-GCM with a counter for a nonce, so a message changed, repeated, dropped or out of order
/// doesn't open. Not for several threads at once.
/// </summary>
[UnsupportedOSPlatform("browser")]
internal sealed class NoiseCipher : IDisposable
{
    public const int TagSize = 16;

    /// <summary>
    /// Messages a key is used for before both sides replace it (Noise's REKEY)
    /// </summary>
    internal const ulong RekeyAfter = 1 << 20;

    AesGcm aes;
    ulong count;


    public NoiseCipher(byte[] key)
    {
        this.aes = new AesGcm(key, TagSize);
        CryptographicOperations.ZeroMemory(key);
    }


    public byte[] Seal(ReadOnlySpan<byte> text, ReadOnlySpan<byte> associated = default)
    {
        var output = new byte[text.Length + TagSize];
        this.Seal(text, output, associated);
        return output;
    }


    /// <param name="output"><see cref="TagSize"/> larger than <paramref name="text"/></param>
    public void Seal(ReadOnlySpan<byte> text, Span<byte> output, ReadOnlySpan<byte> associated = default)
    {
        Span<byte> nonce = stackalloc byte[12];
        WriteNonce(nonce, this.count);
        this.aes.Encrypt(nonce, text, output[..text.Length], output[text.Length..], associated);
        this.Next();
    }


    public byte[] Open(ReadOnlySpan<byte> data, ReadOnlySpan<byte> associated = default)
    {
        if (data.Length < TagSize)
            throw new CryptographicException("The message is too short to be sealed");

        Span<byte> nonce = stackalloc byte[12];
        WriteNonce(nonce, this.count);
        var text = new byte[data.Length - TagSize];
        this.aes.Decrypt(nonce, data[..text.Length], data[text.Length..], text, associated);
        this.Next();
        return text;
    }


    // four zero bytes, then the counter, big-endian
    static void WriteNonce(Span<byte> nonce, ulong count)
    {
        nonce[..4].Clear();
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], count);
    }


    void Next()
    {
        this.count++;
        if (this.count % RekeyAfter != 0)
            return;

        // the counter goes on: only the key changes
        Span<byte> nonce = stackalloc byte[12];
        WriteNonce(nonce, UInt64.MaxValue);
        var key = new byte[32];
        Span<byte> tag = stackalloc byte[TagSize];
        this.aes.Encrypt(nonce, new byte[32], key, tag);
        this.aes.Dispose();
        this.aes = new AesGcm(key, TagSize);
        CryptographicOperations.ZeroMemory(key);
    }


    public void Dispose() => this.aes.Dispose();
}
