using System.Net;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace Shiny.UniversalHubs.AotTests;

public record Position(TimeSpan Time, float X);

[JsonSerializable(typeof(Position))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(float))]
partial class RaceJson : JsonSerializerContext;


[UniversalHubContract]
public interface IRace
{
    Task<string> Join(string name);
    void Steer(float speed);

    [HubDelivery(HubDelivery.Latest)]
    event Action<Position> Moved;
}


public sealed class Racer
{
    public float Speed { get; set; }
    public float X { get; set; }
}


public class RaceGame : HubGame<IRace, Racer>
{
    public Task<string> Join(string name)
    {
        this.Player = new Racer();
        return Task.FromResult($"{name}@{this.Match.Code}");
    }

    public void Steer(float speed) => this.Player.Speed = speed;

    protected override void OnTick(GameTick tick)
    {
        foreach (var player in this.Players)
        {
            player.X += player.Speed * (float)tick.Delta.TotalSeconds;
            this.To(player).Moved(new Position(tick.Time, player.X));
        }
    }
}


/// <summary>
/// A game on a real loopback socket: matches, ticks, the clock and the interpolator
/// </summary>
static class GameChecks
{
    public static async Task<int> Run()
    {
        Json.AddContext(RaceJson.Default);
        await using var host = new ServiceCollection()
            .AddLogging()
            .AddUniversalServer(server => server
                .Http(o => o.Advertise = false)
                .HttpServer(http =>
                {
                    http.Options.Address = IPAddress.Loopback;
                    http.Options.Port = 0;
                })
                .AddGame<RaceGame>("race", game => game.TickRate(60).Matches(2).UseHttp()))
            .BuildServiceProvider();
        await host.GetRequiredService<IUniversalHubHost>().Start();
        var address = HttpHubHost.FromUrl(new Uri(host.GetRequiredService<HttpHostTransport>().ListenUrls[0]));

        await using var app = new ServiceCollection()
            .AddLogging()
            .AddUniversalHubClient<IRace>("race", o => o.UseHttp())
            .BuildServiceProvider();
        var client = app.GetRequiredService<IUniversalHubClient<IRace>>();
        try
        {
            var code = await client.CreateMatch(address);
            var view = new Interpolator<Position>(client.Clock, (a, b, t) => b with { X = a.X + (b.X - a.X) * (float)t }, x => x.Time);
            client.Hub.Moved += view.Add;
            var joined = await client.Hub.Join("ann");
            client.Hub.Steer(100);
            for (var i = 0; i < 500 && !(client.Clock.IsSynced && view.Now?.X > 10); i++)
                await Task.Delay(20);

            var seen = await host.GetRequiredService<IGameMatches<RaceGame>>().Run(code, x => x.GetType().Name);
            return Report.Check("Game", joined == $"ann@{code}" && view.Now?.X > 10 && seen == nameof(RaceGame), $"{joined} at {view.Now}");
        }
        catch (Exception ex)
        {
            return Report.Check("Game", false, ex.ToString());
        }
        finally
        {
            await host.GetRequiredService<IUniversalHubHost>().Stop();
        }
    }
}
