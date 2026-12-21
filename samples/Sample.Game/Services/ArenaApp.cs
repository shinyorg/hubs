using Shiny.UniversalHubs;

namespace GameSample.Services;

/// <summary>
/// This phone's end of the game: finding or hosting one, steering, and what to draw
/// </summary>
public sealed class ArenaApp
{
    readonly IUniversalHubHost server;
    readonly IUniversalHubClient<IArena> client;
    readonly Interpolator<Snapshot> view;
    Snapshot? newest;


    public ArenaApp(IUniversalHubHost server, IUniversalHubClient<IArena> client)
    {
        this.server = server;
        this.client = client;
        this.view = new Interpolator<Snapshot>(client.Clock, Snapshot.Lerp, x => x.Time);
        client.Hub.World += x =>
        {
            this.newest = x;
            this.view.Add(x);
        };
        client.Hub.Scored += (name, score) => this.News = $"{name} has {score}";
        client.StatusChanged += (_, _) => this.Changed?.Invoke(this, EventArgs.Empty);
        client.Disconnected += (_, x) => this.News = x.Description;
    }


    /// <summary>
    /// Connected, dropped or gone - on whatever thread it happened
    /// </summary>
    public event EventHandler? Changed;

    public HubClientStatus Status => this.client.Status;
    public int PlayerId { get; private set; }
    public string? News { get; private set; }

    /// <summary>
    /// The world as it should be drawn right now: call it for every frame
    /// </summary>
    public Snapshot? World => this.view.Now;

    /// <summary>
    /// How good the link is: the round trip, how old the newest state was a moment ago, and how far behind the screen is
    /// </summary>
    public string LinkText => this.client.Clock is { IsSynced: true } clock && this.newest is { } state
        ? $"round trip {clock.RoundTrip.TotalMilliseconds:0} ms (± {clock.Jitter.TotalMilliseconds:0})   state age {(clock.Now - state.Time).TotalMilliseconds:0} ms   drawn {this.view.Delay.TotalMilliseconds:0} ms late"
        : "";


    public IObservable<HubHostInfo> Find() => this.client.DiscoverAll();


    /// <summary>
    /// Hosts a game here, and plays in it like anybody else
    /// </summary>
    public async Task Host(string name)
    {
        await this.server.Start();
        var port = new Uri(this.server.ListenUrls[0]).Port;
        await this.Join(HttpHubHost.FromUrl(new Uri($"http://127.0.0.1:{port}")), name);
    }


    public async Task Join(HubHostInfo host, string name)
    {
        this.view.Clear();
        this.News = null;
        await this.client.Connect(host, new HubConnectOptions(name));
        this.PlayerId = (await this.client.Hub.Join(name)).PlayerId;
    }


    public async Task Leave()
    {
        await this.client.Disconnect();
        await this.server.Stop("The host left");
    }


    // no await and no answer: at 30 and 60 a second there is no time for either
    public void Steer(Steering input)
    {
        if (this.Status == HubClientStatus.Connected)
            this.client.Hub.Steer(input);
    }

    public void Dash()
    {
        if (this.Status == HubClientStatus.Connected)
            this.client.Hub.Dash();
    }
}
