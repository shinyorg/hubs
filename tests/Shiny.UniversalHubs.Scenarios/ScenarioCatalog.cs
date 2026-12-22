using System.Diagnostics;

namespace Shiny.UniversalHubs.Scenarios;

/// <summary>
/// One check, run as a client against the scenario host. <paramref name="Name"/> is "Area.Check" - filters match on
/// either part.
/// </summary>
public sealed record Scenario(string Name, TimeSpan Timeout, Func<ScenarioContext, Task> Run)
{
    public string Area => this.Name[..this.Name.IndexOf('.')];
}


/// <summary>
/// Every scenario, in the order a run takes them. Disconnects go last - each scenario connects if it isn't connected,
/// so the order only matters for speed.
/// </summary>
public static class ScenarioCatalog
{
    static readonly TimeSpan Short = TimeSpan.FromSeconds(30);
    static readonly TimeSpan Long = TimeSpan.FromMinutes(3);

    public static IReadOnlyList<Scenario> All { get; } =
    [
        new("Discovery.FindsHost", Short, FindsHost),
        new("Discovery.NotItself", Short, NotItself),

        new("Calls.Connect", Short, Connect),
        new("Calls.Echo", Short, Echo),
        new("Calls.Errors", Short, Errors),
        new("Calls.PushesInOrder", Short, PushesInOrder),
        new("Calls.OneWay", Short, OneWay),
        new("Calls.LatestState", Short, LatestState),
        new("Calls.Stream", Short, Stream),
        new("Calls.StreamCancel", Short, StreamCancel),
        new("Calls.Rename", Short, Rename),
        new("Calls.ClientCall", Short, ClientCall),

        new("Accept.HostProperties", Short, AcceptedHostProperties),

        new("Lanes.FileArgument", Long, c => FileArgument(c, 256 * 1024)),
        new("Lanes.FileResult", Long, c => FileResult(c, 256 * 1024)),
        new("Lanes.ClientStream", Short, ClientStream),
        new("Lanes.Media", Short, CallMedia),
        new("Lanes.CallsMeanwhile", Long, CallsMeanwhile),

        new("TwoHubs.FilesOnOneDevice", Long, TwoHubsFiles),
        new("TwoHubs.OneDevice", Short, TwoHubsOneDevice),

        new("Link.Latency", Short, Latency),
        new("Link.SignalStrength", Short, SignalStrength),

        new("Disconnect.ClientLeaves", Short, ClientLeaves),
        new("Disconnect.HostKicks", Short, HostKicks)
    ];


    /// <summary>
    /// Comma-separated, case-insensitive prefixes of "Area" or "Area.Check" - null or empty is everything
    /// </summary>
    public static IReadOnlyList<Scenario> Filter(string? filter)
    {
        if (String.IsNullOrWhiteSpace(filter))
            return All;

        var prefixes = filter.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return All.Where(s => prefixes.Any(p => s.Name.StartsWith(p, StringComparison.OrdinalIgnoreCase))).ToList();
    }


    // ---- discovery ----

    static async Task FindsHost(ScenarioContext c)
    {
        var host = await c.FindHost();
        Check(host.Endpoints.ContainsKey(c.Transport), $"the host isn't listed over {c.Transport.Name}");
    }


    // the client's own app hosts too - it must not list itself, on any transport
    static async Task NotItself(ScenarioContext c)
    {
        if (c.OwnHostId == null)
        {
            c.Write("this client's app runs no server - nothing to leave out");
            return;
        }

        var seen = new List<HubHostInfo>();
        using var scan = c.Client.DiscoverAll().Subscribe(x =>
        {
            lock (seen)
                seen.Add(x);
        });
        await c.FindHost();
        await Task.Delay(TimeSpan.FromSeconds(3), c.CancellationToken);   // give every transport time to report (a window, not a wait for a condition)

        lock (seen)
            Check(seen.All(x => x.HostId != c.OwnHostId), "discovery listed this app's own server");
    }


    // ---- calls ----

    static async Task Connect(ScenarioContext c)
    {
        await c.Connected();
        Check(await c.Hub.WhoAmI() == c.ClientName, "the host doesn't see the client's name");

        var hostId = await c.Hub.HostId();
        Check(c.Target.HostId == null || hostId == c.Target.HostId, $"connected to {hostId}, expected {c.Target.HostId}");
    }


    // the host's acceptor ran on this transport's own accept point, and what it attached reached the hub
    static async Task AcceptedHostProperties(ScenarioContext c)
    {
        await c.Connected();
        var by = await c.Hub.AcceptedBy();
        var expected = c.Client.Transport?.DisplayName;
        Check(by != null, "the host's acceptor attached nothing - it didn't run, or its host properties were lost");
        Check(by == expected, $"accepted on {by}, connected over {expected}");
    }


    static async Task Echo(ScenarioContext c)
    {
        await c.Connected();
        var text = new string('x', 2000) + Guid.NewGuid();   // longer than one BLE frame
        var timer = Stopwatch.StartNew();
        Check(await c.Hub.Echo(text) == text, "echo came back different");
        c.Metric("echoMs", timer.Elapsed.TotalMilliseconds);
    }


    static async Task Errors(ScenarioContext c)
    {
        await c.Connected();
        try
        {
            await c.Hub.Fail("on purpose");
        }
        catch (HubException ex)
        {
            Check(ex.Message.Contains("on purpose", StringComparison.Ordinal), $"the host's message didn't come through: {ex.Message}");
            Check(await c.Hub.Echo("still here") == "still here", "the connection didn't survive a failed call");
            return;
        }
        throw new ScenarioException("a failing call didn't throw");
    }


    static async Task PushesInOrder(ScenarioContext c)
    {
        await c.Connected();
        const int count = 50;
        var received = new List<int>();
        void OnNumbered(int i)
        {
            lock (received)
                received.Add(i);
        }

        c.Hub.Numbered += OnNumbered;
        try
        {
            await c.Hub.PushSequence(count);
            await c.WaitFor(() => { lock (received) return received.Count >= count; }, Short, $"{count} pushes");
            lock (received)
                Check(received.SequenceEqual(Enumerable.Range(0, count)), "pushes arrived out of order or repeated");
        }
        finally
        {
            c.Hub.Numbered -= OnNumbered;
        }
    }


    static async Task ClientCall(ScenarioContext c)
    {
        await c.Connected();
        const int pushes = 20;
        var received = new List<int>();
        void OnNumbered(int i)
        {
            lock (received)
                received.Add(i);
        }

        c.Hub.Numbered += OnNumbered;
        try
        {
            // the question arrives after the pushes the host made before it
            var pushesSeen = -1;
            c.Hub.Question = q =>
            {
                lock (received)
                    pushesSeen = received.Count;
                return Task.FromResult("re:" + q);
            };
            var timer = Stopwatch.StartNew();
            var answer = await c.Hub.AskMe("hello", pushes);
            c.Metric("clientCallMs", timer.Elapsed.TotalMilliseconds);
            Check(answer == "re:hello", $"the host got '{answer}' back");
            Check(pushesSeen == pushes, $"the question overtook pushes: the client had {pushesSeen} of {pushes}");

            // a handler that fails reaches the host as an error, and the connection carries on
            c.Hub.Question = _ => throw new InvalidOperationException("not telling");
            var failed = await c.Hub.AskMe("again", 0);
            Check(failed.StartsWith("failed:", StringComparison.Ordinal) && failed.Contains("not telling", StringComparison.Ordinal), $"the handler's failure came back as '{failed}'");
            Check(await c.Hub.Echo("still here") == "still here", "the connection didn't survive a failed client call");
        }
        finally
        {
            c.Hub.Numbered -= OnNumbered;
            c.Hub.Question = null!;
        }
    }


    static async Task Stream(ScenarioContext c)
    {
        await c.Connected();
        var items = new List<int>();
        await foreach (var i in c.Hub.Count(100, c.CancellationToken))
            items.Add(i);

        Check(items.SequenceEqual(Enumerable.Range(1, 100)), "the stream's items were wrong");
    }


    static async Task StreamCancel(ScenarioContext c)
    {
        await c.Connected();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(c.CancellationToken);
        var taken = 0;
        try
        {
            await foreach (var _ in c.Hub.Count(1_000_000, cts.Token))
            {
                taken++;
                if (taken == 5)
                    cts.Cancel();
            }
        }
        catch (OperationCanceledException)
        {
        }

        Check(taken >= 5, "the stream ended early");
        Check(await c.Hub.Echo("after cancel") == "after cancel", "the connection didn't survive a cancelled stream");
    }


    static async Task Rename(ScenarioContext c)
    {
        await c.Connected();
        var renamed = c.ClientName + "-renamed";
        await c.Client.Rename(renamed, c.CancellationToken);
        Check(await c.Hub.WhoAmI() == renamed, "the host didn't see the new name");
        await c.Client.Rename(c.ClientName, c.CancellationToken);
    }


    // ---- files, media and streams as arguments and results ----

    static async Task FileArgument(ScenarioContext c, int size)
    {
        await c.Connected();
        var local = c.WorkFile($"arg-{Guid.NewGuid():N}.bin");
        await ScenarioFiles.WriteRandom(local, size);
        var expected = await ScenarioFiles.Describe(local);

        var file = HubFile.FromPath(local);
        double? last = null;
        file.Progress += (_, x) => last = x.Fraction;
        var timer = Stopwatch.StartNew();
        var held = await c.Hub.TakeFile(file);
        c.Metric("bytesPerSecond", size / Math.Max(timer.Elapsed.TotalSeconds, 0.001));

        Check(held.Length == size, $"the host read {held.Length} of {size} bytes");
        Check(held.Sha256 == expected.Sha256, "the host read something other than what was sent");
        Check(last >= 1.0, $"progress ended at {last:P0}");
        File.Delete(local);
    }


    static async Task FileResult(ScenarioContext c, int size)
    {
        await c.Connected();
        var local = c.WorkFile($"result-{Guid.NewGuid():N}.bin");
        await using var file = await c.Hub.GiveFile(size);
        var timer = Stopwatch.StartNew();
        await file.SaveTo(local, c.CancellationToken);
        c.Metric("bytesPerSecond", size / Math.Max(timer.Elapsed.TotalSeconds, 0.001));

        var got = await ScenarioFiles.Describe(local);
        Check(got.Length == size, $"got {got.Length} of {size} bytes");
        Check(got.Sha256 == file.Properties?["sha256"], "the file differs from the host's");
        File.Delete(local);
    }


    static async Task ClientStream(ScenarioContext c)
    {
        await c.Connected();
        static async IAsyncEnumerable<int> Numbers()
        {
            for (var i = 1; i <= 2000; i++)
            {
                if (i % 100 == 0)
                    await Task.Yield();
                yield return i;
            }
        }
        var sum = await c.Hub.Sum(Numbers());
        Check(sum == 2000L * 2001 / 2, $"the host added the stream up to {sum}");
    }


    static async Task CallMedia(ScenarioContext c)
    {
        await c.Connected();
        await using var media = await c.Hub.OpenEcho();
        await using var reader = media.Receive(c.CancellationToken).GetAsyncEnumerator(c.CancellationToken);
        for (var i = 0; i < 50; i++)
        {
            var packet = new byte[500];
            Random.Shared.NextBytes(packet);
            BitConverter.TryWriteBytes(packet, i);
            await media.Send(packet, c.CancellationToken);
            Check(await reader.MoveNextAsync(), $"the media closed after {i} packets");
            Check(reader.Current.Data.Span.SequenceEqual(packet), $"packet {i} came back different");
        }
    }


    // a file under way doesn't hold the hub's calls up
    static async Task CallsMeanwhile(ScenarioContext c)
    {
        await c.Connected();
        var transfer = FileArgument(c, 512 * 1024);
        var calls = 0;
        do
        {
            Check(await c.Hub.Echo("meanwhile") == "meanwhile", "wrong answer");
            calls++;
        }
        while (!transfer.IsCompleted);
        await transfer;
        c.Metric("callsMeanwhile", calls);
    }


    // ---- two hubs on one device ----

    // two hub clients in one app on the same host: over Bluetooth and Nearby they share the device's one link. A file on
    // one hub doesn't hold the other up, and keeps working after the other leaves
    static async Task TwoHubsFiles(ScenarioContext c)
    {
        if (c.SideClient == null)
        {
            c.Write("no side hub client in this run - nothing to share");
            return;
        }

        await c.Connected();
        await c.SideConnected();

        var size = 64 * 1024;
        var local = c.WorkFile($"two-{Guid.NewGuid():N}.bin");
        await ScenarioFiles.WriteRandom(local, size);
        var expected = await ScenarioFiles.Describe(local);

        async Task Send()
        {
            var held = await c.Hub.TakeFile(HubFile.FromPath(local));
            Check(held.Sha256 == expected.Sha256, "the file arrived different");
        }

        // the side hub answers while a file is under way on the main one
        var sending = Send();
        Check(await c.SideClient.Hub.Ping() == "pong", "the side hub didn't answer");
        await sending;

        // one hub client leaving leaves the other's files working
        await c.SideClient.Disconnect();
        await Send();
        File.Delete(local);
    }


    // the host sees both of this app's hubs as one device: always when it paired, and over the radios that carry every hub on
    // one link (Bluetooth, Nearby). HTTP and Multipeer can't tell, and say so rather than guess.
    static async Task TwoHubsOneDevice(ScenarioContext c)
    {
        if (c.SideClient == null)
        {
            c.Write("no side hub client in this run - nothing to compare");
            return;
        }

        await c.Connected();
        await c.SideConnected();
        var device = await c.Hub.MyDevice();
        var tells = device.Paired || c.Transport.Name.Contains("Ble", StringComparison.Ordinal) || c.Transport.Name.Contains("Nearby", StringComparison.Ordinal);
        if (tells)
        {
            Check(device.Known, $"the host can't tell the device over {c.Transport.Name}");
            Check(
                device.Hubs.SequenceEqual([ScenarioConstants.HubName, ScenarioConstants.SideHubName]),
                $"the host sees this device with {String.Join(", ", device.Hubs)}"
            );
        }
        else
        {
            Check(!device.Known, $"{c.Transport.Name} named a device it has no way to know");
        }
        c.Write(device.Known ? $"one device with {String.Join(" and ", device.Hubs)}{(device.Paired ? ", paired" : "")}" : "the host can't tell devices apart here");

        // one hub leaving leaves the device with one
        await c.SideClient.Disconnect();
        if (tells)
        {
            // the host lets it go once the link says so
            var left = await c.Hub.MyDevice();
            for (var i = 0; i < 100 && left.Hubs.Length != 1; i++)
            {
                await Task.Delay(50, c.CancellationToken);
                left = await c.Hub.MyDevice();
            }
            Check(left.Hubs.SequenceEqual([ScenarioConstants.HubName]), $"after the side hub left, the host sees {String.Join(", ", left.Hubs)}");
        }
    }


    // ---- link quality ----

    // every first-party transport answers pings - the round trip and LatencyChanged, as a metric for the matrix
    static async Task Latency(ScenarioContext c)
    {
        await c.Connected();
        Check(c.Client.CanMeasureLatency, $"{c.Transport.Name} doesn't measure latency");

        var raised = 0;
        void OnChanged(object? sender, TimeSpan _) => Interlocked.Increment(ref raised);
        c.Client.LatencyChanged += OnChanged;
        try
        {
            var samples = new List<double>();
            for (var i = 0; i < 5; i++)
                samples.Add((await c.Client.MeasureLatency(c.CancellationToken)).TotalMilliseconds);

            Check(raised == 5, $"LatencyChanged was raised {raised} times for 5 pings");
            Check(c.Client.Latency is { } latest && latest > TimeSpan.Zero, "Latency wasn't kept");
            Check(samples.All(x => x > 0), "a round trip of no time");
            samples.Sort();
            c.Metric("latencyMedianMs", samples[2]);
            c.Metric("latencyMaxMs", samples[^1]);
        }
        finally
        {
            c.Client.LatencyChanged -= OnChanged;
        }
    }


    // a number only over Bluetooth - the radio link the app can read; null everywhere else
    static async Task SignalStrength(ScenarioContext c)
    {
        await c.Connected();
        var rssi = await c.Client.ReadSignalStrength(c.CancellationToken);
        if (c.Transport.Name.Contains("Ble", StringComparison.Ordinal))
        {
            Check(rssi is < 20 and > -128, $"Bluetooth signal strength {rssi?.ToString() ?? "null"} isn't a dBm reading");
            c.Metric("rssiDbm", rssi!.Value);
        }
        else
        {
            Check(rssi == null, $"{c.Transport.Name} reported a signal strength ({rssi}) it has no way to read");
        }
    }


    // ---- disconnects ----

    static async Task ClientLeaves(ScenarioContext c)
    {
        await c.Connected();
        await c.Client.Disconnect();
        Check(c.Client.Status == HubClientStatus.Disconnected, $"status is {c.Client.Status} after Disconnect");

        // ask the host how we left, over a new connection
        await c.Connected();
        var timeout = c.Timeout(Short);
        var waited = System.Diagnostics.Stopwatch.StartNew();
        var how = await c.Hub.LastDisconnect(c.ClientName);
        while (how == null && waited.Elapsed < timeout)
        {
            await Task.Delay(100, c.CancellationToken);
            how = await c.Hub.LastDisconnect(c.ClientName);
        }
        Check(how != null, "the host never saw the client leave");
        Check(how!.StartsWith(nameof(HubDisconnectReason.ClientDisconnect), StringComparison.Ordinal), $"the host saw the client leave as {how}");
    }


    static async Task HostKicks(ScenarioContext c)
    {
        await c.Connected();
        HubDisconnect? disconnect = null;
        void OnDisconnected(object? _, HubDisconnect d) => disconnect = d;

        c.Client.Disconnected += OnDisconnected;
        try
        {
            await c.Hub.Kick("scenario kick");
            await c.WaitFor(() => disconnect != null, Short, "the host's disconnect");
            Check(disconnect!.Reason == HubDisconnectReason.ServerDisconnect, $"disconnected as {disconnect.Reason}");
            Check(disconnect.Description == "scenario kick", $"the host's reason didn't come through: {disconnect.Description}");
        }
        finally
        {
            c.Client.Disconnected -= OnDisconnected;
        }
    }


    static async Task OneWay(ScenarioContext c)
    {
        await c.Connected();
        var before = (await c.Hub.Notes()).Length;
        for (var i = 0; i < 5; i++)
            c.Hub.Note(i);

        // a call made after them runs after they started - over a transport that answers them all the same, once they ran
        int[] notes = [];
        for (var i = 0; i < 100 && notes.Length < 5; i++)
        {
            notes = (await c.Hub.Notes())[before..];
            if (notes.Length < 5)
                await Task.Delay(50);
        }
        Check(notes.Order().SequenceEqual([0, 1, 2, 3, 4]), $"the host was told {String.Join(", ", notes)}");
    }


    static async Task LatestState(ScenarioContext c)
    {
        await c.Connected();
        const int Count = 100;
        var gate = new object();
        var seen = new Dictionary<string, List<int>> { ["a"] = [], ["b"] = [] };
        void OnPosition(string thing, int value)
        {
            lock (gate)
                seen[thing].Add(value);
        }

        bool Settled()
        {
            lock (gate)
                return seen["a"].LastOrDefault() == Count && seen["b"].LastOrDefault() == -Count;
        }

        c.Hub.Position += OnPosition;
        try
        {
            await c.Hub.PushPositions(Count);
            await c.WaitFor(Settled, Short, "the newest position of both things");
            lock (gate)
            {
                Check(seen["a"].SequenceEqual(seen["a"].Order()), "an older position came after a newer one");
                c.Write($"{seen["a"].Count} of {Count} positions were sent for each");
            }
        }
        finally
        {
            c.Hub.Position -= OnPosition;
        }
    }


    static void Check(bool condition, string failure)
    {
        if (!condition)
            throw new ScenarioException(failure);
    }
}
