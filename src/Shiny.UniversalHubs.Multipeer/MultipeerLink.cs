namespace Shiny.UniversalHubs;

/// <summary>
/// This device's Multipeer radio. The Apple implementation wraps MultipeerConnectivity; tests use an in-memory one. The
/// transports above it never see an MC type, so everything except the radio runs (and is tested) on plain .NET.
/// </summary>
internal interface IMultipeerLink
{
    /// <summary>
    /// False where there is no MultipeerConnectivity (Android, Windows, Linux)
    /// </summary>
    bool IsSupported { get; }

    /// <summary>
    /// Advertises this device as <paramref name="displayName"/> under <paramref name="serviceType"/>. Each invitation is put
    /// to <see cref="MultipeerAdvertising.Accept"/> - before it is answered, or (VerifyCertificates) when the peer presents
    /// its certificate - and an accepted one becomes a session of its own, handed to <see cref="MultipeerAdvertising.Accepted"/>.
    /// Dispose to stop advertising; sessions already accepted carry on.
    /// </summary>
    IDisposable Advertise(string serviceType, string displayName, IReadOnlyDictionary<string, string> info, MultipeerAdvertising advertising);

    /// <summary>
    /// Peers advertising <paramref name="serviceType"/> as they appear and go, browsing as <paramref name="displayName"/>.
    /// Dispose the subscription to stop browsing.
    /// </summary>
    IObservable<MultipeerSighting> Browse(string serviceType, string displayName);

    /// <summary>
    /// Invites <paramref name="peer"/> (a <see cref="MultipeerSighting.Peer"/>) into a new session and waits until it is
    /// connected. The invitation comes from the browser that saw the peer, under that browser's display name.
    /// </summary>
    Task<IPeerConnection> Connect(object peer, MultipeerInvite invite, TimeSpan timeout, CancellationToken cancellationToken);
}


/// <summary>
/// How a host answers invitations
/// </summary>
/// <param name="Accept">Decides an invitation - the app's acceptor</param>
/// <param name="Accepted">An accepted invitation's session, with what the acceptor said</param>
/// <param name="VerifyCertificates">Decide when the peer presents its certificate (MCSession's certificate check), not at the invitation</param>
/// <param name="SecurityIdentity">The host's MCSession identity: a SecIdentity, then any intermediate SecCertificates - null for none</param>
internal sealed record MultipeerAdvertising(
    Func<MultipeerInvitation, Task<HubAcceptResult>> Accept,
    Action<IPeerConnection, HubAcceptResult> Accepted,
    bool VerifyCertificates = false,
    IReadOnlyList<object>? SecurityIdentity = null
);


/// <summary>
/// An invitation, as the host decides it
/// </summary>
/// <param name="DisplayName">The inviting peer's display name</param>
/// <param name="Context">The invitation's context bytes, as sent - null for none</param>
/// <param name="Certificates">The peer's certificate chain (DER) when the host verifies certificates - empty when it presented none, null when not asked</param>
internal sealed record MultipeerInvitation(string DisplayName, byte[]? Context, IReadOnlyList<byte[]>? Certificates);


/// <summary>
/// What a client invites with
/// </summary>
/// <param name="Context">The invitation's context bytes (<see cref="MultipeerProtocol.EncodeInvitation"/>)</param>
/// <param name="SecurityIdentity">The client's MCSession identity - null for none</param>
internal sealed record MultipeerInvite(byte[]? Context, IReadOnlyList<object>? SecurityIdentity = null);


/// <summary>
/// A peer seen while browsing
/// </summary>
/// <param name="Peer">The native peer - pass it back to <see cref="IMultipeerLink.Connect"/></param>
/// <param name="DisplayName">Its display name</param>
/// <param name="Info">What it advertises; null when it has gone</param>
internal sealed record MultipeerSighting(object Peer, string DisplayName, IReadOnlyDictionary<string, string>? Info);



/// <summary>
/// Where there is no MultipeerConnectivity
/// </summary>
internal sealed class UnsupportedMultipeerLink : IMultipeerLink
{
    public bool IsSupported => false;

    public IDisposable Advertise(string serviceType, string displayName, IReadOnlyDictionary<string, string> info, MultipeerAdvertising advertising)
        => throw new PlatformNotSupportedException("MultipeerConnectivity is only available on iOS, Mac Catalyst and macOS");

    public IObservable<MultipeerSighting> Browse(string serviceType, string displayName)
        => throw new PlatformNotSupportedException("MultipeerConnectivity is only available on iOS, Mac Catalyst and macOS");

    public Task<IPeerConnection> Connect(object peer, MultipeerInvite invite, TimeSpan timeout, CancellationToken cancellationToken)
        => throw new PlatformNotSupportedException("MultipeerConnectivity is only available on iOS, Mac Catalyst and macOS");
}
