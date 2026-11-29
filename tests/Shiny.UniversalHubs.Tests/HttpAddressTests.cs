using System.Net;
using Shiny.Net.HttpServer.Discovery;

namespace Shiny.UniversalHubs.Tests;

/// <summary>
/// Which of a host's advertised addresses the HTTP client tries, and in what order - found by the device tests: a Mac with
/// an iPhone on USB advertised its USB link's link-local address first, and the first connect failed on it
/// </summary>
public class HttpAddressTests
{
    static DiscoveredHttpServer Server(string baseHost, params string[] addresses) => new(
        "Host",
        new Uri($"http://{baseHost}:5000/hubs"),
        addresses.Select(IPAddress.Parse).ToList(),
        5000,
        new Dictionary<string, string> { ["hubs"] = "test" }
    );

    static List<string> Order(DiscoveredHttpServer server)
        => HttpClientTransport.Addresses(server).Select(x => x?.ToString() ?? "base").ToList();


    [Fact]
    public void TheBaseAddressGoesFirstWhenItIsRoutable()
        => Assert.Equal(["base", "10.0.0.9", "fe80::1"], Order(Server("192.168.1.20", "192.168.1.20", "fe80::1", "10.0.0.9")));


    [Fact]
    public void ALinkLocalBaseAddressWaitsBehindRoutableOnes()
        => Assert.Equal(
            ["192.168.1.20", "base", "fe80::149e:7da5:d2c9:f68d"],
            Order(Server("169.254.134.247", "169.254.134.247", "fe80::149e:7da5:d2c9:f68d", "192.168.1.20"))
        );


    [Fact]
    public void RoutableAddressesPreferIPv4AndLoopbackIsNeverTried()
        => Assert.Equal(["base", "192.168.1.30", "2001:db8::5", "169.254.1.1"], Order(Server("192.168.1.20", "127.0.0.1", "2001:db8::5", "169.254.1.1", "192.168.1.30")));


    [Fact]
    public void ARediscoveryOnlyCountsWhenItAnswersDifferently()
    {
        var stale = Server("169.254.134.247", "169.254.134.247", "fe80::1");
        Assert.False(HttpClientTransport.IsNewAnswer(stale, Server("169.254.134.247", "169.254.134.247", "fe80::1")));
        Assert.True(HttpClientTransport.IsNewAnswer(stale, Server("169.254.134.247", "169.254.134.247", "fe80::1", "192.168.1.20")));
        Assert.True(HttpClientTransport.IsNewAnswer(stale, Server("192.168.1.20", "192.168.1.20")));
    }
}
