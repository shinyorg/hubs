using System.Diagnostics;
using System.Text.Json.Serialization;

namespace Shiny.UniversalHubs.Benchmarks;

[UniversalHubContract]
public interface IArenaHub
{
    Task Steer(Steering input);
    event Action<Snapshot> World;
}

public record struct Steering(float X, float Y);
public record struct PlayerState(int Id, float X, float Y, float Angle);

/// <param name="Sent">Stopwatch ticks when the host made it - host and clients share one process, so one clock</param>
public record Snapshot(int Tick, long Sent, PlayerState[] Players);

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
    public Task Steer(Steering input)
    {
        arena.Input();
        return Task.CompletedTask;
    }
}
