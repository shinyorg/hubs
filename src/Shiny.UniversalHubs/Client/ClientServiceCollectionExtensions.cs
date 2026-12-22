using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs;

internal static class ClientServiceCollectionExtensions
{
    /// <summary>
    /// What every hub client needs - the protocol, the serializer and the services proxies are created with - without a
    /// proxy or a transport. AddUniversalHubClient calls it; so does a client created at runtime (dynamic hub clients).
    /// </summary>
    public static IServiceCollection AddHubClientCore(this IServiceCollection services)
    {
        services.AddHubCore();
        services.TryAddSingleton(sp => new HubClientServices(
            sp.GetRequiredService<HubProtocolOptions>(),
            [sp.GetRequiredService<IHubSerializer>(), new JsonHubSerializer(sp.GetService<ISerializer>())],
            sp.GetService<ILoggerFactory>()
        )
        { Pairings = sp.GetRequiredService<HubPairings>, Metrics = HubMetrics.From(sp) });
        return services;
    }
}
