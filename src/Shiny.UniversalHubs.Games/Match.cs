using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs;

/// <summary>
/// One match: the game, its loop and ticks, and the clients in it
/// </summary>
internal sealed class Match : HubScope
{
    static readonly TimeSpan ComplainEvery = TimeSpan.FromSeconds(10);
    static readonly TimeSpan AnswerTime = TimeSpan.FromSeconds(5);

    readonly ConcurrentDictionary<string, HostPeer> peers = new(StringComparer.OrdinalIgnoreCase);
    readonly GameLoop loop;
    readonly AsyncServiceScope scope;
    readonly ILogger? logger;
    readonly Action<Match> retire;
    readonly Timer timer;
    readonly TimeSpan interval;
    readonly List<IHoldsSends> held = new();
    // this app's own, so group names of two matches never mix
    readonly string prefix;
    IHubGame? game;
    long number;
    TimeSpan last;
    TimeSpan due;
    TimeSpan complained = TimeSpan.MinValue;
    int ended;


    public Match(string code, HubRuntime runtime, GameOptions options, Type gameType, IServiceProvider services, ILogger? logger, Action<Match> retire) : base(runtime)
    {
        this.retire = retire;
        this.Code = code;
        this.Runtime = runtime;
        this.Options = options;
        this.logger = logger;
        this.loop = new GameLoop(logger);
        this.scope = services.CreateAsyncScope();
        this.interval = TimeSpan.FromSeconds(1.0 / options.TickRate);
        this.prefix = $"\0{Guid.NewGuid():N}\0";
        // no execution context: a tick belongs to no call
        using (ExecutionContext.SuppressFlow())
            this.timer = new Timer(static x => ((Match)x!).loop.Post(static m => ((Match)m!).Tick(), x), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        this.Started = this.loop.Run(() =>
        {
            // on the loop: a constructor may start something that comes back to it
            this.game = (IHubGame)this.scope.ServiceProvider.GetRequiredService(gameType);
            this.game.Start(this);
            this.last = this.due = DeviceClock.Elapsed;
            this.Schedule();
            return Task.CompletedTask;
        });
    }


    public string Code { get; }
    public HubRuntime Runtime { get; }
    public GameOptions Options { get; }
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
    public IServiceProvider Services => this.scope.ServiceProvider;

    /// <summary>
    /// The game exists and its OnStarted has run - or that failed
    /// </summary>
    public Task Started { get; }

    public GameMatch Describe() => new(this.Code, this.StartedAt, this.Count);


    // ---- who is in it: changed under the host's lock ----

    public int Count => this.peers.Count;
    public void Add(HostPeer peer) => this.peers[peer.Id] = peer;
    public void Remove(HostPeer peer) => this.peers.TryRemove(new KeyValuePair<string, HostPeer>(peer.Id, peer));

    /// <summary>
    /// In the match, and not just leaving it
    /// </summary>
    public bool IsHere(string connectionId) => this.peers.TryGetValue(connectionId, out var peer) && !peer.IsGone;
    public override bool Contains(HostPeer peer) => this.peers.TryGetValue(peer.Id, out var mine) && ReferenceEquals(mine, peer);
    // the dictionary's own enumerator doesn't copy
    public override IEnumerable<HostPeer> Peers => this.peers.Select(x => x.Value).Where(x => x.Client != null);
    public override string NameOf(string group) => this.prefix + group;


    // ---- what clients do ----

    /// <summary>
    /// A client's call. There can be hundreds a second, so it takes as little as it can.
    /// </summary>
    /// <param name="answers">What it returns is the reply, so nothing may end the connection before that</param>
    public Task<T> Run<T>(HubCallerContext context, Func<object, Task<T>> call, bool answers = false)
    {
        var caller = new HubCall(this.Runtime, context, this) { IsAnswering = answers };
        // answering until the runtime takes the result (after the app's filters): an EndMatch on the loop in between ends
        // the connection after the reply, never before it
        if (answers)
            context.Answering = caller;
        var item = new Call<T>(this, caller, call);
        this.loop.Post(Call<T>.Execute, item);
        return item.Task;
    }

    sealed class Call<T>(Match match, HubCall caller, Func<object, Task<T>> call) : TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously)
    {
        public static readonly SendOrPostCallback Execute = static x => ((Call<T>)x!).Start();
        static readonly ContextCallback Continue = static x => ((Call<T>)x!).Begin();

        // what flows with the caller (a trace, a filter's own) flows in here too
        readonly ExecutionContext? flow = ExecutionContext.Capture();
        Task<T>? running;

        void Start()
        {
            if (this.flow == null)
                this.Begin();
            else
                ExecutionContext.Run(this.flow, Continue, this);
        }

        void Begin()
        {
            try
            {
                this.running = match.Running().Run(caller, call);
                if (this.running.IsCompleted)
                    this.Finish();
                else
                    this.running.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(this.Finish);
            }
            catch (Exception ex)
            {
                this.TrySetException(ex);
            }
        }

        void Finish() => this.TrySetFromTask(this.running!);
    }


    public Task<T> Run<T>(Func<IHubGame, Task<T>> work) => this.loop.Run(() => work(this.Running()));
    public Task Run(Func<IHubGame, Task> work) => this.loop.Run(() => work(this.Running()));
    public void Post(Action<IHubGame> work) => this.loop.Post(_ =>
    {
        if (Volatile.Read(ref this.ended) == 0 && this.game is { } running)
            work(running);
    }, null);

    IHubGame Running() => Volatile.Read(ref this.ended) == 0 && this.game is { } running ? running : throw new HubException("The match is over");


    // ---- ticks ----

    void Schedule()
    {
        var wait = this.due + this.interval - DeviceClock.Elapsed;
        // a tick that is late already runs next, but behind the calls that wait: they get their turn too
        this.due = wait > TimeSpan.Zero ? this.due + this.interval : DeviceClock.Elapsed;
        if (Volatile.Read(ref this.ended) == 0)
            this.timer.Change(wait > TimeSpan.Zero ? wait : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }


    void Tick()
    {
        if (Volatile.Read(ref this.ended) == 1 || this.game is not { } running)
            return;

        var now = DeviceClock.Elapsed;
        var tick = new GameTick(++this.number, now - this.last, now);
        this.last = now;

        // what the tick sends goes out together at its end, to each client in one frame
        this.held.AddRange(this.peers.Select(x => x.Value.Channel).OfType<IHoldsSends>());
        foreach (var link in this.held)
            link.HoldSends();
        try
        {
            running.Tick(tick);
        }
        catch (Exception ex)
        {
            this.Complain(now, ex, "A tick failed");
        }
        finally
        {
            foreach (var link in this.held)
                link.ReleaseSends();
            this.held.Clear();
        }

        var took = DeviceClock.Elapsed - now;
        this.Runtime.Metrics.Ticked(this.Runtime.Name, took);
        if (took > this.interval)
            this.Complain(now, null, $"A tick took {took.TotalMilliseconds:0.0} ms, and there are only {this.interval.TotalMilliseconds:0.0} between them");
        this.Schedule();
    }


    // it may go on 60 times a second
    void Complain(TimeSpan now, Exception? error, string what)
    {
        if (this.complained != TimeSpan.MinValue && now - this.complained < ComplainEvery)
            return;

        this.complained = now;
        this.logger?.Log(error == null ? LogLevel.Warning : LogLevel.Error, error, "{Hub} {Code}: {What}", this.Runtime.Name, this.Code, what);
    }


    // ---- the end ----

    /// <summary>
    /// Everyone goes; the last one out closes it
    /// </summary>
    /// <param name="reason">What they are told</param>
    /// <param name="call">The call that ends it, if one does</param>
    public void End(string? reason, HubCall? call = null)
    {
        // nobody else gets in: the next one starts anew
        this.retire(this);
        foreach (var id in this.peers.Keys)
            this.Drop(id, reason ?? "The match is over", call);
    }


    /// <summary>
    /// Ends a client's connection - after its answer, when it is the one calling
    /// </summary>
    public void Drop(string connectionId, string? reason, HubCall? call)
    {
        var answers = call is { Context: { } context }
            && String.Equals(context.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase)
            && call.AbortAfterReply(reason);

        _ = Task.Run(async () =>
        {
            // a call that fails, or takes forever, doesn't end it by itself
            if (answers)
                await Task.Delay(AnswerTime).ConfigureAwait(false);
            if (this.peers.ContainsKey(connectionId))
                await this.Runtime.Disconnect(connectionId, new HubDisconnect(HubDisconnectReason.ServerDisconnect, reason)).ConfigureAwait(false);
        });
    }


    /// <summary>
    /// Nobody is in it any more, and nobody can get in
    /// </summary>
    public Task Close() => this.closing ??= this.CloseOnce();
    Task? closing;

    async Task CloseOnce()
    {
        this.timer.Dispose();
        await this.loop.Run(() =>
        {
            try
            {
                if (Interlocked.Exchange(ref this.ended, 1) == 0)
                    this.game?.End();
            }
            catch (Exception ex)
            {
                this.logger?.LogError(ex, "OnEnded failed");
            }
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        this.Runtime.RemoveGroups(this.prefix);
        await this.scope.DisposeAsync().ConfigureAwait(false);
    }
}
