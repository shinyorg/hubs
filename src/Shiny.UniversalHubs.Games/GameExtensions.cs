using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs;

public static class GameServerExtensions
{
    /// <summary>
    /// Serves a game - a <see cref="HubGame{TContract}"/> or <see cref="HubGame{TContract, TPlayer}"/>. Everything
    /// <see cref="UniversalServerBuilder.AddHub{THub}"/> can do works for it too.
    /// <code>
    /// server.AddGame&lt;ArenaGame&gt;("arena", game =&gt; game
    ///     .TickRate(30)
    ///     .MaxClients(8)
    ///     .HoldDroppedPlayers(TimeSpan.FromSeconds(15))
    ///     .UseHttp("_arena._tcp"));
    /// </code>
    /// It ticks from its first client to its last. The next one starts it anew. A client's calls run one after the other, in the
    /// order it made them.
    /// </summary>
    public static UniversalServerBuilder AddGame<TGame>(this UniversalServerBuilder server, string name, Action<UniversalHubBuilder> configure) where TGame : class
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(configure);
        if (!typeof(TGame).IsAssignableTo(typeof(IHubGame)))
            throw new InvalidOperationException($"{typeof(TGame).Name} isn't a game - derive it from HubGame<TContract>, or add it with AddHub");

        var options = new GameOptions();
        return server.AddHub<TGame>(name, hub =>
        {
            hub.Options.Game = options;
            // in order, and with room for what piles up while a link stalls: a shot in it must not be lost
            hub.MaxConcurrentCalls(1, waiting: 1024);
            configure(hub);

            options.MaxClients = hub.Options.MaxClients;
            if (options.MaxMatches != null)
                hub.Options.MaxClients = null;

            hub.Options.CreateInstances = static (runtime, services) => services.GetRequiredService<GameHost<TGame>>().Attach(runtime);
            server.ServiceActions.Add(services =>
            {
                services.AddSingleton(sp => new GameHost<TGame>(options, sp, sp.GetService<ILogger<TGame>>()));
                services.AddSingleton<IGameMatches<TGame>>(sp =>
                {
                    // what attaches it to its hub
                    sp.GetRequiredService<UniversalHubHost>();
                    return sp.GetRequiredService<GameHost<TGame>>();
                });
            });
        });
    }


    static GameOptions Game(UniversalHubBuilder hub, string setting)
    {
        ArgumentNullException.ThrowIfNull(hub);
        return hub.Options.Game as GameOptions ?? throw new InvalidOperationException($"{setting} is for a game, and {hub.Name} was added with AddHub - use AddGame");
    }


    /// <summary>
    /// How many times a second <c>OnTick</c> runs - 30 unless set, 1 to 120
    /// </summary>
    public static UniversalHubBuilder TickRate(this UniversalHubBuilder hub, int ticksPerSecond)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(ticksPerSecond, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ticksPerSecond, 120);
        Game(hub, nameof(TickRate)).TickRate = ticksPerSecond;
        return hub;
    }


    /// <summary>
    /// How long a player whose link dropped keeps their place - the server's <c>ResumeWindow</c> unless set, zero for not at all
    /// </summary>
    public static UniversalHubBuilder HoldDroppedPlayers(this UniversalHubBuilder hub, TimeSpan time)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(time, TimeSpan.Zero);
        Game(hub, nameof(HoldDroppedPlayers));
        hub.Options.ResumeWindow = time;
        return hub;
    }


    /// <summary>
    /// Plays several matches at once, each with a game, players and groups of its own: a client starts one with
    /// <c>client.CreateMatch(host)</c>, and others join it by its code. <c>MaxClients</c> is then for each match.
    /// </summary>
    /// <param name="maxMatches">How many there may be at once</param>
    /// <param name="codeLength">
    /// Letters in a code, 4 unless set. A code is easy to say, and can be guessed: check who comes in if that matters.
    /// </param>
    public static UniversalHubBuilder Matches(this UniversalHubBuilder hub, int maxMatches, int codeLength = 4)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxMatches, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(codeLength, 4);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(codeLength, 16);
        var game = Game(hub, nameof(Matches));
        game.MaxMatches = maxMatches;
        game.CodeLength = codeLength;
        return hub;
    }
}


public static class GameClientExtensions
{
    /// <summary>
    /// Connects to a new match, and returns the code others join it with
    /// </summary>
    public static async Task<string> CreateMatch<TContract>(this IUniversalHubClient<TContract> client, HubHostInfo host, HubConnectOptions? options = null, CancellationToken cancellationToken = default)
        where TContract : class
    {
        ArgumentNullException.ThrowIfNull(client);
        var proxy = client is UniversalHubClient<TContract> known ? known.Proxy : throw new NotSupportedException("Only the library's own clients can create a match");
        await client.Connect(host, For(options, String.Empty), cancellationToken).ConfigureAwait(false);
        try
        {
            var code = await proxy.InvokeInternal(GameHost<TContract>.CodeMethod, cancellationToken).ConfigureAwait(false);
            return Encoding.UTF8.GetString(code.Span);
        }
        catch
        {
            // a match nobody can be told about
            await client.Disconnect().ConfigureAwait(false);
            throw;
        }
    }


    /// <summary>
    /// Connects to the match <paramref name="code"/> names, in whatever case. Throws a <see cref="HubException"/> that says why
    /// when there is none, or it is full.
    /// </summary>
    public static Task JoinMatch<TContract>(this IUniversalHubClient<TContract> client, HubHostInfo host, string code, HubConnectOptions? options = null, CancellationToken cancellationToken = default)
        where TContract : class
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        return client.Connect(host, For(options, code.Trim()), cancellationToken);
    }


    static HubConnectOptions For(HubConnectOptions? options, string code)
    {
        options ??= new HubConnectOptions();
        return options with
        {
            Properties = new Dictionary<string, string>(options.Properties ?? []) { [GameHost<object>.MatchProperty] = code }
        };
    }
}
