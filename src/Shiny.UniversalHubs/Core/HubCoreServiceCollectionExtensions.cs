using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs;

internal static class HubCoreServiceCollectionExtensions
{
    /// <summary>
    /// Adjusts the app-wide protocol limits - AddUniversalServer's Protocol and AddUniversalHubClient's Protocol call it
    /// </summary>
    public static IServiceCollection ConfigureHubProtocol(this IServiceCollection services, Action<HubProtocolOptions> configure)
    {
        services.AddHubCore();
        services.AddSingleton<IConfigureHubProtocol>(new ConfigureHubProtocol(configure));
        return services;
    }


    /// <summary>
    /// Registers the shared protocol services. Called by AddUniversalServer / AddUniversalHubClient.
    /// </summary>
    public static IServiceCollection AddHubCore(this IServiceCollection services)
    {
        services.TryAddSingleton(sp =>
        {
            var options = new HubProtocolOptions();
            foreach (var c in sp.GetServices<IConfigureHubProtocol>())
                c.Configure(options);
            return options;
        });
        services.TryAddSingleton(sp => new HubPairings(sp.GetService<IHubKeyStore>(), sp.GetService<ILoggerFactory>()?.CreateLogger<HubPairings>()));
        services.TryAddSingleton<IHubPairings>(sp => sp.GetRequiredService<HubPairings>());
        services.TryAddSingleton<IHubSerializer>(sp => new JsonHubSerializer(sp.GetService<ISerializer>()));
        // the app's IMeterFactory when it has one (AddMetrics), so this container's instruments are its own
        services.TryAddSingleton(HubMetrics.Create);
        // a host and the clients in the same app share it - clients leave the host's own advertisement out of discovery
        return services;
    }
}


internal interface IConfigureHubProtocol
{
    void Configure(HubProtocolOptions options);
}

internal sealed class ConfigureHubProtocol(Action<HubProtocolOptions> action) : IConfigureHubProtocol
{
    public void Configure(HubProtocolOptions options) => action(options);
}
