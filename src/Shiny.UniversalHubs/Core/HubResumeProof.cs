using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Shiny.UniversalHubs;

/// <summary>
/// What a client must sign to take a held connection back (<see cref="IHubEndpoint.ChallengeResume"/>). Its resume token
/// crosses the link in the open when the link isn't encrypted, so the token alone isn't enough.
/// </summary>
public sealed class HubResumeChallenge
{
    internal HubResumeChallenge(string token)
    {
        this.Token = token;
        this.Nonce = RandomNumberGenerator.GetBytes(32);
    }

    internal string Token { get; }

    /// <summary>
    /// Random, made by the host for this attempt - send it to the client
    /// </summary>
    public ReadOnlyMemory<byte> Nonce { get; }

    /// <summary>
    /// The client's answer, to pass to <see cref="IHubEndpoint.Resume(HubResumeProof, string, IHubPeerChannel, Func{string, Task}, CancellationToken)"/>
    /// </summary>
    public HubResumeProof Answer(ReadOnlyMemory<byte> signature) => new(this, signature);
}


/// <summary>
/// A client's signature over a <see cref="HubResumeChallenge"/>
/// </summary>
public sealed class HubResumeProof
{
    static readonly byte[] Purpose = Encoding.UTF8.GetBytes("shiny-hub-resume-1");
    readonly HubResumeChallenge challenge;
    readonly ReadOnlyMemory<byte> signature;

    internal HubResumeProof(HubResumeChallenge challenge, ReadOnlyMemory<byte> signature)
    {
        this.challenge = challenge;
        this.signature = signature;
    }

    internal string Token => this.challenge.Token;


    /// <param name="publicKey">The key from the client's handshake (SubjectPublicKeyInfo)</param>
    internal bool IsBy(byte[] publicKey)
    {
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(publicKey, out _);
            return key.KeySize == 256 && key.VerifyData(ToSign(this.challenge.Nonce.Span, this.challenge.Token), this.signature.Span, HashAlgorithmName.SHA256);
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            return false;
        }
    }


    // the purpose, so a signature made for this is good for nothing else
    internal static byte[] ToSign(ReadOnlySpan<byte> nonce, string token) => [.. Purpose, .. nonce, .. Encoding.UTF8.GetBytes(token)];
}


/// <summary>
/// The client's side: a key made for one connection, which never leaves this process
/// </summary>
internal sealed class HubResumeKey
{
    readonly ECDsa key;

    [UnsupportedOSPlatform("browser")]
    HubResumeKey()
    {
        this.key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        this.PublicKey = Convert.ToBase64String(this.key.ExportSubjectPublicKeyInfo());
    }

    public string PublicKey { get; }

    /// <summary>
    /// Null in a browser, where .NET has no such keys: the token has to do there, so use https
    /// </summary>
    public static HubResumeKey? Create() => OperatingSystem.IsBrowser() ? null : new HubResumeKey();

    public byte[] Sign(ReadOnlySpan<byte> nonce, string token) => this.key.SignData(HubResumeProof.ToSign(nonce, token), HashAlgorithmName.SHA256);
}
