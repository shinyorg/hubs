namespace Shiny.UniversalHubs.DeviceTests.Runner;

/// <summary>
/// One cell: <paramref name="Host"/> serves the scenario hub, <paramref name="Client"/> runs the scenarios against it
/// over <paramref name="Transport"/>
/// </summary>
public sealed record MatrixCell(string Host, string Client, string Transport)
{
    public string Name => $"{this.Transport}.{this.Host}-hosts.{this.Client}-joins";
    public override string ToString() => $"{this.Transport,-12} {this.Host} hosts, {this.Client} joins";
}


public static class Matrix
{
    // what each platform's app uses - Multipeer is Apple only; Nearby is off in the device tests for now (see
    // DeviceTestSetup) - add it back for Android here when it is back there
    static readonly Dictionary<string, string[]> Supported = new()
    {
        [Platforms.Ios] = [TransportNames.BluetoothLE, TransportNames.Http, TransportNames.HttpSse, TransportNames.Multipeer],
        [Platforms.MacOS] = [TransportNames.BluetoothLE, TransportNames.Http, TransportNames.HttpSse, TransportNames.Multipeer],
        [Platforms.Android] = [TransportNames.BluetoothLE, TransportNames.Http, TransportNames.HttpSse]
    };


    public static IReadOnlyList<MatrixCell> Build(RunnerOptions options)
    {
        var devices = RunnerOptions.AllPlatforms.Where(options.Devices.Contains).ToList();
        var cells = new List<MatrixCell>();

        for (var a = 0; a < devices.Count; a++)
        {
            for (var b = a + 1; b < devices.Count; b++)
            {
                var first = devices[a];
                var second = devices[b];
                var shared = TransportNames.All
                    .Where(t => Supported[first].Contains(t) && Supported[second].Contains(t))
                    .Where(t => options.Transports == null || options.Transports.Contains(t))
                    .Where(_ => options.Pairs == null || options.Pairs.Any(p => IsPair(p, first, second)));

                foreach (var transport in shared)
                {
                    cells.Add(new MatrixCell(first, second, transport));
                    cells.Add(new MatrixCell(second, first, transport));
                }
            }
        }
        return cells;
    }


    /// <summary>The devices the cells actually use - what preflight requires</summary>
    public static IReadOnlyList<string> DevicesIn(IEnumerable<MatrixCell> cells)
        => cells.SelectMany(x => new[] { x.Host, x.Client }).Distinct().OrderBy(x => Array.IndexOf(RunnerOptions.AllPlatforms, x)).ToList();


    static bool IsPair(string pair, string a, string b)
    {
        var parts = pair.Split('-', StringSplitOptions.TrimEntries);
        return parts.Length == 2 && ((parts[0] == a && parts[1] == b) || (parts[0] == b && parts[1] == a));
    }
}
