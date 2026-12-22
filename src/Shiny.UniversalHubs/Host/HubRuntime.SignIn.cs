using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs;

// who a client is: its token, and keeping that current while it is connected
internal sealed partial class HubRuntime
{
    internal const string SignInFirst = "Sign in to use this hub";
    internal const string PairFirst = "This hub only takes paired devices";
    internal const string NotSignedIn = "The host didn't accept your sign-in";
    static readonly TimeSpan MaxRefreshLead = TimeSpan.FromMinutes(1);
    static readonly TimeSpan MaxWait = TimeSpan.FromDays(1);

    /// <summary>
    /// The app's authenticator - null when it has none, and tokens are ignored
    /// </summary>
    public IHubAuthenticator? Authenticator { get; init; }

    /// <summary>
    /// How long the authenticator gets (<see cref="UniversalServerOptions.AcceptTimeout"/>)
    /// </summary>
    public TimeSpan AuthenticateTimeout { get; init; } = TimeSpan.FromSeconds(30);


    /// <summary>
    /// The user behind a token. Never says why it was refused beyond that it was, except to the log - and never the token.
    /// </summary>
    async Task<(HubSignIn? SignIn, string? Rejection)> Authenticate(string? token, CancellationToken cancellationToken)
    {
        if (token == null || this.Authenticator == null)
            return (null, null);
        if (token.Length > HubAccessToken.MaxLength)
            return (null, NotSignedIn);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, this.lifetime.Token);
        if (this.AuthenticateTimeout > TimeSpan.Zero)
            cts.CancelAfter(this.AuthenticateTimeout);

        try
        {
            var signIn = await this.Authenticator.Authenticate(token, cts.Token).AsTask().WaitAsync(cts.Token).ConfigureAwait(false);
            if (signIn == null)
                return (null, NotSignedIn);

            if (signIn.User.Identity?.IsAuthenticated != true)
            {
                this.logger?.LogError("The authenticator returned a user that isn't authenticated - give its ClaimsIdentity an authentication type");
                return (null, NotSignedIn);
            }
            return signIn.Expires <= DateTimeOffset.UtcNow ? (null, NotSignedIn) : (signIn, null);
        }
        catch (Exception ex)
        {
            this.logger?.LogWarning(ex, "The authenticator failed for {Hub}", this.Name);
            return (null, NotSignedIn);
        }
    }


    /// <summary>
    /// Who the client is: its token, else the login its transport has (an HTTP request's), else its paired device
    /// </summary>
    static ClaimsPrincipal? UserOf(HubSignIn? signIn, IHubPeerChannel? channel)
        => signIn?.User
            ?? (channel?.GetFeature(typeof(ClaimsPrincipal)) is ClaimsPrincipal { Identity.IsAuthenticated: true } user ? user : null)
            ?? (DeviceOf(channel) is { } device ? new ClaimsPrincipal(new ClaimsIdentity([new(ClaimTypes.NameIdentifier, device.Id), new(ClaimTypes.Name, device.Name)], "Pairing")) : null);

    internal static PairedDevice? DeviceOf(IHubPeerChannel? channel) => channel?.GetFeature(typeof(PairedDevice)) as PairedDevice;


    /// <summary>
    /// The paired device, or else the one the transport's radio reports
    /// </summary>
    internal static HubDevice? DeviceOfClient(IHubPeerChannel? channel)
    {
        var radio = channel?.GetFeature(typeof(HubDevice)) as HubDevice;
        return DeviceOf(channel) is { } paired ? new HubDevice(paired.Id, true, radio?.RadioId) : radio;
    }


    /// <summary>
    /// A user's id: the standard claims for one, then its name
    /// </summary>
    static string? UserIdOf(ClaimsPrincipal? user) => new[]
    {
        user?.FindFirst(ClaimTypes.NameIdentifier)?.Value,
        user?.FindFirst("sub")?.Value,
        user?.Identity?.Name
    }.FirstOrDefault(x => !String.IsNullOrEmpty(x));


    /// <summary>
    /// A client that signed in with a token and comes back has to have one that is still good, for the same user
    /// </summary>
    async Task<(HubSignIn? SignIn, string? Rejection)> CheckSignIn(HostPeer peer, string? token, CancellationToken cancellationToken)
    {
        if (peer.SignIn is not { } current)
            return (null, null);
        if (token == null)
            return (null, SignInFirst);

        var (signIn, rejection) = await this.Authenticate(token, cancellationToken).ConfigureAwait(false);
        // a user with no id can't be told from another one: it has to sign in again
        if (signIn == null || (UserIdOf(signIn.User) is { } id && id == UserIdOf(current.User)))
            return (signIn, rejection);

        this.logger?.LogWarning("{Client} has a token for another user", peer.Client);
        return (null, NotSignedIn);
    }


    void UseSignIn(HostPeer peer, HubSignIn signIn)
    {
        peer.SignIn = signIn;
        peer.Client!.User = signIn.User;
        if (signIn.Expires != null)
            _ = this.KeepSignedIn(peer, signIn);
    }


    /// <summary>
    /// Asks the client for a new token shortly before the one it has expires, and lets it go when none comes
    /// </summary>
    async Task KeepSignedIn(HostPeer peer, HubSignIn signIn)
    {
        try
        {
            var expires = signIn.Expires!.Value;
            var left = expires - DateTimeOffset.UtcNow;
            var lead = left / 4 > MaxRefreshLead ? MaxRefreshLead : left / 4;
            await WaitUntil(expires - lead, peer.Aborted).ConfigureAwait(false);

            // away: it shows its token when it comes back, and that starts this again
            if (!ReferenceEquals(peer.SignIn, signIn) || peer.IsHeld)
                return;

            var renewed = await this.Renew(peer, lead).ConfigureAwait(false);
            // one that lasts no longer is the old one again
            if (renewed != null && !(renewed.Expires <= expires))
            {
                if (ReferenceEquals(peer.SignIn, signIn))
                    this.UseSignIn(peer, renewed);
                return;
            }

            await WaitUntil(expires, peer.Aborted).ConfigureAwait(false);
            if (ReferenceEquals(peer.SignIn, signIn))
                await this.Disconnect(peer.Id, new HubDisconnect(HubDisconnectReason.SignInExpired)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // it left
        }
        catch (Exception ex)
        {
            this.logger?.LogWarning(ex, "Could not renew {Client}'s sign-in", peer.Client);
        }
    }


    async Task<HubSignIn?> Renew(HostPeer peer, TimeSpan patience)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(peer.Aborted, this.lifetime.Token);
        cts.CancelAfter(patience);
        try
        {
            if (!peer.Client!.AcceptsClientCalls)
                return null;

            Task<ReadOnlyMemory<byte>> answer;
            await peer.SendLock.WaitAsync(cts.Token).ConfigureAwait(false);
            try
            {
                if (peer.IsHeld || peer.Channel is not { } channel)
                    return null;

                answer = await channel.Call(HubAccessToken.RefreshCall, HubArgumentWriter.Empty, cts.Token).ConfigureAwait(false);
            }
            finally
            {
                peer.SendLock.Release();
            }

            var token = Encoding.UTF8.GetString((await answer.WaitAsync(cts.Token).ConfigureAwait(false)).Span);
            return token.Length == 0 ? null : (await this.CheckSignIn(peer, token, cts.Token).ConfigureAwait(false)).SignIn;
        }
        catch (Exception ex) when (!peer.Aborted.IsCancellationRequested)
        {
            this.logger?.LogInformation(ex, "{Client} has no new token", peer.Client);
            return null;
        }
    }


    // in steps: a timer can't wait for weeks, and a clock that is set changes what is left
    static async Task WaitUntil(DateTimeOffset when, CancellationToken cancellationToken)
    {
        while (when - DateTimeOffset.UtcNow is { } left && left > TimeSpan.Zero)
            await Task.Delay(left > MaxWait ? MaxWait : left, cancellationToken).ConfigureAwait(false);
    }
}
