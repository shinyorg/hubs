using System.Collections.Concurrent;
using System.Reactive.Linq;
using System.Threading.Channels;

namespace Shiny.UniversalHubs.Scenarios;

/// <summary>
/// The host a scenario run is aimed at. Wi-Fi, Multipeer and Nearby advertise a HostId; a Bluetooth advertisement has
/// no room for one, so over Bluetooth the host is matched by its advertised name - or, when the name a scanner reports
/// can't be trusted, by asking it (<see cref="ScenarioHostIds"/>).
/// </summary>
public sealed record ScenarioTarget(string? HostId, string? Name)
{
    public bool Matches(HubHostInfo host)
        => (this.HostId != null && host.HostId == this.HostId) || (this.Name != null && host.Name == this.Name);

    public override string ToString() => this.HostId ?? this.Name ?? "(any host)";
}


/// <summary>
/// The HostId each device gave when asked over a connection, by its endpoint key (over Bluetooth, the peripheral) -
/// shared by a run's contexts so a device is asked once.
/// </summary>
/// <remarks>
/// An Apple scanner can report a stale advertised name for an iPhone: iOS puts the name in the scan response, and a Mac
/// that knows the phone (the same Apple ID) kept serving one from days before - every launch's new name went unseen, and
/// the host was never found by name. A host seen with no HostId and a name that doesn't match is connected to and asked.
/// </remarks>
/// <param name="endpointKey">Identifies the device behind a sighting - null for one that can't be told apart</param>
public sealed class ScenarioHostIds(Func<HubHostInfo, string?> endpointKey)
{
    readonly ConcurrentDictionary<string, string> ids = new();

    public string? KeyOf(HubHostInfo host) => endpointKey(host);
    public string? Get(string key) => this.ids.TryGetValue(key, out var id) ? id : null;
    public void Set(string key, string hostId) => this.ids[key] = hostId;
}


/// <summary>
/// One scenario run's view of the world: the client, the one transport it may use, and the host it is aimed at
/// </summary>
public sealed class ScenarioContext
{
    readonly List<string> log = new();
    readonly Dictionary<string, double> metrics = new();
    readonly ScenarioHostIds? hostIds;
    HubHostInfo? host;


    public ScenarioContext(
        IUniversalHubClient<IScenarioHub> client,
        Type transport,
        ScenarioTarget target,
        string clientName,
        string workDirectory,
        string? ownHostId = null,
        double patience = 1.0,
        HubHostInfo? knownHost = null,
        IUniversalHubClient<IScenarioSideHub>? sideClient = null,
        HubHostInfo? knownSideHost = null,
        ScenarioHostIds? hostIds = null
    )
    {
        this.hostIds = hostIds;
        this.host = knownHost;
        this.SideClient = sideClient;
        this.sideHost = knownSideHost;
        this.Client = client;
        this.Transport = transport;
        this.Target = target;
        this.ClientName = clientName;
        this.WorkDirectory = workDirectory;
        this.OwnHostId = ownHostId;
        this.Patience = patience;
    }


    public IUniversalHubClient<IScenarioHub> Client { get; }

    /// <summary>A second hub client in the same app, for the two-hubs-on-one-device scenarios - null where there's none</summary>
    public IUniversalHubClient<IScenarioSideHub>? SideClient { get; }
    HubHostInfo? sideHost;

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

    /// <summary>
    /// What the scenario is doing right now ("connecting", "uploading 37%") - shown live by the device-test app and
    /// runner while a long scenario runs. Null until the scenario reports a step.
    /// </summary>
    public string? Step { get; private set; }

    /// <summary>
    /// Raised with each new <see cref="Step"/>
    /// </summary>
    public event Action<string>? StepChanged;

    /// <summary>
    /// Reports what the scenario is doing now. Not written to the log - call <see cref="Write"/> for that.
    /// </summary>
    public void Report(string step)
    {
        this.Step = step;
        this.StepChanged?.Invoke(step);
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
        this.Report($"looking for {this.Target} over {this.Transport.Name}");
        this.host = await this.Find(() => this.Client.DiscoverAll([this.Transport]), this.AskHostId).ConfigureAwait(false);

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
        this.Report($"connecting to {host.Name} over {this.Transport.Name}");
        await this.Client
            .Connect(host, this.ConnectOptions, this.CancellationToken)
            .WaitAsync(this.Timeout(TimeSpan.FromSeconds(30)), this.CancellationToken)
            .ConfigureAwait(false);

        if (this.Client.Transport?.GetType() != this.Transport)
            throw new ScenarioException($"Connected over {this.Client.Transport?.GetType().Name ?? "nothing"}, expected {this.Transport.Name}");

        this.Write($"connected over {this.Transport.Name}");
    }


    /// <summary>
    /// Connects the side hub's client to the same host over this run's transport, unless it already is
    /// </summary>
    public async Task SideConnected()
    {
        var side = this.SideClient ?? throw new ScenarioException("this run has no side hub client");
        if (side.Status == HubClientStatus.Connected)
            return;

        this.Report($"connecting the side hub over {this.Transport.Name}");
        // the main client has found (and if need be asked) the host by now - the side hub matches the same device
        this.sideHost ??= await this.Find(() => side.DiscoverAll([this.Transport]), null).ConfigureAwait(false);

        await side
            .Connect(this.sideHost, this.ConnectOptions, this.CancellationToken)
            .WaitAsync(this.Timeout(TimeSpan.FromSeconds(30)), this.CancellationToken)
            .ConfigureAwait(false);
        this.Write($"side hub connected over {this.Transport.Name}");
    }


    /// <summary>
    /// The first host the discovery reports that is the target: by HostId or name, or - seen with no HostId under another
    /// name - by the HostId it gives when asked. Asking connects, which stops the scan, so discovery starts again after.
    /// </summary>
    async Task<HubHostInfo> Find(Func<IObservable<HubHostInfo>> discover, Func<HubHostInfo, Task<string?>>? ask)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(this.CancellationToken);
        cts.CancelAfter(this.Timeout(TimeSpan.FromSeconds(30)));
        var asked = new HashSet<string>();
        try
        {
            HubHostInfo? found = null;
            while (found == null)
            {
                var (match, toAsk) = await this.Watch(discover(), asked, ask != null, cts.Token).ConfigureAwait(false);
                found = match;
                if (toAsk != null)
                {
                    var (candidate, key) = toAsk.Value;
                    asked.Add(key);
                    var hostId = await ask!(candidate).ConfigureAwait(false);
                    this.Write($"{candidate.Name} gave no HostId over {this.Transport.Name} - asked, it is {hostId ?? "unreachable"}");
                    if (hostId != null)
                        this.hostIds!.Set(key, hostId);
                    if (hostId != null && hostId == this.Target.HostId)
                        found = candidate with { HostId = hostId };
                }
            }
            return found;
        }
        catch (OperationCanceledException) when (!this.CancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"{this.Target} wasn't found over {this.Transport.Name} within {this.Timeout(TimeSpan.FromSeconds(30))}");
        }
    }


    /// <summary>
    /// Runs one discovery until it reports the target, or a host to ask (when asking is allowed)
    /// </summary>
    async Task<(HubHostInfo? Match, (HubHostInfo Host, string Key)? ToAsk)> Watch(
        IObservable<HubHostInfo> discovery,
        HashSet<string> asked,
        bool canAsk,
        CancellationToken cancellationToken
    )
    {
        var seen = Channel.CreateUnbounded<HubHostInfo>();
        using var scan = discovery
            .Where(x => x.Transports.Count > 0)
            .Subscribe(x => seen.Writer.TryWrite(x), ex => seen.Writer.TryComplete(ex), () => seen.Writer.TryComplete());

        await foreach (var x in seen.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            var key = x.HostId == null && this.Target.HostId != null ? this.hostIds?.KeyOf(x) : null;
            var known = key == null ? null : this.hostIds!.Get(key);
            if (this.Target.Matches(x))
                return (x, null);
            if (known != null && known == this.Target.HostId)
                return (x with { HostId = known }, null);
            if (key != null && known == null && canAsk && !asked.Contains(key))
                return (null, (x, key));
        }

        // the discovery ended (a connect elsewhere stopped the scan) - start another
        return (null, null);
    }


    /// <summary>
    /// Connects to a host seen with no HostId and asks the scenario hub for it - null when it can't be reached
    /// </summary>
    async Task<string?> AskHostId(HubHostInfo candidate)
    {
        this.Report($"asking {candidate.Name} over {this.Transport.Name} who it is");
        try
        {
            await this.Client
                .Connect(candidate, this.ConnectOptions, this.CancellationToken)
                .WaitAsync(this.Timeout(TimeSpan.FromSeconds(30)), this.CancellationToken)
                .ConfigureAwait(false);
            return await this.Hub.HostId().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !this.CancellationToken.IsCancellationRequested)
        {
            this.Write($"couldn't ask {candidate.Name}: {ex.Message}");
            return null;
        }
        finally
        {
            if (this.Client.Status != HubClientStatus.Disconnected)
                await this.Client.Disconnect().ConfigureAwait(false);
        }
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
        // the process clock, as Task.Delay keeps - not the wall clock, which jumps ahead when the machine sleeps mid-run
        var timeout = this.Timeout(baseline);
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (waited.Elapsed > timeout)
                throw new ScenarioException($"Timed out waiting for {what}");

            await Task.Delay(50, this.CancellationToken).ConfigureAwait(false);
        }
    }
}


public sealed class ScenarioException(string message) : Exception(message);
