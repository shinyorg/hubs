using System.Diagnostics;
using System.Text.Json.Serialization;
using MessagePack;

namespace Shiny.UniversalHubs.Benchmarks;

/// <summary>
/// The contract a game should have: input nobody waits for, and only the newest state
/// </summary>
[UniversalHubContract]
public interface IArenaHub
{
    [HubDelivery(HubDelivery.Latest)]
    void Steer(Steering input);

    [HubDelivery(HubDelivery.Latest)]
    event Action<Snapshot> World;
}

/// <summary>
/// The same without delivery modes, over JSON: every input answered and every state sent - what v3 did
/// </summary>
[UniversalHubContract]
public interface IClassicArenaHub
{
    Task Steer(Steering input);
    event Action<Snapshot> World;
}

[MessagePackObject]
public record struct Steering([property: Key(0)] float X, [property: Key(1)] float Y);

[MessagePackObject]
public record struct PlayerState([property: Key(0)] int Id, [property: Key(1)] float X, [property: Key(2)] float Y, [property: Key(3)] float Angle);

/// <param name="Sent">Stopwatch ticks when the host made it - host and clients share one process, so one clock</param>
[MessagePackObject]
public record Snapshot([property: Key(0)] int Tick, [property: Key(1)] long Sent, [property: Key(2)] PlayerState[] Players);

[JsonSerializable(typeof(Steering))]
[JsonSerializable(typeof(Snapshot))]
partial class ArenaJson : JsonSerializerContext;


public sealed class Arena
{
    int inputs;
    int tick;
    readonly PlayerState[] players = Enumerable.Range(0, Program.Players).Select(i => new PlayerState(i, i * 10.5f, i * 3.25f, 0)).ToArray();

    public int Inputs => Volatile.Read(ref this.inputs);
    public void Input() => Interlocked.Increment(ref this.inputs);

    public Snapshot Step()
    {
        this.tick++;
        for (var i = 0; i < this.players.Length; i++)
            this.players[i] = this.players[i] with { X = this.players[i].X + 0.125f, Angle = this.tick % 360 };

        return new Snapshot(this.tick, Stopwatch.GetTimestamp(), this.players.ToArray());
    }
}


public class ArenaHub(Arena arena) : UniversalHub<IArenaHub>
{
    public void Steer(Steering input) => arena.Input();
}


/// <summary>
/// The same as a <see cref="HubGame{TContract}"/>: calls on the match's loop, and its own ticks
/// </summary>
public class ArenaGame(Arena arena) : HubGame<IArenaHub>
{
    public void Steer(Steering input) => arena.Input();
    protected override void OnTick(GameTick tick) => this.Clients.All.World(arena.Step());
}


public class ClassicArenaHub(Arena arena) : UniversalHub<IClassicArenaHub>
{
    public Task Steer(Steering input)
    {
        arena.Input();
        return Task.CompletedTask;
    }
}
