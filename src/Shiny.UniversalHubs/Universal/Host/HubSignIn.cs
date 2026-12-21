using System.Globalization;
using System.Security.Claims;

namespace Shiny.UniversalHubs;

/// <summary>
/// Turns a client's access token into a user, on every transport. Register one with <c>server.Authenticate(...)</c>.
/// </summary>
public interface IHubAuthenticator
{
    /// <summary>
    /// Who <paramref name="token"/> belongs to - null to refuse the client. Runs when a client connects, when it comes back
    /// after a dropped link, and for the new token it is asked for before this one expires. An exception refuses it too.
    /// </summary>
    ValueTask<HubSignIn?> Authenticate(string token, CancellationToken cancellationToken);
}


/// <summary>
/// A signed-in user, and until when. A <see cref="ClaimsPrincipal"/> converts to one by itself.
/// </summary>
/// <param name="User">Must be authenticated: its identity needs an authentication type (<c>new ClaimsIdentity(claims, "MyApp")</c>)</param>
/// <param name="Expires">
/// When the host asks the client for a new token, shortly before - and disconnects it with
/// <see cref="HubDisconnectReason.SignInExpired"/> when none comes. Null for never.
/// </param>
public sealed record HubSignIn(ClaimsPrincipal User, DateTimeOffset? Expires = null)
{
    /// <summary>
    /// With <see cref="Expires"/> from the user's <c>exp</c> claim, if it has one - a JWT's expiry
    /// </summary>
    public static implicit operator HubSignIn?(ClaimsPrincipal? user) => user == null ? null : new(user, ReadExpiry(user));


    static DateTimeOffset? ReadExpiry(ClaimsPrincipal user)
        => Int64.TryParse(user.FindFirst("exp")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds < 253402300800
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;
}


/// <summary>
/// An authenticator written as a function
/// </summary>
internal sealed class DelegateHubAuthenticator(Func<string, CancellationToken, Task<HubSignIn?>> authenticate) : IHubAuthenticator
{
    public ValueTask<HubSignIn?> Authenticate(string token, CancellationToken cancellationToken) => new(authenticate(token, cancellationToken));
}
