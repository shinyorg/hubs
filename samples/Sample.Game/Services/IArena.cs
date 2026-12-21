using System.Text.Json.Serialization;
using MessagePack;
using Shiny.UniversalHubs;

namespace GameSample.Services;

[UniversalHubContract]
public interface IArena
{
    /// <summary>
    /// Connecting makes nobody a player, this does
    /// </summary>
    Task<Welcome> Join(string name);

    /// <summary>
    /// Sent at every frame: nobody waits for it, and only the newest matters
    /// </summary>
    [HubDelivery(HubDelivery.Latest)]
    void Steer(Steering input);

    /// <summary>
    /// Nobody waits for this one either, but none may be lost
    /// </summary>
    void Dash();

    event Action<string, int> Scored;

    [HubDelivery(HubDelivery.Latest)]
    event Action<Snapshot> World;
}


[MessagePackObject]
public record Welcome([property: Key(0)] int PlayerId, [property: Key(1)] int TickRate);

/// <summary>
/// Which way, up to 1 long
/// </summary>
[MessagePackObject]
public record struct Steering([property: Key(0)] float X, [property: Key(1)] float Y);

[MessagePackObject]
public record struct PlayerState([property: Key(0)] int Id, [property: Key(1)] string Name, [property: Key(2)] float X, [property: Key(3)] float Y, [property: Key(4)] int Score, [property: Key(5)] bool IsAway);

[MessagePackObject]
public record struct Gem([property: Key(0)] float X, [property: Key(1)] float Y);

/// <param name="Time">When it was, on the host's clock - what the client's Clock tells too</param>
[MessagePackObject]
public record Snapshot([property: Key(0)] TimeSpan Time, [property: Key(1)] PlayerState[] Players, [property: Key(2)] Gem[] Gems)
{
    /// <summary>
    /// The world between two of the host's: players move, everything else is as in the newer one
    /// </summary>
    public static Snapshot Lerp(Snapshot from, Snapshot to, double amount)
    {
        var t = (float)amount;
        return to with
        {
            Players = to.Players
                .Select(x => from.Players.Any(p => p.Id == x.Id) && from.Players.First(p => p.Id == x.Id) is var before
                    ? x with { X = before.X + (x.X - before.X) * t, Y = before.Y + (x.Y - before.Y) * t }
                    : x)
                .ToArray()
        };
    }
}


[JsonSerializable(typeof(Welcome))]
[JsonSerializable(typeof(Steering))]
[JsonSerializable(typeof(Snapshot))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
public partial class ArenaJson : JsonSerializerContext;
