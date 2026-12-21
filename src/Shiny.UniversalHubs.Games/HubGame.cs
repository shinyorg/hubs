using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs;

/// <summary>
/// One turn of a game's loop
/// </summary>
/// <param name="Number">Counts up from 1, one for each tick that ran</param>
/// <param name="Delta">
/// How long ago the last one was - about the tick's interval, but more after a slow tick, or after the app was suspended. Missed
/// ticks aren't made up for, so move the game by this. Cap it if a big step would break the game.
/// </param>
/// <param name="Time">When this is, on the clock clients see as <c>client.Clock.Now</c></param>
public readonly record struct GameTick(long Number, TimeSpan Delta, TimeSpan Time);


/// <summary>
/// A game's match - the game itself is one
/// </summary>
/// <param name="Code">What others join it with. Empty for a game without <c>Matches</c>, which has one.</param>
/// <param name="StartedAt">When its first client came in</param>
/// <param name="Clients">Who is connected, those whose link dropped a moment ago included</param>
public sealed record GameMatch(string Code, DateTimeOffset StartedAt, int Clients);


/// <summary>
/// A hub that is a match: one instance for as long as it lasts, so what the game knows is in ordinary fields. Register it with
/// <c>server.AddGame&lt;TGame&gt;(...)</c>. For a game whose players each have something of their own, see
/// <see cref="HubGame{TContract, TPlayer}"/>.
/// <para>
/// <b>No locks.</b> Ticks, calls and events run one at a time for each match, and code after an await comes back to the same
/// loop. Other calls and ticks run while a method awaits, so look again at what may have changed. Never block (<c>.Result</c>),
/// and leave out <c>ConfigureAwait(false)</c>, which leaves the loop.
/// </para>
/// </summary>
public abstract class HubGame<TContract> : UniversalHub<TContract>, IHubGame where TContract : class
{
    // which call the running code belongs to, also after it awaited something
    readonly AsyncLocal<HubCall?> current = new();
    Match? match;
    HubCall? idle;

    internal override HubCall Call => this.current.Value ?? this.idle ?? throw new InvalidOperationException("The game hasn't started - use OnStarted instead of the constructor");
    private protected Match Home => this.match ?? throw new InvalidOperationException("The game hasn't started - use OnStarted instead of the constructor");

    /// <summary>
    /// The match this is, as it is right now
    /// </summary>
    protected GameMatch Match => this.Home.Describe();

    /// <summary>
    /// Ticks a second
    /// </summary>
    protected int TickRate => this.Home.Options.TickRate;

    /// <summary>
    /// Move the game on, and tell the clients. Everything sent in here goes out together when it returns.
    /// </summary>
    protected virtual void OnTick(GameTick tick) { }

    /// <summary>
    /// The match begins: its first client is connecting
    /// </summary>
    protected virtual void OnStarted() { }

    /// <summary>
    /// The match is over: its last client has left, or it was ended. It is disposed next, if it is disposable.
    /// </summary>
    protected virtual void OnEnded() { }

    /// <summary>
    /// A client's link dropped. It may come back (<see cref="OnClientReturned"/>), or be gone (<c>OnDisconnectedAsync</c>) once
    /// <c>HoldDroppedPlayers</c> is over. What is sent to it meanwhile waits, except state that only the newest matters of.
    /// </summary>
    protected virtual void OnClientDropped(HubConnection connection) { }

    /// <summary>
    /// A client is back after its link dropped
    /// </summary>
    protected virtual void OnClientReturned(HubConnection connection) { }

    /// <summary>
    /// Ends the match: everyone is disconnected and told why. When a call ends it, its caller gets the answer first.
    /// </summary>
    protected void EndMatch(string? reason = null) => this.Home.End(reason, this.current.Value);


    private protected virtual void Dropped(HubConnection connection) => this.OnClientDropped(connection);
    private protected virtual void Returned(HubConnection connection) => this.OnClientReturned(connection);
    private protected virtual void Left(HubConnection connection) { }


    // ---- the match, on its loop ----

    void IHubGame.Start(Match owner)
    {
        this.match = owner;
        this.idle = new HubCall(owner.Runtime, null, owner);
        this.OnStarted();
    }

    void IHubGame.Tick(GameTick tick) => this.OnTick(tick);
    void IHubGame.End() => this.OnEnded();

    private protected void Drop(string connectionId, string? reason) => this.Home.Drop(connectionId, reason, this.current.Value);

    Task<T> IHubGame.Run<T>(HubCall caller, Func<object, Task<T>> call)
    {
        var before = this.current.Value;
        this.current.Value = caller;
        try
        {
            // whatever it awaits takes the call along
            return call(this);
        }
        finally
        {
            this.current.Value = before;
        }
    }

    // these are async, so what they say about the call ends with them
    async Task IHubGame.Connected(HubCallerContext context)
    {
        this.current.Value = new HubCall(this.Home.Runtime, context, this.Home);
        await this.OnConnectedAsync(this.Connection).ConfigureAwait(false);
    }

    async Task IHubGame.Disconnected(HubCallerContext context, HubDisconnect disconnect)
    {
        this.current.Value = new HubCall(this.Home.Runtime, context, this.Home);
        try
        {
            await this.OnDisconnectedAsync(this.Connection, disconnect);
        }
        finally
        {
            this.Left(this.Connection);
        }
    }

    async Task IHubGame.Renamed(HubCallerContext context, string? previousName)
    {
        this.current.Value = new HubCall(this.Home.Runtime, context, this.Home);
        await this.OnRenamedAsync(previousName).ConfigureAwait(false);
    }

    void IHubGame.LinkChanged(HubConnection connection, bool isBack)
    {
        if (isBack)
            this.Returned(connection);
        else
            this.Dropped(connection);
    }
}


/// <summary>
/// A <see cref="HubGame{TContract}"/> whose players each have an object of the app's own: <see cref="Player"/> is the one of
/// whoever is calling, <see cref="Players"/> all of them. It never leaves the host.
/// <code>
/// public class ArenaGame : HubGame&lt;IArena, Player&gt;
/// {
///     public Task&lt;Welcome&gt; Join(string name)
///     {
///         this.Player = this.world.Spawn(name);          // connecting makes nobody a player, this does
///         return Task.FromResult(new Welcome(this.Player.Id, this.TickRate));
///     }
///
///     public void Steer(Steering input) =&gt; this.Player.Input = input;
///
///     protected override void OnTick(GameTick tick)
///     {
///         this.world.Step(tick.Delta);
///         this.Clients.All.World(this.world.Snapshot(tick.Number));
///     }
///
///     protected override void OnPlayerLeft(Player player) =&gt; this.world.Remove(player);
/// }
/// </code>
/// </summary>
public abstract class HubGame<TContract, TPlayer> : HubGame<TContract>
    where TContract : class
    where TPlayer : class
{
    readonly Dictionary<string, Seat> seats = new(StringComparer.OrdinalIgnoreCase);
    // the same list until somebody comes or goes: a tick may look at it many times a second
    TPlayer[]? players;

    sealed class Seat(TPlayer player)
    {
        public TPlayer Player { get; set; } = player;
        public bool IsDropped { get; set; }
    }


    /// <summary>
    /// The player who is calling. Set it once your game lets them in. Until then, one-way calls that use it are ignored, and
    /// other calls fail. Set it to null for somebody who goes on watching (without <see cref="OnPlayerLeft"/>).
    /// </summary>
    [AllowNull]
    protected TPlayer Player
    {
        get => this.seats.TryGetValue(this.Context.ConnectionId, out var seat) ? seat.Player : throw new HubTooEarlyException("You aren't in the game yet");
        set
        {
            var id = this.Context.ConnectionId;
            this.players = null;
            if (value == null)
                this.seats.Remove(id);
            else if (this.seats.TryGetValue(id, out var seat))
                seat.Player = value;
            else if (this.Home.IsHere(id))
                this.seats[id] = new Seat(value);
            else
                // it left while the game was letting it in: nothing would take it out again
                throw new HubTooEarlyException("The client has left");
        }
    }

    /// <summary>
    /// Whether whoever is calling is a player
    /// </summary>
    protected bool IsPlayer => this.seats.ContainsKey(this.Context.ConnectionId);

    /// <summary>
    /// Everyone in the match, those whose link dropped a moment ago included. People who only watch aren't in it.
    /// </summary>
    protected IReadOnlyList<TPlayer> Players => this.players ??= this.seats.Values.Select(x => x.Player).ToArray();

    /// <summary>
    /// Whether <paramref name="player"/>'s link dropped, and they may still come back
    /// </summary>
    protected bool IsDropped(TPlayer player) => this.seats.Values.Any(x => ReferenceEquals(x.Player, player) && x.IsDropped);

    /// <summary>
    /// Sends to one player: <c>this.To(player).Hit(points)</c>
    /// </summary>
    protected HubPush<TContract> To(TPlayer player) => this.Clients.Client(this.IdOf(player) ?? String.Empty);

    /// <summary>
    /// Ends a player's connection, telling them why - after its answer, when they are the one calling
    /// </summary>
    protected void Kick(TPlayer player, string? reason = null)
    {
        if (this.IdOf(player) is { } id)
            this.Drop(id, reason);
    }

    string? IdOf(TPlayer player) => this.seats.Where(x => ReferenceEquals(x.Value.Player, player)).Select(x => x.Key).FirstOrDefault();


    /// <summary>
    /// A player's link dropped. They may be back (<see cref="OnPlayerReturned"/>, with this same object), or gone
    /// (<see cref="OnPlayerLeft"/>) - so stop what they were doing, and keep their place.
    /// </summary>
    protected virtual void OnPlayerDropped(TPlayer player) { }

    /// <summary>
    /// A player is back after their link dropped
    /// </summary>
    protected virtual void OnPlayerReturned(TPlayer player) { }

    /// <summary>
    /// A player is gone for good - already out of <see cref="Players"/>
    /// </summary>
    protected virtual void OnPlayerLeft(TPlayer player) { }


    private protected override void Dropped(HubConnection connection)
    {
        base.Dropped(connection);
        this.LinkChanged(connection, true);
    }

    private protected override void Returned(HubConnection connection)
    {
        base.Returned(connection);
        this.LinkChanged(connection, false);
    }

    void LinkChanged(HubConnection connection, bool isDropped)
    {
        if (this.seats.TryGetValue(connection.Id, out var seat) && seat.IsDropped != isDropped)
        {
            seat.IsDropped = isDropped;
            if (isDropped)
                this.OnPlayerDropped(seat.Player);
            else
                this.OnPlayerReturned(seat.Player);
        }
    }

    private protected override void Left(HubConnection connection)
    {
        if (this.seats.Remove(connection.Id, out var seat))
        {
            this.players = null;
            this.OnPlayerLeft(seat.Player);
        }
    }
}


/// <summary>
/// A game as its match runs it
/// </summary>
internal interface IHubGame : IHubWithInstances
{
    void Start(Match owner);
    void Tick(GameTick tick);
    void End();
    Task<T> Run<T>(HubCall caller, Func<object, Task<T>> call);
    Task Connected(HubCallerContext context);
    Task Disconnected(HubCallerContext context, HubDisconnect disconnect);
    Task Renamed(HubCallerContext context, string? previousName);
    void LinkChanged(HubConnection connection, bool isBack);
}
