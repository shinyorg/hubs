using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Shiny.UniversalHubs;

namespace Shiny.UniversalHubs.Tests;

/// <summary>
/// IUniversalHubClientFactory: several clients of one hub contract, each its own connection
/// </summary>
public class ClientFactoryTests
{
    const string ServiceType = "factory-mc";
    const string HubName = "other";


    [Fact]
    public async Task EachClientIsItsOwnConnection()
    {
        var network = new FakeMultipeerNetwork();
        await using var host = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IMultipeerLink>(network)
            .AddUniversalServer(server => server
                .Multipeer(ServiceType, o => o.DisplayName = "Host")
                .AddHub<OtherHub>(HubName, h => h.UseMultipeer()))
            .BuildServiceProvider();
        await host.GetRequiredService<IUniversalHubHost>().Start(TestContext.Current.CancellationToken);

        await using var app = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IMultipeerLink>(network)
            .AddUniversalHubClientFactory<IOtherHub>(HubName, o => o.UseMultipeer(ServiceType))
            .BuildServiceProvider();
        var factory = app.GetRequiredService<IUniversalHubClientFactory<IOtherHub>>();
        Assert.Equal(HubName, factory.HubName);

        var first = factory.Create();
        var second = factory.Create();
        Assert.NotSame(first, second);

        var seen = await first.DiscoverAll().FirstAsync(x => x.Transports.Count > 0).ToTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await first.Connect(seen, cancellationToken: TestContext.Current.CancellationToken);
        await second.Connect(seen, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("pong", await first.Hub.Ping());
        Assert.Equal("pong", await second.Hub.Ping());
        Assert.Equal(2, host.GetRequiredService<IHubContext<OtherHub>>().ConnectedClients.Count);

        await first.Disconnect();
        Assert.Equal(HubClientStatus.Connected, second.Status);
        Assert.Equal("pong", await second.Hub.Ping());
        await second.Disconnect();
    }


    [Fact]
    public void RegistrationMistakesThrow()
    {
        var services = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(() => services.AddUniversalHubClientFactory<IOtherHub>(HubName, _ => { }));

        services.AddUniversalHubClientFactory<IOtherHub>(HubName, o => o.UseMultipeer(ServiceType));
        Assert.Throws<InvalidOperationException>(() => services.AddUniversalHubClientFactory<IOtherHub>(HubName, o => o.UseMultipeer(ServiceType)));
    }
}
