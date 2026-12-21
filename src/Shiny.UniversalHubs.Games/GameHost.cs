using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs;

/// <summary>
/// A game's settings, from its builder
/// </summary>
internal sealed class GameOptions
{
    public int TickRate { get; set; } = 30;

    /// <summary>
    /// How many matches there may be - null for a game with one, and no codes
    /// </summary>
    public int? MaxMatches { get; set; }
    public int CodeLength { get; set; } = 4;

    /// <summary>
    /// Clients in each match
    /// </summary>
    public int? MaxClients { get; set; }
}


/// <summary>
/// A game's matches, for the rest of the app - from the container
/// </summary>
public interface IGameMatches<TGame> where TGame : class
{
    /// <summary>
    /// The matches being played. A game without <c>Matches</c> has one while anybody is connected.
    /// </summary>
    IReadOnlyList<GameMatch> All { get; }

    /// <summary>
    /// Looks at a match, or changes it, from outside: <paramref name="work"/> runs on the match's own loop, like a call. Throws a
    /// <see cref="HubException"/> when there is no such match.
    /// </summary>
    /// <param name="code">The match's code - empty for a game without <c>Matches</c></param>
    Task<T> Run<T>(string code, Func<TGame, T> work);

    /// <summary>
    /// Ends a match: everyone in it is disconnected and told why
    /// </summary>
    Task End(string code, string? reason = null);
}


/// <summary>
/// Every match of one game
/// </summary>
internal sealed class GameHost<TGame>(GameOptions options, IServiceProvider services, ILogger<TGame>? logger) : IGameMatches<TGame>, IHubInstances, IAsyncDisposable, IDisposable
    where TGame : class
{
    /// <summary>
    /// What a client's handshake says about the match it wants: its code, or nothing in it for a new one
    /// </summary>
    internal const string MatchProperty = "$match";
    internal const string CodeMethod = "$match";

    // nothing that reads or sounds like something else, and no vowels, so no words
    const string Letters = "BCDFGHJKLMNPQRSTVWXZ";

    readonly Dictionary<string, Match> matches = new(StringComparer.OrdinalIgnoreCase);
    HubRuntime runtime = null!;
    bool disposed;


    public IHubInstances Attach(HubRuntime owner)
    {
        this.runtime = owner;
        return this;
    }


    public IReadOnlyList<GameMatch> All
    {
        get
        {
            lock (this.matches)
                return this.matches.Values.Select(x => x.Describe()).ToList();
        }
    }


    Match Get(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        lock (this.matches)
            return this.matches.TryGetValue(code, out var match) ? match : throw NoMatch(code);
    }

    static HubException NoMatch(string code) => new(code.Length == 0 ? "Nobody is playing" : $"There is no match {code}");


    public async Task<T> Run<T>(string code, Func<TGame, T> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        var match = this.Get(code);
        await match.Started.ConfigureAwait(false);
        return await match.Run(game => Task.FromResult(work((TGame)game))).ConfigureAwait(false);
    }


    public Task End(string code, string? reason = null)
    {
        this.Get(code).End(reason);
        return Task.CompletedTask;
    }


    // ---- clients ----

    public async Task Connected(HostPeer peer, HubCallerContext context)
    {
        var match = this.Enter(peer, context.Client);
        try
        {
            await match.Started.ConfigureAwait(false);
            await match.Run(game => game.Connected(context)).ConfigureAwait(false);
        }
        catch
        {
            // as if it had never been here
            await this.Leave(peer, match).ConfigureAwait(false);
            throw;
        }
    }


    Match Enter(HostPeer peer, HubConnectedClient client)
    {
        var wanted = client.Properties.GetValueOrDefault(MatchProperty)?.Trim();
        lock (this.matches)
        {
            ObjectDisposedException.ThrowIf(this.disposed, this);
            Match? match;
            if (options.MaxMatches is not { } max)
            {
                if (!String.IsNullOrEmpty(wanted))
                    throw new HubException("This game has no matches to join by code");

                match = this.matches.GetValueOrDefault(String.Empty) ?? this.Open(String.Empty);
            }
            else if (wanted == null)
            {
                throw new HubException("Create a match or join one: client.CreateMatch(host), client.JoinMatch(host, code)");
            }
            else if (wanted.Length > 0)
            {
                match = this.matches.TryGetValue(wanted, out var found) ? found : throw NoMatch(wanted.Length > 16 ? "with that code" : wanted);
            }
            else if (this.matches.Count >= max)
            {
                throw new HubException("There are too many matches already");
            }
            else
            {
                match = this.Open(this.NewCode());
            }

            if (match.Count >= options.MaxClients)
                throw new HubException("The match is full");

            match.Add(peer);
            peer.Home = match;
            return match;
        }
    }


    // under the lock
    Match Open(string code)
    {
        var match = new Match(code, this.runtime, options, typeof(TGame), services, logger, this.Retire);
        this.matches[code] = match;
        logger?.LogInformation("{Hub}: match {Code} started", this.runtime.Name, code);
        return match;
    }


    void Retire(Match match)
    {
        lock (this.matches)
        {
            if (this.matches.TryGetValue(match.Code, out var current) && ReferenceEquals(current, match))
                this.matches.Remove(match.Code);
        }
    }


    // under the lock
    string NewCode()
    {
        // a longer one when most short ones are taken
        for (var tries = 0; ; tries++)
        {
            var code = RandomNumberGenerator.GetString(Letters, options.CodeLength + tries / 100);
            if (!this.matches.ContainsKey(code))
                return code;
        }
    }


    Task Leave(HostPeer peer, Match match)
    {
        lock (this.matches)
        {
            match.Remove(peer);
            if (match.Count > 0)
                return Task.CompletedTask;

            // nobody can get in from here on
            this.Retire(match);
        }
        logger?.LogInformation("{Hub}: match {Code} is over", this.runtime.Name, match.Code);
        return match.Close();
    }


    static Match HomeOf(HostPeer peer) => peer.Home as Match ?? throw new HubException("The match is over");


    public async Task Disconnected(HostPeer peer, HubCallerContext context, HubDisconnect disconnect)
    {
        var match = HomeOf(peer);
        try
        {
            await match.Run(game => game.Disconnected(context, disconnect)).ConfigureAwait(false);
        }
        finally
        {
            await this.Leave(peer, match).ConfigureAwait(false);
        }
    }


    public Task Renamed(HostPeer peer, HubCallerContext context, string? previousName) => HomeOf(peer).Run(game => game.Renamed(context, previousName));

    public void Dropped(HostPeer peer) => LinkChanged(peer, false);
    public void Returned(HostPeer peer) => LinkChanged(peer, true);

    static void LinkChanged(HostPeer peer, bool isBack)
    {
        if (peer.Home is Match match && peer.Client is { } client)
            match.Post(game => game.LinkChanged(HubConnection.From(client), isBack));
    }


    public Task<byte[]?> Invoke(HostPeer peer, HubCallerContext context, Func<object, Task<byte[]?>> call)
        => HomeOf(peer).Run(context, call, answers: true);


    public async IAsyncEnumerable<byte[]> Stream(HostPeer peer, HubCallerContext context, Func<object, IAsyncEnumerable<byte[]>> call, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var match = HomeOf(peer);
        // every step of it on the loop
        var items = await match.Run(context, hub => Task.FromResult(call(hub).GetAsyncEnumerator(cancellationToken))).ConfigureAwait(false);
        try
        {
            while (await match.Run(context, _ => items.MoveNextAsync().AsTask()).ConfigureAwait(false))
                yield return items.Current;
        }
        finally
        {
            await items.DisposeAsync().ConfigureAwait(false);
        }
    }


    public IServiceProvider GetServices(HostPeer peer) => HomeOf(peer).Services;

    public byte[]? Answer(HostPeer peer, string method) => method == CodeMethod ? Encoding.UTF8.GetBytes(HomeOf(peer).Code) : null;


    public async ValueTask DisposeAsync()
    {
        List<Match> open;
        lock (this.matches)
        {
            this.disposed = true;
            open = this.matches.Values.ToList();
            this.matches.Clear();
        }
        await Task.WhenAll(open.Select(x => x.Close())).ConfigureAwait(false);
    }

    public void Dispose() => this.DisposeAsync().AsTask().GetAwaiter().GetResult();
}
