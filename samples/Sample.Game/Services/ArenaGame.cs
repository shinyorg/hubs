using Microsoft.Extensions.Logging;
using Shiny.UniversalHubs;

namespace GameSample.Services;

/// <summary>
/// One player, as the host knows them - it never leaves the host
/// </summary>
public sealed class Player(int id, string name)
{
    public int Id => id;
    public string Name => name;
    public float X { get; set; }
    public float Y { get; set; }
    public Steering Input { get; set; }
    public float DashLeft { get; set; }
    public int Score { get; set; }
    public bool IsAway { get; set; }
}


/// <summary>
/// The match: collect gems in a field 1 wide and 1 high. No locks anywhere, as ticks, calls and events never run together.
/// </summary>
public class ArenaGame(ILogger<ArenaGame> logger) : HubGame<IArena, Player>
{
    const float Speed = 0.35f;
    const float DashSpeed = 1.2f;
    const float DashSeconds = 0.15f;
    const float Reach = 0.05f;
    const int GemCount = 5;

    readonly List<Gem> gems = new();
    int lastId;


    protected override void OnStarted()
    {
        for (var i = 0; i < GemCount; i++)
            this.gems.Add(NewGem());
    }


    public Task<Welcome> Join(string name)
    {
        this.Player = new Player(++this.lastId, name) { X = Random.Shared.NextSingle(), Y = Random.Shared.NextSingle() };
        logger.LogInformation("{Name} joined", name);
        return Task.FromResult(new Welcome(this.Player.Id, this.TickRate));
    }


    public void Steer(Steering input)
    {
        // whatever a client sends, nobody is faster than the others
        var length = MathF.Sqrt(input.X * input.X + input.Y * input.Y);
        this.Player.Input = !Single.IsFinite(length) ? default : length > 1 ? new Steering(input.X / length, input.Y / length) : input;
    }


    public void Dash() => this.Player.DashLeft = DashSeconds;


    protected override void OnTick(GameTick tick)
    {
        // an app that was suspended comes back with one very long tick
        var seconds = (float)Math.Min(tick.Delta.TotalSeconds, 0.25);
        foreach (var player in this.Players)
        {
            var speed = player.DashLeft > 0 ? DashSpeed : Speed;
            player.DashLeft -= seconds;
            player.X = Math.Clamp(player.X + player.Input.X * speed * seconds, 0, 1);
            player.Y = Math.Clamp(player.Y + player.Input.Y * speed * seconds, 0, 1);
            this.Collect(player);
        }

        this.Clients.All.World(new Snapshot(
            tick.Time,
            this.Players.Select(x => new PlayerState(x.Id, x.Name, x.X, x.Y, x.Score, x.IsAway)).ToArray(),
            this.gems.ToArray()
        ));
    }


    void Collect(Player player)
    {
        var index = this.gems.FindIndex(x => MathF.Abs(x.X - player.X) < Reach && MathF.Abs(x.Y - player.Y) < Reach);
        if (index >= 0)
        {
            this.gems[index] = NewGem();
            player.Score++;
            this.Clients.All.Scored(player.Name, player.Score);
        }
    }


    static Gem NewGem() => new(Random.Shared.NextSingle(), Random.Shared.NextSingle());


    // their link dropped: they stand still, and may be back
    protected override void OnPlayerDropped(Player player)
    {
        player.Input = default;
        player.IsAway = true;
    }

    protected override void OnPlayerReturned(Player player) => player.IsAway = false;
    protected override void OnPlayerLeft(Player player) => logger.LogInformation("{Name} left with {Score}", player.Name, player.Score);
}
