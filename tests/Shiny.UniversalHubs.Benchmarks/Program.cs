using System.Diagnostics;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Shiny.UniversalHubs;
using Shiny.UniversalHubs.Benchmarks;

Json.AddContext(ArenaJson.Default);
var classic = args.Contains("classic");
Game game = classic ? new ClassicGame() : args.Contains("game") ? new TickingGame() : new LatestGame();
Console.WriteLine(classic ? "Classic: every input is answered and every state sent, as JSON" : game.Ticks ? "A HubGame: one-way input and latest-only state, as MessagePack" : "One-way input and latest-only state, as MessagePack (pass \"classic\" for the way it was before v4)");
Console.WriteLine($"{Program.Players} players, {Program.InputHz} Hz input, {Program.StateHz} Hz state, over loopback WebSockets");
Console.WriteLine("Host and clients share the process: allocations and CPU are both ends together.");

using var allocations = args.Contains("allocations") ? new AllocationSampler() : null;
await Program.Measure(game, "Good network", new(), TimeSpan.FromSeconds(10), stall: false);
if (args.Contains("allocations"))
{
    // only what the first run allocated: the type of every 100 KB or so
    allocations?.Print();
    return;
}
await Program.Measure(game, "20 ms + 15 ms jitter", new(TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(15)), TimeSpan.FromSeconds(6), stall: false);
await Program.Measure(game, "Narrow: 6 KB/s for each player", new(BytesPerSecond: 6 * 1024), TimeSpan.FromSeconds(8), stall: false);
// less than the smallest encoding needs: what gets through has to be new
await Program.Measure(game, "Too narrow: 3 KB/s for each player", new(BytesPerSecond: 3 * 1024), TimeSpan.FromSeconds(8), stall: false);
await Program.Measure(game, "One 2 second stall", new(), TimeSpan.FromSeconds(6), stall: true);


partial class Program
{
    public const int Players = 8;
    public const int InputHz = 60;
    public const int StateHz = 30;


    static async Task Measure(Game game, string name, NetworkConditions conditions, TimeSpan duration, bool stall)
    {
        var hostServices = new ServiceCollection().AddLogging().AddSingleton<Arena>();
        hostServices.AddUniversalServer(server =>
        {
            server
                .HttpServer(http =>
                {
                    http.Options.Address = IPAddress.Loopback;
                    http.Options.Port = 0;
                })
                .Http(o => o.Advertise = false);
            game.AddHub(server);
        });
        await using var host = hostServices.BuildServiceProvider();
        await host.GetRequiredService<IUniversalHubHost>().Start();
        var arena = host.GetRequiredService<Arena>();
        var url = new Uri(host.GetRequiredService<HttpHostTransport>().ListenUrls[0]);
        await using var link = new NetworkLink(new IPEndPoint(IPAddress.Loopback, url.Port), conditions);

        var clientServices = new ServiceCollection().AddLogging();
        game.AddClient(clientServices);
        await using var services = clientServices.BuildServiceProvider();

        var ages = new List<(long At, double Ms)>();
        var players = new List<GamePlayer>();
        for (var i = 0; i < Players; i++)
        {
            players.Add(await game.Join(services, HttpHubHost.FromUrl(link.Url), $"Player {i}", x =>
            {
                var now = Stopwatch.GetTimestamp();
                lock (ages)
                    ages.Add((now, Stopwatch.GetElapsedTime(x.Sent, now).TotalMilliseconds));
            }));
        }

        using var stop = new CancellationTokenSource();
        var running = players
            .Select(x => Tick(InputHz, () => x.Steer(new Steering(0.5f, -0.25f)), stop.Token))
            .Append(game.Ticks ? Task.CompletedTask : Tick(StateHz, () => game.Push(host, arena.Step()), stop.Token))
            .ToList();

        // past the JIT and the first connections
        await Task.Delay(TimeSpan.FromSeconds(2));
        lock (ages)
            ages.Clear();
        GC.Collect();
        var inputs = arena.Inputs;
        var (up, down) = (link.BytesToHost, link.BytesToClients);
        var allocated = GC.GetTotalAllocatedBytes(true);
        var cpu = Process.GetCurrentProcess().TotalProcessorTime;
        var collections = GC.CollectionCount(0);
        var started = Stopwatch.GetTimestamp();

        long released = 0;
        if (stall)
        {
            await Task.Delay(TimeSpan.FromSeconds(1));
            link.Stall();
            await Task.Delay(TimeSpan.FromSeconds(2));
            released = Stopwatch.GetTimestamp();
            link.Release();
            await Task.Delay(duration - TimeSpan.FromSeconds(3));
        }
        else
        {
            await Task.Delay(duration);
        }

        var seconds = Stopwatch.GetElapsedTime(started).TotalSeconds;
        allocated = GC.GetTotalAllocatedBytes(true) - allocated;
        collections = GC.CollectionCount(0) - collections;
        cpu = Process.GetCurrentProcess().TotalProcessorTime - cpu;
        inputs = arena.Inputs - inputs;
        (up, down) = (link.BytesToHost - up, link.BytesToClients - down);
        List<(long At, double Ms)> seen;
        lock (ages)
            seen = ages.ToList();

        await stop.CancelAsync();
        await Task.WhenAll(running);

        var sorted = seen.Select(x => x.Ms).Order().ToList();
        var messages = Math.Max(1, inputs + sorted.Count);
        Console.WriteLine();
        Console.WriteLine(name);
        Console.WriteLine($"  inputs     {inputs / seconds,8:F0} /s of {Players * InputHz}    up   {up / seconds / 1024,7:F1} KB/s   {(double)up / Math.Max(1, inputs),6:F0} bytes each");
        Console.WriteLine($"  states     {sorted.Count / seconds,8:F0} /s of {Players * StateHz}    down {down / seconds / 1024,7:F1} KB/s   {(double)down / Math.Max(1, sorted.Count),6:F0} bytes each, call replies included");
        Console.WriteLine($"  allocated  {(double)allocated / messages,8:F0} bytes per message   {collections} gen 0 collections   CPU {cpu.TotalSeconds / seconds * 100:F1}%");
        Console.WriteLine($"  state age  P50 {At(sorted, 0.50):F1} ms   P95 {At(sorted, 0.95):F1} ms   P99 {At(sorted, 0.99):F1} ms   max {At(sorted, 1):F1} ms");
        if (stall)
        {
            // old: made before the link came back, and so already out of date
            var after = seen.Where(x => x.At >= released && x.Ms > 200).ToList();
            Console.WriteLine($"  after the stall: {(double)after.Count / Players:F1} states over 200 ms old reached each player");
        }

        link.Stall();
        link.Release();
        foreach (var player in players)
            await player.Leave();
        await host.GetRequiredService<IUniversalHubHost>().Stop();
    }


    static double At(List<double> sorted, double percentile)
        => sorted.Count == 0 ? double.NaN : sorted[Math.Min(sorted.Count - 1, (int)(sorted.Count * percentile))];


    internal static async Task Quietly(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception)
        {
            // a call cut off by the end of the run, or one that timed out on a bad link
        }
    }


    static async Task Tick(int hz, Action action, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1.0 / hz));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
                action();
        }
        catch (OperationCanceledException)
        {
        }
    }
}
