using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;

namespace Shiny.UniversalHubs.Scenarios;

/// <summary>
/// The host a scenario run is aimed at. Wi-Fi, Multipeer and Nearby advertise a HostId; a Bluetooth advertisement has
/// no room for one, so over Bluetooth the host is matched by its advertised name.
/// </summary>
public sealed record ScenarioTarget(string? HostId, string? Name)
{
    public bool Matches(HubHostInfo host)
        => (this.HostId != null && host.HostId == this.HostId) || (this.Name != null && host.Name == this.Name);

    public override string ToString() => this.HostId ?? this.Name ?? "(any host)";
}


/// <summary>
/// One scenario run's view of the world: the client, the one transport it may use, and the host it is aimed at
/// </summary>
public sealed class ScenarioContext
{
    readonly List<string> log = new();
    readonly Dictionary<string, double> metrics = new();
    HubHostInfo? host;


    public ScenarioContext(
        IUniversalHubClient<IScenarioHub> client,
        Type transport,
        ScenarioTarget target,
        string clientName,
        string workDirectory,
        string? ownHostId = null,
        double patience = 1.0,
        HubHostInfo? knownHost = null
    )
    {
        this.host = knownHost;
        this.Client = client;
        this.Transport = transport;
        this.Target = target;
        this.ClientName = clientName;
        this.WorkDirectory = workDirectory;
        this.OwnHostId = ownHostId;
        this.Patience = patience;
    }


    public IUniversalHubClient<IScenarioHub> Client { get; }

    /// <summary>The client transport type - the only one the scenario may connect over</summary>
    public Type Transport { get; }

    public ScenarioTarget Target { get; }
    public string ClientName { get; }

    /// <summary>Scratch space for files, cleaned by whoever owns the run</summary>
    public string WorkDirectory { get; }

    /// <summary>The HostId of the server this client's own app runs, if it runs one</summary>
    public string? OwnHostId { get; }

    /// <summary>Scales every timeout: 1 for fakes and Wi-Fi, more for slow links (Bluetooth)</summary>
    public double Patience { get; }

    public CancellationToken CancellationToken { get; internal set; }

    /// <summary>True once this scenario found the host or was already connected to it - a failure after that isn't "unreachable"</summary>
    public bool ReachedHost { get; private set; }

    public IScenarioHub Hub => this.Client.Hub;

    public HubConnectOptions ConnectOptions => new HubConnectOptions(this.ClientName).Allow(this.Transport).Prefer(this.Transport);

    public IReadOnlyList<string> Log
    {
        get
        {
            lock (this.log)
                return this.log.ToList();
        }
    }

    public IReadOnlyDictionary<string, double> Metrics
    {
        get
        {
            lock (this.metrics)
                return this.metrics.ToDictionary();
        }
    }


    public void Write(string line)
    {
        lock (this.log)
            this.log.Add($"{DateTimeOffset.Now:HH:mm:ss.fff} {line}");
    }

    public void Metric(string name, double value)
    {
        lock (this.metrics)
            this.metrics[name] = value;
    }

    public TimeSpan Timeout(TimeSpan baseline) => TimeSpan.FromMilliseconds(baseline.TotalMilliseconds * this.Patience);


    /// <summary>
    /// Finds the target over this run's transport (once - later calls reuse it). A run given a known host (an in-memory
    /// HTTP server has no mDNS to find it by) starts with it.
    /// </summary>
    public async Task<HubHostInfo> FindHost()
    {
        if (this.host != null)
        {
            this.ReachedHost = true;
            return this.host;
        }

        this.Write($"discovering {this.Target} over {this.Transport.Name}");
        this.host = await this.Client
            .DiscoverAll([this.Transport])
            .Where(x => x.Transports.Count > 0 && this.Target.Matches(x))
            .FirstAsync()
            .ToTask(this.CancellationToken)
            .WaitAsync(this.Timeout(TimeSpan.FromSeconds(30)), this.CancellationToken)
            .ConfigureAwait(false);

        this.Write($"found {this.host.Name} ({this.host.HostId ?? "no host id"})");
        this.ReachedHost = true;
        return this.host;
    }


    /// <summary>
    /// Connects over this run's transport unless already connected
    /// </summary>
    public async Task Connected()
    {
        if (this.Client.Status == HubClientStatus.Connected)
        {
            this.ReachedHost = true;
            return;
        }

        var host = await this.FindHost().ConfigureAwait(false);
        await this.Client
            .Connect(host, this.ConnectOptions, this.CancellationToken)
            .WaitAsync(this.Timeout(TimeSpan.FromSeconds(30)), this.CancellationToken)
            .ConfigureAwait(false);

        if (this.Client.Transport?.GetType() != this.Transport)
            throw new ScenarioException($"Connected over {this.Client.Transport?.GetType().Name ?? "nothing"}, expected {this.Transport.Name}");

        this.Write($"connected over {this.Transport.Name}");
    }


    public string WorkFile(string name)
    {
        Directory.CreateDirectory(this.WorkDirectory);
        return Path.Combine(this.WorkDirectory, name);
    }


    /// <summary>
    /// Polls until the condition holds - never a fixed sleep
    /// </summary>
    public async Task WaitFor(Func<bool> condition, TimeSpan baseline, string what)
    {
        var deadline = DateTimeOffset.UtcNow + this.Timeout(baseline);
        while (!condition())
        {
            if (DateTimeOffset.UtcNow > deadline)
                throw new ScenarioException($"Timed out waiting for {what}");

            await Task.Delay(50, this.CancellationToken).ConfigureAwait(false);
        }
    }
}


public sealed class ScenarioException(string message) : Exception(message);
