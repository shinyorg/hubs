using Microsoft.Extensions.DependencyInjection;

namespace Shiny.UniversalHubs.Benchmarks;

public sealed record GamePlayer(Action<Steering> Steer, Func<Task> Leave);


/// <summary>
/// One way of writing the game's hub
/// </summary>
abstract class Game
{
    public virtual bool Ticks => false;
    public abstract void AddHub(UniversalServerBuilder server);
    public abstract void AddClient(IServiceCollection services);
    public abstract Task<GamePlayer> Join(IServiceProvider services, HubHostInfo host, string name, Action<Snapshot> world);

    /// <summary>
    /// Makes the next state and sends it - not for a game that ticks by itself
    /// </summary>
    public abstract void Push(IServiceProvider services, Snapshot snapshot);
}


/// <summary>
/// The same contract and clients over a <see cref="HubGame{TContract}"/>
/// </summary>
sealed class TickingGame : LatestGame
{
    public override bool Ticks => true;

    public override void AddHub(UniversalServerBuilder server)
        => server.AddGame<ArenaGame>("arena", game => game.TickRate(Program.StateHz).UseHttp().Serializer(new MessagePackHubSerializer()));

    public override void Push(IServiceProvider services, Snapshot snapshot) => throw new NotSupportedException();
}


class LatestGame : Game
{
    public override void AddHub(UniversalServerBuilder server)
        => server.AddHub<ArenaHub>("arena", hub => hub.UseHttp().Serializer(new MessagePackHubSerializer()));

    public override void AddClient(IServiceCollection services)
        => services.AddUniversalHubClientFactory<IArenaHub>("arena", o => o.UseHttp().Serializer(new MessagePackHubSerializer()));

    public override async Task<GamePlayer> Join(IServiceProvider services, HubHostInfo host, string name, Action<Snapshot> world)
    {
        var client = services.GetRequiredService<IUniversalHubClientFactory<IArenaHub>>().Create();
        client.Hub.World += world;
        await client.Connect(host, new HubConnectOptions(name));
        return new GamePlayer(client.Hub.Steer, client.Disconnect);
    }

    public override void Push(IServiceProvider services, Snapshot snapshot)
        => _ = Program.Quietly(services.GetRequiredService<IHubContext<ArenaHub>>().Clients.All.World(snapshot));
}


sealed class ClassicGame : Game
{
    public override void AddHub(UniversalServerBuilder server) => server.AddHub<ClassicArenaHub>("arena", hub => hub.UseHttp());

    public override void AddClient(IServiceCollection services) => services.AddUniversalHubClientFactory<IClassicArenaHub>("arena", o => o.UseHttp());

    public override async Task<GamePlayer> Join(IServiceProvider services, HubHostInfo host, string name, Action<Snapshot> world)
    {
        var client = services.GetRequiredService<IUniversalHubClientFactory<IClassicArenaHub>>().Create();
        client.Hub.World += world;
        await client.Connect(host, new HubConnectOptions(name));
        return new GamePlayer(x => _ = Program.Quietly(client.Hub.Steer(x)), client.Disconnect);
    }

    public override void Push(IServiceProvider services, Snapshot snapshot)
        => _ = Program.Quietly(services.GetRequiredService<IHubContext<ClassicArenaHub>>().Clients.All.World(snapshot));
}
