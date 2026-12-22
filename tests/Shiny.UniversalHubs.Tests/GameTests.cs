using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs.Tests;

public record Welcome(int PlayerId, int TickRate, string Match);
public record World(long Tick, TimeSpan Time, float[] Positions);

[JsonSerializable(typeof(Welcome))]
[JsonSerializable(typeof(World))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(int?))]
[JsonSerializable(typeof(float))]
partial class GameJson : JsonSerializerContext;


[UniversalHubContract]
public interface IArena
{
    Task<Welcome> Join(string name);
    Task<Welcome> JoinSlowly(string name);
    Task Watch();

    [HubDelivery(HubDelivery.Latest)]
    void Steer(float speed);
    void Fire(int number);
    Task<List<string>> Shots();
    Task<int> Adds(int count);
    IAsyncEnumerable<int> Count(int to, CancellationToken cancellationToken);
    Task Say(string text);
    Task Whisper(string name, string text);
    Task JoinTeam(string team);
    Task TellTeam(string team, string text);
    Task KickOut(string name);
    Task<int> Finish(string reason);
    Task FinishSoon();
    Task Boom();
    Task Pause(int milliseconds);

    event Action<string> Said;
    [HubDelivery(HubDelivery.Latest)]
    event Action<World> Moved;
    Func<string, Task<string>> Ask { get; set; }
    Task<string> AskMe(string question);
}


public sealed class ArenaPlayer(string name)
{
    public string Name => name;
    public float Speed { get; set; }
    public float X { get; set; }
}


public sealed class ArenaLog
{
    readonly ConcurrentQueue<string> lines = new();
    public void Add(string line) => this.lines.Enqueue(line);
    public List<string> Lines => this.lines.ToList();
    public int Inside;
    public int Overlaps;
    public bool TicksFail;
}


public class ArenaGame(ArenaLog log) : HubGame<IArena, ArenaPlayer>, IAsyncDisposable
{
    readonly List<string> shots = new();
    int counter;

    public int Ticks { get; private set; }
    public IReadOnlyList<string> Names => this.Players.Select(x => x.Name).ToList();

    protected override void OnStarted() => log.Add("started");
    protected override void OnEnded() => log.Add("ended");

    public ValueTask DisposeAsync()
    {
        log.Add("disposed");
        return ValueTask.CompletedTask;
    }

    public override Task OnConnectedAsync(HubConnection connection)
    {
        if (connection.Client.Name == "Banned")
            throw new HubException("Not you");
        log.Add($"connected {connection.Client.Name}");
        return Task.CompletedTask;
    }

    public Task<Welcome> Join(string name)
    {
        this.Player = new ArenaPlayer(name);
        return Task.FromResult(new Welcome(this.Players.Count, this.TickRate, this.Match.Code));
    }

    public async Task<Welcome> JoinSlowly(string name)
    {
        await Task.Delay(100);
        return await this.Join(name);
    }

    public Task Watch()
    {
        this.Player = null;
        return Task.CompletedTask;
    }

    public void Steer(float speed) => this.Player.Speed = speed;
    public void Fire(int number) => this.shots.Add($"{this.Player.Name}{number}");
    public Task<List<string>> Shots() => Task.FromResult(this.shots.ToList());

    public async Task<int> Adds(int count)
    {
        // plain fields, and awaits in between: only right when everything is on the loop
        for (var i = 0; i < count; i++)
        {
            this.Enter();
            this.counter++;
            this.Leave();
            await Task.Yield();
        }
        return this.counter;
    }

    void Enter()
    {
        if (Interlocked.Increment(ref log.Inside) > 1)
            Interlocked.Increment(ref log.Overlaps);
        Thread.SpinWait(50);
    }

    void Leave() => Interlocked.Decrement(ref log.Inside);

    public async IAsyncEnumerable<int> Count(int to, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        for (var i = 1; i <= to; i++)
        {
            this.Enter();
            this.Leave();
            await Task.Yield();
            yield return i * (this.IsPlayer ? 10 : 1);
        }
    }

    public Task Say(string text) => this.Clients.All.Said($"{this.Player.Name}: {text}");
    public Task Whisper(string name, string text) => this.To(this.Players.First(x => x.Name == name)).Said(text);
    public Task JoinTeam(string team) => this.Groups.AddToGroupAsync(this.Context.ConnectionId, team);
    public Task TellTeam(string team, string text) => this.Clients.Group(team).Said(text);

    public Task KickOut(string name)
    {
        this.Kick(this.Players.First(x => x.Name == name), "Out");
        return Task.CompletedTask;
    }

    public Task<int> Finish(string reason)
    {
        this.EndMatch(reason);
        return Task.FromResult(this.Players.Count);
    }

    public Task FinishSoon()
    {
        _ = this.CountDown();
        return Task.CompletedTask;
    }

    async Task CountDown()
    {
        await Task.Delay(50);
        this.EndMatch("Time is up");
        log.Add("time up");
    }

    public Task Boom() => throw new InvalidOperationException("/secret");
    public Task Pause(int milliseconds) => Task.Delay(milliseconds);
    public Task<string> AskMe(string question) => this.Clients.Caller.Ask(question);

    protected override void OnTick(GameTick tick)
    {
        this.Enter();
        this.Ticks++;
        foreach (var player in this.Players)
            player.X += player.Speed * (float)tick.Delta.TotalSeconds;
        this.Leave();
        if (log.TicksFail && tick.Number % 2 == 0)
            throw new InvalidOperationException("tick");
        this.Clients.All.Moved(new World(tick.Number, tick.Time, this.Players.Select(x => x.X).ToArray()));
    }

    protected override void OnPlayerDropped(ArenaPlayer player) => log.Add($"dropped {player.Name} {this.IsDropped(player)}");
    protected override void OnPlayerReturned(ArenaPlayer player) => log.Add($"returned {player.Name} {this.IsDropped(player)}");
    protected override void OnPlayerLeft(ArenaPlayer player) => log.Add($"left {player.Name} of {this.Players.Count + 1}");
}


public class GameTests : IAsyncLifetime
{
    static GameTests() => Json.AddContext(GameJson.Default);
    static CancellationToken Token => TestContext.Current.CancellationToken;

    readonly LogSink errors = new();
    readonly ArenaLog log = new();
    readonly List<ServiceProvider> containers = new();
    readonly List<DroppingRelay> relays = new();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var container in Enumerable.Reverse(this.containers))
            await container.DisposeAsync();
        foreach (var relay in this.relays)
            relay.Dispose();
    }


    async Task<(ServiceProvider Services, Uri Url)> Host(Action<UniversalHubBuilder>? game = null, Action<UniversalServerBuilder>? server = null)
    {
        var host = new ServiceCollection()
            .AddLogging(x => x.AddProvider(this.errors).SetMinimumLevel(LogLevel.Trace))
            .AddSingleton(this.log)
            .AddUniversalServer(s =>
            {
                s.HttpServer(x =>
                {
                    x.Options.Address = IPAddress.Loopback;
                    x.Options.Port = 0;
                });
                s.Http(o => o.Advertise = false);
                s.AddGame<ArenaGame>("arena", x =>
                {
                    x.TickRate(60).AllowAnyone().UseHttp();
                    game?.Invoke(x);
                });
                server?.Invoke(s);
            })
            .BuildServiceProvider();
        this.containers.Add(host);
        await host.GetRequiredService<IUniversalHubHost>().Start(Token);
        return (host, new Uri(host.GetRequiredService<HttpHostTransport>().ListenUrls[0]));
    }


    IUniversalHubClient<IArena> Client()
    {
        var services = new ServiceCollection()
            .AddLogging(x => x.AddProvider(this.errors).SetMinimumLevel(LogLevel.Trace))
            .AddUniversalHubClient<IArena>("arena", o => o.UseHttp())
            .BuildServiceProvider();
        this.containers.Add(services);
        return services.GetRequiredService<IUniversalHubClient<IArena>>();
    }


    async Task<IUniversalHubClient<IArena>> Connect(Uri url, string name = "Tester")
    {
        var client = this.Client();
        await client.Connect(HttpHubHost.FromUrl(url), new HubConnectOptions(name), Token);
        return client;
    }


    static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
            await Task.Delay(20, Token);
        Assert.True(condition(), "condition not met in time");
    }


    [Fact]
    public async Task AGameIsOneInstanceFromItsFirstClientToItsLast()
    {
        var (host, url) = await this.Host();
        var matches = host.GetRequiredService<IGameMatches<ArenaGame>>();
        Assert.Empty(matches.All);

        var ann = await this.Connect(url, "Ann");
        Assert.Equal(new Welcome(1, 60, ""), await ann.Hub.Join("Ann"));
        var ben = await this.Connect(url, "Ben");
        Assert.Equal(2, (await ben.Hub.JoinSlowly("Ben")).PlayerId);
        Assert.Equal(2, Assert.Single(matches.All).Clients);
        Assert.Equal(["Ann", "Ben"], (await matches.Run("", x => x.Names)).Order());

        await ann.Disconnect();
        await WaitFor(() => this.log.Lines.Contains("left Ann of 2"));
        await ben.Disconnect();
        await WaitFor(() => this.log.Lines.Contains("disposed"));
        Assert.Equal(["started", "connected Ann", "connected Ben", "left Ann of 2", "left Ben of 1", "ended", "disposed"], this.log.Lines);
        Assert.Empty(matches.All);
        await Assert.ThrowsAsync<HubException>(() => matches.Run("", x => x.Ticks));

        // and the next one starts it anew
        var kim = await this.Connect(url, "Kim");
        Assert.Equal(1, (await kim.Hub.Join("Kim")).PlayerId);
        // a slow tick is this machine being busy, not the game
        Assert.DoesNotContain(this.errors.Entries, x => !x.Message.Contains("A tick took", StringComparison.Ordinal));
    }


    [Fact]
    public async Task ItTicksAndClientsSeeTheNewestState()
    {
        var (_, url) = await this.Host();
        var ann = await this.Connect(url, "Ann");
        var seen = new ConcurrentQueue<World>();
        ann.Hub.Moved += seen.Enqueue;
        await ann.Hub.Join("Ann");
        ann.Hub.Steer(100);
        await WaitFor(() => seen.LastOrDefault()?.Positions is [> 20]);

        var all = seen.ToList();
        Assert.Equal(all.OrderBy(x => x.Tick), all);
        // the clock ticks say is the one clients see
        await WaitFor(() => ann.Clock.IsSynced);
        var newest = seen.Last();
        Assert.InRange((ann.Clock.Now - newest.Time).TotalMilliseconds, -20, 500);
        // about the rate it was given, however busy this machine is: over enough ticks that one late tick's catching up is lost
        await WaitFor(() => seen.Last().Tick - all[0].Tick >= 20);
        all = seen.ToList();
        var span = all[^1].Time - all[0].Time;
        var rate = (all[^1].Tick - all[0].Tick) / span.TotalSeconds;
        Assert.InRange(rate, 20, 66);
    }


    [Fact]
    public async Task NothingRunsAtTheSameTime()
    {
        var (_, url) = await this.Host(x => x.TickRate(120).MaxClients(8));
        var clients = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => this.Connect(url, $"P{i}")));
        var calls = clients.SelectMany(x => new[] { x.Hub.Adds(200), x.Hub.Adds(200) }).ToList();
        var streams = clients.Select(async x =>
        {
            var sum = 0;
            await foreach (var item in x.Hub.Count(50, Token))
                sum += item;
            return sum;
        }).ToList();
        var totals = await Task.WhenAll(calls);
        Assert.Equal(1600, totals.Max());
        Assert.All(await Task.WhenAll(streams), x => Assert.Equal(1275, x));
        Assert.Equal(0, this.log.Overlaps);
    }


    [Fact]
    public async Task CallsBeforeJoiningDontCount()
    {
        var (_, url) = await this.Host();
        var ann = await this.Connect(url);
        // ignored, and nobody's log fills up with it
        ann.Hub.Fire(1);
        ann.Hub.Steer(5);
        var refused = await Assert.ThrowsAsync<HubRemoteException>(() => ann.Hub.Say("hi"));
        Assert.Equal("You aren't in the game yet", refused.Message);

        // made right after it, but they run once it is done
        var joining = ann.Hub.JoinSlowly("Ann");
        for (var i = 2; i <= 300; i++)
            ann.Hub.Fire(i);
        await joining;
        Assert.Equal(Enumerable.Range(2, 299).Select(x => $"Ann{x}"), await ann.Hub.Shots());

        await ann.Hub.Watch();
        await Assert.ThrowsAsync<HubRemoteException>(() => ann.Hub.Say("hi"));
        await Assert.ThrowsAsync<HubRemoteException>(() => ann.Hub.Boom());
        Assert.DoesNotContain(this.errors.Entries, x => x.Error is HubTooEarlyException && !x.Message.Contains("call failed", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("left Ann of 1", this.log.Lines);
    }


    [Fact]
    public async Task PlayersKnowEachOther()
    {
        var (_, url) = await this.Host();
        var ann = await this.Connect(url, "Ann");
        var ben = await this.Connect(url, "Ben");
        var (toAnn, toBen) = (new ConcurrentQueue<string>(), new ConcurrentQueue<string>());
        ann.Hub.Said += toAnn.Enqueue;
        ben.Hub.Said += toBen.Enqueue;
        await ann.Hub.Join("Ann");
        await ben.Hub.Join("Ben");
        await ann.Hub.Whisper("Ben", "psst");
        await ben.Hub.Say("what?");
        await WaitFor(() => toAnn.Count == 1 && toBen.Count == 2);
        Assert.Equal(["psst", "Ben: what?"], toBen);

        ann.Hub.Ask = x => Task.FromResult($"{x}!");
        Assert.Equal("sure!", await ann.Hub.AskMe("sure"));

        HubDisconnect? why = null;
        ben.Disconnected += (_, x) => why = x;
        await ann.Hub.KickOut("Ben");
        await WaitFor(() => why != null);
        Assert.Equal("Out", why!.Message);
        await WaitFor(() => this.log.Lines.Contains("left Ben of 2"));
    }


    [Fact]
    public async Task APlayerWhoseLinkDropsKeepsTheirPlace()
    {
        var (host, url) = await this.Host(x => x.HoldDroppedPlayers(TimeSpan.FromSeconds(20)), s => s.Configure(o => o.ResumeWindow = TimeSpan.Zero));
        var relay = new DroppingRelay(url);
        this.relays.Add(relay);
        var ann = await this.Connect(relay.Url, "Ann");
        await ann.Hub.Join("Ann");
        ann.Hub.Fire(1);
        await ann.Hub.Shots();

        relay.Drop();
        await WaitFor(() => this.log.Lines.Contains("returned Ann False"));
        await WaitFor(() => ann.Status == HubClientStatus.Connected);
        ann.Hub.Fire(2);
        await WaitFor(() => ann.Hub.Shots().Result is ["Ann1", "Ann2"]);
        Assert.Equal(["started", "connected Ann", "dropped Ann True", "returned Ann False"], this.log.Lines);

        // and one who doesn't come back loses it, when the time is up
        await ann.Disconnect();
        await WaitFor(() => this.log.Lines.Contains("disposed"));
        Assert.Contains("left Ann of 1", this.log.Lines);
    }


    // the client notices first and comes back before the host has heard the link went: the game still hears both
    [Fact]
    public async Task APlayerBackBeforeTheHostNoticedIsDroppedAndReturned()
    {
        var (_, url) = await this.Host(x => x.HoldDroppedPlayers(TimeSpan.FromSeconds(20)));
        var relay = new DroppingRelay(url);
        this.relays.Add(relay);
        var ann = await this.Connect(relay.Url, "Ann");
        await ann.Hub.Join("Ann");

        relay.DropClientSide();
        await WaitFor(() => this.log.Lines.Contains("returned Ann False"));
        Assert.Equal(["started", "connected Ann", "dropped Ann True", "returned Ann False"], this.log.Lines);
    }


    [Fact]
    public async Task ADroppedPlayerIsGoneWhenTheTimeIsUp()
    {
        var (_, url) = await this.Host(x => x.HoldDroppedPlayers(TimeSpan.FromMilliseconds(200)));
        var relay = new DroppingRelay(url);
        this.relays.Add(relay);
        var ben = await this.Connect(url, "Ben");
        await ben.Hub.Join("Ben");
        var ann = await this.Connect(relay.Url, "Ann");
        await ann.Hub.Join("Ann");
        relay.Dispose();
        await WaitFor(() => this.log.Lines.Contains("left Ann of 2"));
        Assert.Contains("dropped Ann True", this.log.Lines);
        Assert.DoesNotContain("ended", this.log.Lines);
    }


    [Fact]
    public async Task MatchesAreGamesOfTheirOwn()
    {
        var (host, url) = await this.Host(x => x.Matches(2).MaxClients(2));
        var at = HttpHubHost.FromUrl(url);
        var (ann, ben, kim, lee) = (this.Client(), this.Client(), this.Client(), this.Client());
        var code = await ann.CreateMatch(at, new HubConnectOptions("Ann"), Token);
        Assert.Matches("^[BCDFGHJKLMNPQRSTVWXZ]{4}$", code);
        await ben.JoinMatch(at, $" {code.ToLowerInvariant()} ", new HubConnectOptions("Ben"), Token);
        var other = await kim.CreateMatch(at, cancellationToken: Token);
        Assert.NotEqual(code, other);

        Assert.Equal(new Welcome(1, 60, code), await ann.Hub.Join("Ann"));
        Assert.Equal(2, (await ben.Hub.Join("Ben")).PlayerId);
        Assert.Equal(new Welcome(1, 60, other), await kim.Hub.Join("Kim"));

        // everyone means everyone in the match, and a group's name is the match's own
        var (toBen, toKim) = (new ConcurrentQueue<string>(), new ConcurrentQueue<string>());
        ben.Hub.Said += toBen.Enqueue;
        kim.Hub.Said += toKim.Enqueue;
        await ben.Hub.JoinTeam("red");
        await kim.Hub.JoinTeam("red");
        await ann.Hub.Say("hi");
        await ann.Hub.TellTeam("red", "go");
        await kim.Hub.TellTeam("red", "wait");
        await WaitFor(() => toBen.Count == 2 && toKim.Count == 1);
        Assert.Equal(["Ann: hi", "go"], toBen);
        Assert.Equal(["wait"], toKim);

        async Task Refused(string why, Func<Task> connect)
            => Assert.Contains(why, (await Assert.ThrowsAnyAsync<HubException>(connect)).Message);
        await Refused("The match is full", () => lee.JoinMatch(at, code, cancellationToken: Token));
        await Refused("There is no match XXXX", () => lee.JoinMatch(at, "XXXX", cancellationToken: Token));
        await Refused("too many matches", () => lee.CreateMatch(at, cancellationToken: Token));
        await Refused("CreateMatch", () => lee.Connect(at, cancellationToken: Token));

        // one ends, for everybody in it, and makes room
        var ended = new ConcurrentQueue<string?>();
        ann.Disconnected += (_, x) => ended.Enqueue(x.Message);
        ben.Disconnected += (_, x) => ended.Enqueue(x.Message);
        // whoever ends it still gets their answer
        Assert.Equal(2, await ann.Hub.Finish("Ann won"));
        await WaitFor(() => ended.Count == 2);
        Assert.Equal(["Ann won", "Ann won"], ended);
        await Refused("There is no match", () => lee.JoinMatch(at, code, cancellationToken: Token));
        await WaitFor(() => host.GetRequiredService<IGameMatches<ArenaGame>>().All.Count == 1);
        await lee.CreateMatch(at, cancellationToken: Token);
        Assert.Equal("Kim", Assert.Single(await host.GetRequiredService<IGameMatches<ArenaGame>>().Run(other, x => x.Names)));
    }


    [Fact]
    public async Task AMatchCanEndAfterTheCallThatStartedIt()
    {
        var (_, url) = await this.Host();
        var ann = await this.Connect(url);
        var why = new TaskCompletionSource<HubDisconnect>();
        ann.Disconnected += (_, x) => why.TrySetResult(x);
        await ann.Hub.Join("Ann");
        await ann.Hub.FinishSoon();
        // at once, not when somebody notices
        Assert.Equal("Time is up", (await why.Task.WaitAsync(TimeSpan.FromSeconds(4), Token)).Message);
    }


    // the method has returned, but the runtime hasn't taken its result yet (a filter is still busy with it) when the match
    // ends: the reply still goes, then the connection ends
    [Fact]
    public async Task AMatchThatEndsBeforeTheReplyIsTakenStillAnswers()
    {
        var (_, url) = await this.Host(game: x => x.Filter(async (context, next) =>
        {
            await next(context);
            if (context.Method == nameof(IArena.FinishSoon))
                await WaitFor(() => this.log.Lines.Contains("time up"));
        }));
        var ann = await this.Connect(url);
        var why = new TaskCompletionSource<HubDisconnect>();
        ann.Disconnected += (_, x) => why.TrySetResult(x);
        await ann.Hub.Join("Ann");

        await ann.Hub.FinishSoon();
        Assert.Equal("Time is up", (await why.Task.WaitAsync(TimeSpan.FromSeconds(4), Token)).Message);
    }


    [Fact]
    public async Task KickingYourselfAnswersFirst()
    {
        var (_, url) = await this.Host();
        for (var i = 0; i < 20; i++)
        {
            var ann = await this.Connect(url);
            await ann.Hub.Join("Ann");
            await ann.Hub.KickOut("Ann");
            await WaitFor(() => ann.Status == HubClientStatus.Disconnected);
        }
    }


    [Fact]
    public async Task SomebodyTurnedAwayLeavesNothingBehind()
    {
        var (host, url) = await this.Host();
        var refused = await Assert.ThrowsAnyAsync<HubException>(() => this.Connect(url, "Banned"));
        Assert.Contains("Not you", refused.Message);
        await WaitFor(() => this.log.Lines.Contains("disposed"));
        Assert.Empty(host.GetRequiredService<IGameMatches<ArenaGame>>().All);
    }


    [Fact]
    public async Task ATickThatFailsDoesntEndTheGame()
    {
        this.log.TicksFail = true;
        var (host, url) = await this.Host();
        await this.Connect(url);
        var matches = host.GetRequiredService<IGameMatches<ArenaGame>>();
        await WaitFor(() => matches.Run("", x => x.Ticks).Result > 10);
        // said once, not at every tick
        Assert.Single(this.errors.Entries, x => x.Error?.Message == "tick");
    }


    [Fact]
    public async Task AMethodThatWaitsHoldsNobodyElseUp()
    {
        var (_, url) = await this.Host();
        var ann = await this.Connect(url);
        var ben = await this.Connect(url);
        var ticks = 0;
        ben.Hub.Moved += _ => Interlocked.Increment(ref ticks);
        var waiting = ann.Hub.Pause(2000);
        await ben.Hub.Join("Ben");
        var before = Volatile.Read(ref ticks);
        await WaitFor(() => Volatile.Read(ref ticks) > before + 5);
        Assert.False(waiting.IsCompleted);
        await waiting;
    }


    [Fact]
    public async Task StoppingTheServerEndsTheGames()
    {
        var (host, url) = await this.Host();
        await this.Connect(url);
        await host.GetRequiredService<IUniversalHubHost>().Stop();
        await WaitFor(() => this.log.Lines.Contains("disposed"));

        await host.GetRequiredService<IUniversalHubHost>().Start(Token);
        await this.Connect(new Uri(host.GetRequiredService<HttpHostTransport>().ListenUrls[0]));
        await host.DisposeAsync();
        Assert.Equal(2, this.log.Lines.Count(x => x == "disposed"));
    }


    [Fact]
    public void GameSettingsAreForGames()
    {
        static void Build(Action<UniversalServerBuilder> server) => new ServiceCollection().AddUniversalServer(server);
        Assert.Contains("AddGame", Assert.Throws<InvalidOperationException>(() => Build(s => s.AddHub<TestHub>("x", h => h.TickRate(30).UseHttp()))).Message);
        Assert.Contains("HubGame", Assert.Throws<InvalidOperationException>(() => Build(s => s.AddGame<TestHub>("x", h => h.UseHttp()))).Message);
        Assert.Contains("AddGame", Assert.Throws<InvalidOperationException>(() => Build(s => s.AddHub<ArenaGame>("x", h => h.UseHttp()))).Message);
        Assert.Throws<ArgumentOutOfRangeException>(() => Build(s => s.AddGame<ArenaGame>("x", h => h.TickRate(0).UseHttp())));
        Assert.Throws<ArgumentOutOfRangeException>(() => Build(s => s.AddGame<ArenaGame>("x", h => h.Matches(1, codeLength: 2).UseHttp())));
    }


    // ---- the clock and the interpolator, on a made-up time ----

    [Fact]
    public void TheClockNeverGoesBackOnceSynced()
    {
        var local = TimeSpan.FromSeconds(100);
        var clock = new HubClock(() => local);

        // a 100 ms trip: the host is 50 seconds ahead
        clock.Measured(local - TimeSpan.FromMilliseconds(100), local + TimeSpan.FromSeconds(50) - TimeSpan.FromMilliseconds(50));
        var before = clock.Now;

        // a 10 ms trip says it is 300 ms less than that: too far to slew, so it jumps - but not back
        local += TimeSpan.FromMilliseconds(10);
        clock.Measured(local - TimeSpan.FromMilliseconds(10), local + TimeSpan.FromSeconds(50) - TimeSpan.FromMilliseconds(305));
        var previous = before;
        for (var i = 0; i < 60; i++)
        {
            var now = clock.Now;
            Assert.True(now >= previous, $"{now} came after {previous}");
            previous = now;
            local += TimeSpan.FromMilliseconds(10);
        }

        // and then it runs on the new offset
        local += TimeSpan.FromSeconds(1);
        Assert.Equal(local + TimeSpan.FromSeconds(50) - TimeSpan.FromMilliseconds(300), clock.Now);
    }


    [Fact]
    public void TheClockTrustsTheShortestTrip()
    {
        var local = TimeSpan.FromSeconds(100);
        var clock = new HubClock(() => local);
        Assert.False(clock.IsSynced);
        Assert.Equal(local, clock.Now);

        // the host is 50 seconds ahead; each trip takes what it takes, and the slow ones are slow one way only
        void Trip(double out_, double back)
        {
            var sent = local;
            var host = sent + TimeSpan.FromMilliseconds(out_) + TimeSpan.FromSeconds(50);
            local += TimeSpan.FromMilliseconds(out_ + back);
            clock.Measured(sent, host);
        }

        Trip(200, 20);
        Trip(10, 10);
        Trip(10, 300);
        Assert.Equal(310, clock.RoundTrip.TotalMilliseconds);
        Assert.True(clock.Jitter > TimeSpan.Zero);

        // put right little by little: it never goes back, and never runs wild
        var before = clock.Now;
        for (var i = 0; i < 400; i++)
        {
            local += TimeSpan.FromMilliseconds(10);
            var now = clock.Now;
            Assert.InRange((now - before).TotalMilliseconds, 9.4, 10.6);
            before = now;
        }
        Assert.Equal(50_000, (clock.Now - local).TotalMilliseconds, 1.0);
    }


    [Fact]
    public void TheInterpolatorMovesSmoothly()
    {
        var local = TimeSpan.FromSeconds(10);
        var clock = new HubClock(() => local);
        clock.Measured(local, local);
        var view = new Interpolator<(TimeSpan At, double X)>(clock, (a, b, t) => (default, a.X + (b.X - a.X) * t), x => x.At);
        Assert.Equal(default, view.Now);

        // 1 a millisecond, a state every 40, each 5 to 30 late
        var random = new Random(4);
        var arrivals = Enumerable.Range(1, 200)
            .Select(i => (At: TimeSpan.FromMilliseconds(10_000 + i * 40), X: (double)i * 40))
            .Select(x => (State: x, Arrives: x.At + TimeSpan.FromMilliseconds(random.Next(5, 30))))
            .ToList();
        var next = 0;
        var drawn = new List<double>();
        for (var ms = 0; ms < 7000; ms += 8)
        {
            local = TimeSpan.FromMilliseconds(10_000 + ms);
            while (next < arrivals.Count && arrivals[next].Arrives <= local)
                view.Add(arrivals[next++].State);
            if (ms > 1500)
                drawn.Add(view.Now.X);
        }
        // every frame moves on, about as much as the one before
        Assert.All(drawn.Zip(drawn.Skip(1), (a, b) => b - a), step => Assert.InRange(step, 7, 9));
        Assert.InRange(view.Delay.TotalMilliseconds, 40, 80);

        // nothing newer: it stays where it is, rather than guess
        local += TimeSpan.FromSeconds(1);
        Assert.Equal(arrivals[next - 1].State.X, view.Now.X);
        // an older one changes nothing
        view.Add(arrivals[next - 5].State);
        Assert.Equal(arrivals[next - 1].State.X, view.Now.X);
        view.Clear();
        Assert.Equal(default, view.Now);
    }


    [Fact]
    public void AHeldQueueSendsNothingButAnswers()
    {
        var queue = new PeerSendQueue(1024);
        queue.Hold();
        queue.TryAdd(new PeerSend(PeerMessageKind.Push, 0, "Scored", new byte[] { 1 }));
        queue.TryAdd(new PeerSend(PeerMessageKind.Push, 0, "Moved", new byte[] { 2 }) { Delivery = new HubMessageDelivery(HubDelivery.Latest) });
        queue.TryAdd(new PeerSend(PeerMessageKind.Pong, 7, null, default));
        Assert.True(queue.TryTake(null, _ => false, out var first));
        Assert.Equal(PeerMessageKind.Pong, first.Message.Kind);
        Assert.False(queue.TryTake(null, _ => false, out _));

        queue.Release();
        Assert.True(queue.TryTake(null, _ => false, out _));
        Assert.True(queue.TryTake(null, _ => false, out _));

        // a closing link isn't held up
        queue.Hold();
        queue.TryAdd(new PeerSend(PeerMessageKind.Push, 0, "Scored", new byte[] { 1 }));
        queue.Complete();
        Assert.True(queue.TryTake(null, _ => false, out _));
    }
}
