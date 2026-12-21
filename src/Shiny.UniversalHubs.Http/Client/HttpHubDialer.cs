using System.Net;
using System.Net.Sockets;
using System.Reactive.Linq;
using Microsoft.Extensions.Logging;
using Shiny.Net.HttpServer.Discovery;

namespace Shiny.UniversalHubs;

/// <summary>
/// What both HTTP client transports share: browsing mDNS for hosts that list the hub (under their own TXT key), trying a
/// host's addresses in turn, and looking a host that moved up again. Each transport opens its own kind of link.
/// </summary>
/// <param name="txtKey">The TXT key listing the hubs this transport reaches: <c>hubs</c> (WebSockets) or <c>sse</c></param>
/// <param name="open">Opens a link to a hub, given its URL under the server's base address</param>
internal sealed class HttpHubDialer(
    string displayName,
    string txtKey,
    HttpClientTransportOptions options,
    Lazy<IHttpServerLocator?> locator,
    ILoggerFactory? loggerFactory,
    IServiceProvider? services,
    ILogger? logger,
    Func<Uri, int, CancellationToken, Task<IPeerConnection>> open
)
{
    /// <summary>
    /// TLS, or never leaves this device
    /// </summary>
    public static bool IsPrivate(Uri uri) => uri.Scheme is "https" or "wss" || uri.IsLoopback;


    public IObservable<HubHostSighting> Discover(HubClientContext client) => Observable.Create<HubHostSighting>(async (observer, ct) =>
    {
        // a browser (Blazor WebAssembly) has no UDP, so no mDNS: it connects by address only (HttpHubHost.FromUrl), and the
        // mDNS stack is never even resolved
        if (OperatingSystem.IsBrowser() || locator.Value is not { } wifi)
            return;

        await LocalNetworkAccess.Ensure(services).ConfigureAwait(false);
        try
        {
            await foreach (var e in wifi.WatchAsync(options.ServiceType, ct).ConfigureAwait(false))
            {
                if (this.Serves(client.HubName, e.Server))
                {
                    var name = e.Server.TxtRecords.TryGetValue(UniversalHubProtocol.TxtName, out var n) ? n : e.Server.InstanceName;
                    var hostId = e.Server.TxtRecords.TryGetValue(UniversalHubProtocol.TxtHostId, out var id) ? id : null;
                    observer.OnNext(new HubHostSighting(name, e.Found ? hostId : null, e.Found ? new HttpHubEndpoint(e.Server) : null));
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    });


    /// <summary>
    /// A host that restarted listens on a new port, and when it was killed it never said goodbye, so mDNS can still hand
    /// out its old address. When no address answers, look the host up again by name and try what it advertises now.
    /// </summary>
    public async Task Connect(HubClientContext client, HubHostInfo host, CancellationToken cancellationToken)
    {
        var server = host.Endpoint<HttpHubEndpoint>()?.Server ?? throw new HubException($"{host.Name} was not seen over HTTP");
        await LocalNetworkAccess.Ensure(services).ConfigureAwait(false);
        try
        {
            await this.ConnectHttp(client, server, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!UniversalHubClientErrors.IsRefusal(ex) && !cancellationToken.IsCancellationRequested)
        {
            var fresh = await this.Rediscover(client.HubName, server, cancellationToken).ConfigureAwait(false);
            if (fresh == null)
                throw;

            logger?.LogInformation("{Host} moved to {Address} - retrying there", server.InstanceName, fresh.BaseAddress);
            await this.ConnectHttp(client, fresh, cancellationToken).ConfigureAwait(false);
        }
    }


    async Task<DiscoveredHttpServer?> Rediscover(string hubName, DiscoveredHttpServer stale, CancellationToken cancellationToken)
    {
        // an address the app was given (HttpHubHost.FromUrl) has no advertisement to look up again
        if (stale.TxtRecords.Count == 0 || options.RediscoverTimeout <= TimeSpan.Zero || OperatingSystem.IsBrowser() || locator.Value is not { } wifi)
            return null;

        try
        {
            // wait for an answer that differs from the one that failed - the first answer is often that same one again
            // (a Mac's mDNS record can resolve to the USB link to a plugged-in iPhone before its Wi-Fi address shows up)
            return await wifi.FindFirstAsync(
                options.ServiceType,
                options.RediscoverTimeout,
                x => x.InstanceName.Equals(stale.InstanceName, StringComparison.OrdinalIgnoreCase) && this.Serves(hubName, x) && IsNewAnswer(stale, x),
                cancellationToken
            ).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger?.LogDebug(ex, "Could not look {Host} up again", stale.InstanceName);
            return null;
        }
    }


    async Task ConnectHttp(HubClientContext client, DiscoveredHttpServer server, CancellationToken cancellationToken)
    {
        var errors = new List<Exception>();
        var maxMessageSize = Math.Max(options.MaxMessageSize, client.Client.Services.Options.MaxPayloadSize + 64 * 1024);
        foreach (var address in Addresses(server))
        {
            var baseUri = address == null ? server.BaseAddress : server.BaseAddressFor(address);
            var hubUri = new Uri($"{baseUri.ToString().TrimEnd('/')}/{Uri.EscapeDataString(client.HubName)}");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(options.ConnectTimeout);
            IPeerConnection? connection = null;
            try
            {
                connection = await open(hubUri, maxMessageSize, timeout.Token).ConfigureAwait(false);
                var opened = connection;
                await client.Connect(
                    events => new PeerHubTransport(
                        displayName,
                        opened,
                        events,
                        client.HubName,
                        loggerFactory?.CreateLogger<PeerHubTransport>(),
                        // a resume opens a new link to the same address
                        client.ConnectOptions.AutomaticReconnect ? ct => open(hubUri, maxMessageSize, ct) : null,
                        // comparing pairing codes takes a person as long as it takes
                        asking: () => timeout.CancelAfter(Timeout.InfiniteTimeSpan)
                    ),
                    timeout.Token
                ).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (UniversalHubClientErrors.IsRefusal(ex) || cancellationToken.IsCancellationRequested)
            {
                connection?.Dispose();
                throw;
            }
            catch (Exception ex)
            {
                connection?.Dispose();
                logger?.LogDebug(ex, "{Uri} did not answer", hubUri);
                errors.Add(ex);
            }
        }
        throw errors.Count == 1 ? errors[0] : new AggregateException("No address of the host answered", errors);
    }


    public bool Serves(string hubName, DiscoveredHttpServer server)
    {
        if (!server.TxtRecords.TryGetValue(txtKey, out var hubs))
            return false;

        if (!hubs.Split(',').Any(x => x.Trim().Equals(hubName, StringComparison.OrdinalIgnoreCase)))
            return false;

        if (server.TxtRecords.TryGetValue(UniversalHubProtocol.TxtProtocol, out var proto) && proto != UniversalHubProtocol.Version.ToString())
        {
            logger?.LogInformation("Ignoring {Host}: it speaks UniversalHubs protocol {Protocol}", server.InstanceName, proto);
            return false;
        }
        return true;
    }


    /// <summary>
    /// The addresses to try, in order - null is the advertised base address. Link-local ones (169.254.x.x, fe80::) go last:
    /// a host often has one on a link the client can't use (a Mac's USB link to a plugged-in iPhone), and mDNS can
    /// advertise it first. Of the rest, IPv4 goes ahead of IPv6.
    /// </summary>
    internal static IEnumerable<IPAddress?> Addresses(DiscoveredHttpServer server)
    {
        var baseHost = server.BaseAddress.Host.Trim('[', ']');
        var baseIsLinkLocal = IPAddress.TryParse(baseHost, out var baseIp) && IsLinkLocal(baseIp);

        var others = server.Addresses
            .Where(x => !x.Equals(IPAddress.Loopback) && !x.Equals(IPAddress.IPv6Loopback))
            .Where(x => !baseHost.Equals(x.ToString(), StringComparison.OrdinalIgnoreCase))
            .OrderBy(x => IsLinkLocal(x) ? 1 : 0)
            .ThenBy(x => x.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
            .ToList();

        if (!baseIsLinkLocal)
            yield return null;

        foreach (var address in others.Where(x => !IsLinkLocal(x)))
            yield return address;

        if (baseIsLinkLocal)
            yield return null;

        foreach (var address in others.Where(IsLinkLocal))
            yield return address;
    }


    /// <summary>
    /// Whether a fresh mDNS answer could get somewhere the stale one didn't - the same addresses again would only fail
    /// the same way
    /// </summary>
    internal static bool IsNewAnswer(DiscoveredHttpServer stale, DiscoveredHttpServer fresh)
        => fresh.BaseAddress != stale.BaseAddress || !fresh.Addresses.SequenceEqual(stale.Addresses);


    static bool IsLinkLocal(IPAddress address)
    {
        var mapped = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return mapped.AddressFamily == AddressFamily.InterNetwork
            ? mapped.GetAddressBytes() is [169, 254, ..]
            : mapped.IsIPv6LinkLocal;
    }
}
