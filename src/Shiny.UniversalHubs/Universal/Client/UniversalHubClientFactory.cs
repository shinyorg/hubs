using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs;

/// <summary>
/// Creates clients of one hub while the app runs - each its own connection, so an app can hold several to the same hub
/// contract at once (one per host it talks to). Every client discovers, connects and calls like the one
/// <c>AddUniversalHubClient</c> registers. Register with <c>services.AddUniversalHubClientFactory&lt;TContract&gt;(hubName, o => ...)</c>.
/// </summary>
public interface IUniversalHubClientFactory<out TContract> where TContract : class
{
    /// <summary>
    /// The name of the hub every client connects to
    /// </summary>
    string HubName { get; }

    /// <summary>
    /// A new, disconnected client with its own transports. Disconnect it when done.
    /// </summary>
    IUniversalHubClient<TContract> Create();
}


public static class UniversalHubClientFactoryExtensions
{
    /// <summary>
    /// Registers <see cref="IUniversalHubClientFactory{TContract}"/>: clients of the hub named <paramref name="hubName"/>,
    /// created while the app runs, each with its own connection, over the transports <paramref name="configure"/> picks.
    /// Use it when one app connects to several hosts of the same hub at once; for one connection use AddUniversalHubClient.
    /// <code>
    /// services.AddUniversalHubClientFactory&lt;IGameHub&gt;("game", o => o.UseHttp("_game._tcp").UseMultipeer("game"));
    /// var client = factory.Create();
    /// </code>
    /// </summary>
    public static IServiceCollection AddUniversalHubClientFactory<TContract>(
        this IServiceCollection services,
        string hubName,
        Action<UniversalHubClientOptions> configure
    ) where TContract : class
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        UniversalServerExtensions.ValidateHubName(hubName);
        if (services.Any(x => x.ServiceType == typeof(IUniversalHubClientFactory<TContract>)))
            throw new InvalidOperationException($"A client factory for {typeof(TContract).Name} is already registered");

        var options = new UniversalHubClientOptions();
        configure(options);
        if (options.TransportCount == 0)
            throw new InvalidOperationException($"The {hubName} client factory isn't set up with any transport - call UseBluetoothLE, UseHttp, UseMultipeer, UseNearby or UseTransport");
        options.ResolvePriority();

        services.AddHubClientCore();
        foreach (var c in options.ProtocolActions)
            services.ConfigureHubProtocol(c);
        foreach (var c in options.ServiceActions)
            c(services);

        services.AddSingleton<IUniversalHubClientFactory<TContract>>(sp => new UniversalHubClientFactory<TContract>(sp, hubName, options));
        return services;
    }
}


internal sealed class UniversalHubClientFactory<TContract>(
    IServiceProvider services,
    string hubName,
    UniversalHubClientOptions options
) : IUniversalHubClientFactory<TContract> where TContract : class
{
    public string HubName => hubName;

    public IUniversalHubClient<TContract> Create()
    {
        var shared = services.GetRequiredService<HubClientServices>();
        var proxyServices = options.HubSerializer is { } own ? new HubClientServices(shared.Options, own, shared.LoggerFactory) : shared;
        var proxy = (IHubProxy<TContract>)HubProxyFactories.Create<TContract>(proxyServices, hubName);
        return new UniversalHubClient<TContract>(
            proxy,
            options,
            () => options.CreateTransports(services),
            services.GetService<ILoggerFactory>(),
            () => services.GetService<UniversalServerOptions>()?.HostId
        );
    }
}
