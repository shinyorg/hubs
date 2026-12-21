using System.Text;

namespace Shiny.UniversalHubs;

/// <summary>
/// The client's access token (<c>o.AccessToken(...)</c>), as a transport gets it for the handshake and for a resume. It is
/// asked for each time, so it is fresh, and never handed out for a link others can read.
/// </summary>
public sealed class HubAccessToken
{
    /// <summary>
    /// The client call the host asks for a new token with, shortly before the one it has expires. No contract can have it.
    /// </summary>
    internal const string RefreshCall = "$token";

    // JSON on a small Bluetooth handshake: anything longer isn't a token
    internal const int MaxLength = 16 * 1024;

    readonly Func<CancellationToken, Task<string?>> get;
    readonly bool allowUnencrypted;
    volatile bool encrypted;

    internal HubAccessToken(Func<CancellationToken, Task<string?>> get, bool allowUnencrypted)
    {
        this.get = get;
        this.allowUnencrypted = allowUnencrypted;
    }


    /// <summary>
    /// The token to put in the handshake or resume - null when the app has none (nobody is signed in)
    /// </summary>
    /// <param name="linkIsEncrypted">Whether only the host can read what this link carries: TLS, a radio that encrypts, a paired device, or this same device</param>
    /// <exception cref="HubException">The link isn't encrypted and the app didn't call AllowUnencryptedToken</exception>
    public async Task<string?> Get(bool linkIsEncrypted, CancellationToken cancellationToken)
    {
        this.encrypted = linkIsEncrypted;
        if (!linkIsEncrypted && !this.allowUnencrypted)
            throw new HubException("This link isn't encrypted, so the access token would be readable by others. Use https, or pair the devices - or call AllowUnencryptedToken() to send it anyway");

        var token = await this.get(cancellationToken).ConfigureAwait(false);
        if (token?.Length > MaxLength)
            throw new HubException($"The access token is longer than {MaxLength} characters");

        return token;
    }


    // over the link the last one went over
    internal async Task<byte[]?> Refresh(CancellationToken cancellationToken)
        => await this.Get(this.encrypted, cancellationToken).ConfigureAwait(false) is { } token ? Encoding.UTF8.GetBytes(token) : null;
}
