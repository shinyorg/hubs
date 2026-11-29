using Shiny.UniversalHubs.DeviceTests;
using Shiny.UniversalHubs.DeviceTests.Runner;

// exit codes: 0 every scenario passed, 1 something failed, 2 the matrix couldn't run (a device or app missing), 64 bad usage
RunnerOptions options;
try
{
    options = RunnerOptions.Parse(args);
}
catch (HelpRequestedException)
{
    Console.WriteLine(RunnerOptions.Help);
    return 0;
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 64;
}

Shell.Verbose = options.Verbose;
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};
var ct = cts.Token;

var cells = Matrix.Build(options);
Console.WriteLine($"Matrix: {JUnitWriter.Describe(options)} - {cells.Count} cells");
if (cells.Count == 0)
{
    Console.Error.WriteLine("Nothing to run - the flags left no cells (see --list)");
    return 64;
}
if (options.List)
{
    foreach (var cell in cells)
        Console.WriteLine($"  {cell}");
    return 0;
}

// ---- preflight: every device the cells use must be there, or nothing runs ----
var devices = Matrix.DevicesIn(cells).Select(p => new TargetDevice(p, options)).ToList();
Console.WriteLine("Preflight");
var problems = new List<(TargetDevice Device, string Problem)>();
foreach (var device in devices)
{
    var problem = await device.Preflight(ct);
    Console.WriteLine(problem == null ? $"  ✓ {device}" : $"  ✗ {device.Platform}: {problem}");
    if (problem != null)
        problems.Add((device, problem));
}
if (problems.Count > 0)
{
    var missing = problems.Select(x => x.Device.Platform).ToHashSet();
    var blocked = cells.Where(c => missing.Contains(c.Host) || missing.Contains(c.Client)).ToList();
    Console.Error.WriteLine($"\nFAILED: {problems.Count} device(s) missing - {blocked.Count} of {cells.Count} cells can't run:");
    foreach (var cell in blocked)
        Console.Error.WriteLine($"  {cell}");
    Console.Error.WriteLine("Attach the device(s), or narrow the matrix on purpose with --devices / --pairs.");

    if (options.JUnitPath != null)
    {
        var failed = blocked.Select(c => new CellResult(c, [Missing("Preflight", problems.First(p => p.Device.Platform == c.Host || p.Device.Platform == c.Client).Problem)])).ToList();
        JUnitWriter.Write(options.JUnitPath, options, failed);
    }
    return 2;
}

// ---- build, install, launch ----
try
{
    if (options.Build)
    {
        foreach (var device in devices)
        {
            Console.WriteLine($"Building for {device.Platform}");
            await device.Build(ct);
        }
    }
    if (options.Launch)
    {
        foreach (var device in devices)
        {
            Console.WriteLine($"Installing and launching on {device}");
            await device.InstallAndLaunch(ct);
        }
    }
}
catch (InvalidOperationException ex)
{
    Console.Error.WriteLine($"\nFAILED: {ex.Message}");
    return 2;
}

// ---- reach every app ----
var agents = new Dictionary<string, AgentClient>();
var infos = new Dictionary<string, DeviceInfo>();
var forwarders = new List<UsbmuxForwarder>();
foreach (var device in devices)
{
    await device.ForwardAgent(ct);
    if (device.AgentUrl == null)
    {
        // the agent only listens on the phone's loopback - reach it through usbmuxd, as iproxy would
        try
        {
            var port = DeviceTestConstants.IosAgentPort;
            forwarders.Add(await UsbmuxForwarder.Start(device.Id!, port, port, ct));
            device.UseAgent($"http://127.0.0.1:{port}");
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Net.Sockets.SocketException)
        {
            Console.Error.WriteLine($"\nFAILED: can't reach the app on {device}: {ex.Message}");
            return 2;
        }
    }

    var agent = new AgentClient(device);
    try
    {
        infos[device.Platform] = await agent.WaitForApp(TimeSpan.FromMinutes(2), ct);
    }
    catch (TimeoutException ex)
    {
        Console.Error.WriteLine($"\nFAILED: {ex.Message}");
        return 2;
    }
    agents[device.Platform] = agent;

    var info = infos[device.Platform];
    Console.WriteLine($"  {device.Platform}: {info.LocalName} ({info.HostId}) at {device.AgentUrl}");
    foreach (var t in info.Transports)
        Console.WriteLine($"    {(t.Problem == null ? "✓" : "✗")} {t.Name}{(t.Problem == null ? "" : " - " + t.Problem)}");
}

// ---- run every cell ----
var results = new List<CellResult>();
foreach (var cell in cells)
{
    Console.WriteLine($"\n▶ {cell}");
    var host = infos[cell.Host];
    var hostState = host.Transports.Single(x => x.Name == cell.Transport);
    var clientState = infos[cell.Client].Transports.Single(x => x.Name == cell.Transport);

    // a device that is here but can't use this transport fails the cell - with the reason - and the rest still run
    var unusable = !hostState.HostRunning ? $"{cell.Host}: {hostState.Problem}" : !clientState.ClientSupported ? $"{cell.Client}: {clientState.Problem}" : null;
    if (unusable != null)
    {
        Console.WriteLine($"  ✗ can't run: {unusable}");
        results.Add(new CellResult(cell, [Missing("Preflight", unusable)]));
    }
    else
    {
        results.Add(new CellResult(cell, await RunCell(agents[cell.Client], cell, host, options, ct)));
    }
}

// ---- summary ----
var total = results.Sum(x => x.Results.Count);
var failures = results.Sum(x => x.Results.Count(r => !r.Passed));
Console.WriteLine($"\n{(failures == 0 ? "PASSED" : "FAILED")}: {total - failures} passed, {failures} failed, {results.Count} cells ({JUnitWriter.Describe(options)})");
foreach (var cell in results.Where(x => x.Results.Any(r => !r.Passed)))
{
    foreach (var r in cell.Results.Where(r => !r.Passed))
        Console.WriteLine($"  ✗ {cell.Cell.Name} {r.Name}: {r.Message}");
}

if (options.JUnitPath != null)
{
    JUnitWriter.Write(options.JUnitPath, options, results);
    Console.WriteLine($"JUnit: {Path.GetFullPath(options.JUnitPath)}");
}

foreach (var agent in agents.Values)
    agent.Dispose();
foreach (var forwarder in forwarders)
    await forwarder.DisposeAsync();
foreach (var device in devices)
    device.StopLogging();
Console.WriteLine($"Logs: {options.LogDirectory}");

return failures == 0 ? 0 : 1;


static async Task<List<ScenarioRunResult>> RunCell(AgentClient client, MatrixCell cell, DeviceInfo host, RunnerOptions options, CancellationToken ct)
{
    // Bluetooth has no HostId to match by - a host is found by the name its advertisement carries
    var name = cell.Transport == TransportNames.BluetoothLE ? host.BleName ?? host.LocalName : host.LocalName;
    var request = new ScenarioRunRequest(cell.Transport, host.HostId, name, options.Filter, options.Patience);
    try
    {
        var started = await client.Run(request, ct);
        var printed = 0;
        ScenarioRunStatus status;
        do
        {
            await Task.Delay(1000, ct);
            status = await client.Status(ct);
            foreach (var r in status.Results.Skip(printed))
                Console.WriteLine($"  {(r.Passed ? "✓" : "✗")} {r.Name} ({r.DurationMs / 1000:0.0}s){(r.Passed ? "" : " - " + r.Message)}");
            printed = status.Results.Count;
        }
        while (status.Running && status.RunId == started.RunId);

        // a run that ended early (the app crashed or was killed) is short of its scenarios - those are failures too
        var missing = started.Total - status.Results.Count;
        return missing > 0
            ? [.. status.Results, Missing("Incomplete", $"the run ended with {missing} scenario(s) not run")]
            : status.Results;
    }
    catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException && !ct.IsCancellationRequested)
    {
        Console.WriteLine($"  ✗ {ex.Message}");
        return [Missing("Run", ex.Message)];
    }
}


static ScenarioRunResult Missing(string name, string why) => new(name, false, 0, why, null, [], []);
