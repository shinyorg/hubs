using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs;

public static class MultipeerExtensions
{
    /// <summary>
    /// Also serves the universal server's hubs over Apple's MultipeerConnectivity, advertised under
    /// <paramref name="serviceType"/>. Apple devices then reach the host with no shared network at all, at Wi-Fi speed.
    /// <c>Start()</c> includes it; on platforms without MultipeerConnectivity it is skipped.
    /// <code>
    /// services.AddUniversalServer(server => server
    ///     .Multipeer("unigame-mc")
    ///     .AddHub&lt;GameHub&gt;(CharacteristicUuid, "_unigame._tcp"));
    /// </code>
    /// The app's Info.plist needs <c>_unigame-mc._tcp</c> and <c>_unigame-mc._udp</c> in NSBonjourServices, and an
    /// NSLocalNetworkUsageDescription - without them discovery silently finds nothing.
    /// </summary>
    /// <param name="server">The universal server being set up</param>
    /// <param name="serviceType">
    /// 1-15 lowercase letters, digits and hyphens. One per host, like the BLE service UUID - every hub is listed in its
    /// advertisement. It must not be the name in any hub's mDNS service type (<c>unigame</c> for <c>_unigame._tcp</c>):
    /// Multipeer advertises over Bonjour too.
    /// </param>
    /// <param name="configure">The host's Multipeer display name</param>
    public static UniversalServerBuilder Multipeer(this UniversalServerBuilder server, string serviceType, Action<MultipeerHostOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(server);
        MultipeerProtocol.ValidateServiceType(serviceType);

        var options = new MultipeerHostOptions(serviceType);
        configure?.Invoke(options);

        if (server.IsSetUp<MultipeerHostTransport>())
            throw new InvalidOperationException("Multipeer can only be set up once per universal server");

        server.TransportOptions[typeof(MultipeerHostTransport)] = options;
        server.SetUpTransport<MultipeerHostTransport>((services, _) =>
        {
            services.AddMultipeerLink();
            services.AddSingleton(options);
            services.AddSingleton(sp => new MultipeerHostTransport(
                sp,
                sp.GetRequiredService<IMultipeerLink>(),
                options,
                sp.GetRequiredService<UniversalServerOptions>(),
                sp.GetService<ILogger<MultipeerHostTransport>>()
            ));
            services.AddSingleton<IHubTransport>(sp => sp.GetRequiredService<MultipeerHostTransport>());
        });
        return server;
    }


    /// <summary>
    /// Serves this hub over Multipeer too - set the transport up once on the server with server.Multipeer(...)
    /// </summary>
    public static UniversalHubBuilder UseMultipeer(this UniversalHubBuilder hub)
    {
        ArgumentNullException.ThrowIfNull(hub);
        hub.Use<MultipeerHostTransport>(new MultipeerHubSettings());
        return hub;
    }


    /// <summary>
    /// Also finds hosts over Apple's MultipeerConnectivity and connects through it - the host's
    /// <c>server.Multipeer(serviceType)</c>. <c>DiscoverAll</c> and <c>Connect</c> include it; it is tried after Wi-Fi and
    /// before BLE. Needs the same NSBonjourServices entries as the host.
    /// <code>
    /// services.AddUniversalHubClient&lt;IGameHub&gt;(CharacteristicUuid, "_unigame._tcp", o => o.Multipeer("unigame-mc"));
    /// </code>
    /// </summary>
    public static UniversalHubClientOptions UseMultipeer(this UniversalHubClientOptions options, string serviceType, Action<MultipeerClientOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        MultipeerProtocol.ValidateServiceType(serviceType);
        var mc = new MultipeerClientOptions(serviceType);
        configure?.Invoke(mc);

        return options.UseTransport(
            sp => new MultipeerClientTransport(
                sp.GetRequiredService<IMultipeerLink>(),
                mc,
                sp.GetService<ILoggerFactory>()
            ),
            services => services.AddMultipeerLink()
        );
    }


    /// <summary>
    /// Hosts and connects over Apple's MultipeerConnectivity. Skipped on platforms without it.
    /// </summary>
    /// <param name="serviceType">
    /// <c>{name}-mc</c> unless given, or what <c>server.Multipeer(...)</c> was - it can't be the mDNS name, as Multipeer uses
    /// Bonjour too. iOS apps list <c>_{serviceType}._tcp</c> and <c>_{serviceType}._udp</c> in NSBonjourServices.
    /// </param>
    /// <param name="displayName">This device's Multipeer name</param>
    public static T UseMultipeer<T>(this T builder, string? serviceType = null, string? displayName = null) where T : class, ITwoWayTransportBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        var known = (builder.Server.TransportOptions.GetValueOrDefault(typeof(MultipeerHostTransport)) as MultipeerHostOptions)?.ServiceType;
        var type = serviceType ?? known ?? $"{builder.Name}-mc";
        if (known != null && known != type)
            throw new InvalidOperationException($"The server's Multipeer service type is {known}, not {type} - a device has one");
        if (known == null)
            builder.Server.Multipeer(type, o => o.DisplayName = displayName);

        builder.AddTransport(hub => hub.UseMultipeer(), client => client.UseMultipeer(type, o => o.DisplayName = displayName ?? o.DisplayName));
        return builder;
    }


    static void AddMultipeerLink(this IServiceCollection services)
    {
#if IOS || MACCATALYST || MACOS
        services.TryAddSingleton<IMultipeerLink, AppleMultipeerLink>();
#else
        services.TryAddSingleton<IMultipeerLink, UnsupportedMultipeerLink>();
#endif
    }
}


public sealed class MultipeerHostOptions
{
    internal MultipeerHostOptions(string serviceType) => this.ServiceType = serviceType;

    /// <summary>
    /// The Multipeer service type the host advertises under
    /// </summary>
    public string ServiceType { get; }

    /// <summary>
    /// The host's Multipeer display name - the BLE local name unless set. At most 63 UTF-8 bytes; longer is cut.
    /// </summary>
    public string? DisplayName { get; set; }

    /// <summary>
    /// Ask the app's acceptor when the inviting peer presents its certificate (MCSession's certificate check) rather than at
    /// the invitation, so it can decide on the chain (<see cref="MultipeerAcceptEvidence.CertificateChain"/>; empty when
    /// the peer presented none). The invitation is accepted into a session first, but no hub session exists until the
    /// acceptor says yes, and refusing the certificate ends the MCSession before it connects. Off, the acceptor decides at
    /// the invitation and refuses it outright.
    /// </summary>
    public bool VerifyCertificates { get; set; }

    /// <summary>
    /// The host's own MCSession identity, for peers that verify it: a <c>SecIdentity</c>, then any intermediate
    /// <c>SecCertificate</c>s (Apple's securityIdentity array). Null for none.
    /// </summary>
    public IReadOnlyList<object>? SecurityIdentity { get; set; }
}


public sealed class MultipeerClientOptions
{
    internal MultipeerClientOptions(string serviceType) => this.ServiceType = serviceType;

    /// <summary>
    /// The Multipeer service type to browse - the host's
    /// </summary>
    public string ServiceType { get; }

    /// <summary>
    /// How long the host gets to accept the invitation and connect before the next transport is tried
    /// </summary>
    public TimeSpan InviteTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// This device's Multipeer display name, which the host sees as <see cref="MultipeerPeer.DisplayName"/>. The hub client
    /// name travels in the handshake as usual - this is only the radio's. "Hub client" unless set.
    /// </summary>
    public string? DisplayName { get; set; }

    /// <summary>
    /// Bytes sent with every invitation, for the host's acceptor (<see cref="MultipeerAcceptEvidence.Context"/>) - a pairing
    /// code, a signed token. They travel before the session is encrypted, so don't put a secret in them that a signature or
    /// the hub handshake couldn't stand in for. Keep them small. Null for none.
    /// </summary>
    public byte[]? InvitationContext { get; set; }

    /// <summary>
    /// This device's MCSession identity, which a host with <see cref="MultipeerHostOptions.VerifyCertificates"/> sees as
    /// <see cref="MultipeerAcceptEvidence.CertificateChain"/>: a <c>SecIdentity</c>, then any intermediate
    /// <c>SecCertificate</c>s (Apple's securityIdentity array). Null for none.
    /// </summary>
    public IReadOnlyList<object>? SecurityIdentity { get; set; }
}


internal static class MultipeerNames
{
    /// <summary>
    /// MCPeerID display names are at most 63 UTF-8 bytes - cut on a character boundary
    /// </summary>
    public static string Truncate(string name)
    {
        if (String.IsNullOrWhiteSpace(name))
            return "Hub peer";

        var max = 63;
        if (Encoding.UTF8.GetByteCount(name) <= max)
            return name;

        var builder = new StringBuilder();
        var bytes = 0;
        foreach (var rune in name.EnumerateRunes())
        {
            bytes += rune.Utf8SequenceLength;
            if (bytes > max)
                break;
            builder.Append(rune.ToString());
        }
        return builder.ToString();
    }
}


/// <summary>
/// What a hub was told by UseMultipeer - nothing beyond that it is served over Multipeer
/// </summary>
internal sealed record MultipeerHubSettings;


/// <summary>
/// A client's MultipeerConnectivity peer - <c>connection.MultipeerPeer()</c> in a hub
/// </summary>
/// <param name="DisplayName">The name the client's device connected under - the hub's own client name is <see cref="HubConnectedClient.Name"/></param>
public sealed record MultipeerPeer(string DisplayName);


/// <summary>
/// What a Multipeer invitation brings to the app's acceptor - <c>context.Multipeer()</c>
/// </summary>
/// <param name="DisplayName">The inviting peer's display name - anyone can pick any name, so it identifies nothing on its own</param>
/// <param name="Context">The client's own invitation bytes (<see cref="MultipeerClientOptions.InvitationContext"/>) - null for none</param>
/// <param name="CertificateChain">
/// The certificates the peer presented (DER, leaf first - <c>X509CertificateLoader.LoadCertificate</c> reads one) when the
/// host verifies certificates (<see cref="MultipeerHostOptions.VerifyCertificates"/>): empty when it presented none, null
/// when the host didn't ask
/// </param>
public sealed record MultipeerAcceptEvidence(string DisplayName, byte[]? Context, IReadOnlyList<byte[]>? CertificateChain);


public static class MultipeerPeerConnectionExtensions
{
    /// <summary>
    /// The Multipeer invitation that wants in, for the app's acceptor - null on the other transports
    /// </summary>
    public static MultipeerAcceptEvidence? Multipeer(this HubAcceptContext context) => context.Get<MultipeerAcceptEvidence>();

    /// <summary>
    /// The MultipeerConnectivity peer the client is connected through - null on the other transports
    /// </summary>
    public static MultipeerPeer? MultipeerPeer(this HubConnection connection) => connection.Get<MultipeerPeer>();
}
