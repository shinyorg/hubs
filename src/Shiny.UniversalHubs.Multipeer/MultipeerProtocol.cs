using System.Text;
using System.Text.RegularExpressions;

namespace Shiny.UniversalHubs;

/// <summary>
/// What is Multipeer's own: the service type and the advertisement (discoveryInfo) keys. One MCSession per hub
/// connection carries <see cref="PeerProtocol"/> messages; files ride Multipeer resources named by
/// <see cref="PeerProtocol.FileResourcePrefix"/>.
/// </summary>
public static partial class MultipeerProtocol
{
    // advertisement (discoveryInfo) keys - the same as the mDNS TXT keys
    public const string InfoProtocol = UniversalHubProtocol.TxtProtocol;
    public const string InfoHostId = UniversalHubProtocol.TxtHostId;
    public const string InfoName = UniversalHubProtocol.TxtName;
    public const string InfoHubs = UniversalHubProtocol.TxtHubs;

    /// <summary>
    /// Throws unless <paramref name="serviceType"/> is a Multipeer service type: 1-15 characters of lowercase ASCII letters,
    /// digits and hyphens, with at least one letter and no leading, trailing or doubled hyphen. It must differ from the
    /// hubs' mDNS service types - Multipeer advertises over Bonjour as <c>_{serviceType}._tcp</c> too.
    /// </summary>
    public static void ValidateServiceType(string serviceType)
    {
        if (String.IsNullOrWhiteSpace(serviceType) || !ServiceTypeRegex().IsMatch(serviceType) || serviceType.Contains("--", StringComparison.Ordinal) || !serviceType.Any(Char.IsAsciiLetterLower))
            throw new ArgumentException($"'{serviceType}' is not a Multipeer service type - expected 1-15 lowercase letters, digits and hyphens, like mygame-mc", nameof(serviceType));
    }

    /// <summary>
    /// The NSBonjourServices entries an iOS / macOS app needs for <paramref name="serviceType"/>
    /// </summary>
    public static IReadOnlyList<string> BonjourServices(string serviceType) => [$"_{serviceType}._tcp", $"_{serviceType}._udp"];

    /// <summary>
    /// The invitation's context: which hub the client wants, so the host's acceptor knows before it answers, and the app's own
    /// bytes. A host older than this ignores it; a client older than this sends none.
    /// <code>
    /// [0]     PeerProtocol.Version
    /// [1]     hub name length, then the hub name (ASCII)
    /// [..]    the app's context bytes (MultipeerClientOptions.InvitationContext), to the end
    /// </code>
    /// </summary>
    internal static byte[] EncodeInvitation(string hubName, byte[]? context)
    {
        var name = Encoding.UTF8.GetBytes(hubName);
        if (name.Length > byte.MaxValue)
            throw new ArgumentException("The hub name is too long for a Multipeer invitation", nameof(hubName));

        var buffer = new byte[2 + name.Length + (context?.Length ?? 0)];
        buffer[0] = PeerProtocol.Version;
        buffer[1] = (byte)name.Length;
        name.CopyTo(buffer, 2);
        context?.CopyTo(buffer, 2 + name.Length);
        return buffer;
    }


    /// <summary>
    /// The hub and the app's bytes from an invitation's context - both null when there is none, or it isn't one of ours
    /// </summary>
    internal static (string? HubName, byte[]? Context) DecodeInvitation(byte[]? data)
    {
        if (data == null || data.Length < 2 || data[0] != PeerProtocol.Version || data.Length < 2 + data[1])
            return (null, null);

        var name = Encoding.UTF8.GetString(data, 2, data[1]);
        var rest = data.Length - 2 - data[1];
        return (name.Length == 0 ? null : name, rest == 0 ? null : data[(2 + data[1])..]);
    }


    [GeneratedRegex("^[a-z0-9](?:[a-z0-9-]{0,13}[a-z0-9])?$")]
    private static partial Regex ServiceTypeRegex();
}
