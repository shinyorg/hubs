using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Shiny.UniversalHubs;

/// <summary>
/// A node's key pair (ECDSA P-256). Its node id is the start of SHA-256 of the public key, so an id can't be claimed
/// without the key: every message is signed with it, and a link proves it both ways. Keep it across launches - export it
/// to secure storage, or use <see cref="LoadOrCreate"/> with a file only this app can read.
/// </summary>
public sealed class MeshIdentity : IDisposable
{
    readonly ECDsa key;

    MeshIdentity(ECDsa key)
    {
        this.key = key;
        this.PublicKey = key.ExportSubjectPublicKeyInfo();
        this.NodeId = NodeIdFor(this.PublicKey);
    }


    /// <summary>
    /// This node's id: 32 lowercase hex characters
    /// </summary>
    public string NodeId { get; }

    /// <summary>
    /// The public key (SubjectPublicKeyInfo), sent with every message
    /// </summary>
    public byte[] PublicKey { get; }


    /// <summary>
    /// A new key pair
    /// </summary>
    public static MeshIdentity Create() => new(ECDsa.Create(ECCurve.NamedCurves.nistP256));

    /// <summary>
    /// A key pair <see cref="Export"/> wrote
    /// </summary>
    public static MeshIdentity Import(ReadOnlySpan<byte> privateKey)
    {
        var key = ECDsa.Create();
        key.ImportECPrivateKey(privateKey, out _);
        return new MeshIdentity(key);
    }

    /// <summary>
    /// The private key (SEC1 / ECPrivateKey) - store it where only this app can read it
    /// </summary>
    public byte[] Export() => this.key.ExportECPrivateKey();


    /// <summary>
    /// The key pair in <paramref name="filePath"/>, created and written there the first time
    /// </summary>
    public static MeshIdentity LoadOrCreate(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (File.Exists(filePath))
            return Import(File.ReadAllBytes(filePath));

        var identity = Create();
        var directory = Path.GetDirectoryName(filePath);
        if (!String.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        File.WriteAllBytes(filePath, identity.Export());
        return identity;
    }


    /// <summary>
    /// The key pair in <paramref name="keys"/> (the platform's secure storage, say), created and saved there the first time
    /// </summary>
    public static async Task<MeshIdentity> LoadOrCreate(IHubKeyStore keys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        const string Name = "shiny-mesh-identity";
        if (await keys.Load(Name, cancellationToken).ConfigureAwait(false) is { } stored)
            return Import(stored);

        var identity = Create();
        await keys.Save(Name, identity.Export(), cancellationToken).ConfigureAwait(false);
        return identity;
    }


    /// <summary>
    /// The node id a public key has
    /// </summary>
    public static string NodeIdFor(ReadOnlySpan<byte> publicKey)
        => Convert.ToHexStringLower(SHA256.HashData(publicKey))[..32];


    internal byte[] Sign(byte[] data) => this.key.SignData(data, HashAlgorithmName.SHA256);

    public void Dispose() => this.key.Dispose();
}


/// <summary>
/// Other nodes' public keys, imported once each
/// </summary>
internal sealed class MeshKeyring
{
    // only keys that hash to their id are kept, so a forged key can never displace the real one
    // - and importing one again is all that forgetting them costs
    const int MaxKeys = 4096;
    readonly ConcurrentDictionary<string, ECDsa> keys = new();

    public bool Verify(string nodeId, byte[] publicKey, byte[] data, byte[] signature)
    {
        var key = this.Find(nodeId, publicKey);
        return key is not null && key.VerifyData(data, signature, HashAlgorithmName.SHA256);
    }

    ECDsa? Find(string nodeId, byte[] publicKey)
    {
        ECDsa? key = null;
        if (this.keys.TryGetValue(nodeId, out var known))
            key = known;
        else if (MeshIdentity.NodeIdFor(publicKey) == nodeId && Import(publicKey) is { } imported)
        {
            if (this.keys.Count >= MaxKeys)
                this.keys.Clear();
            key = this.keys.GetOrAdd(nodeId, imported);
        }
        return key;
    }

    static ECDsa? Import(byte[] publicKey)
    {
        var key = ECDsa.Create();
        try
        {
            key.ImportSubjectPublicKeyInfo(publicKey, out _);
            return key;
        }
        catch (CryptographicException)
        {
            key.Dispose();
            return null;
        }
    }
}
