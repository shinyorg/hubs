using System.Globalization;
using System.Xml.Linq;

namespace Shiny.UniversalHubs.DeviceTests.Runner;

public sealed record CellResult(MatrixCell Cell, List<ScenarioRunResult> Results);


/// <summary>
/// One testsuite per matrix cell, one testcase per scenario. The run's matrix - full or narrowed, and how - is a
/// property, so a narrowed run can't be mistaken for a full one.
/// </summary>
public static class JUnitWriter
{
    public static void Write(string path, RunnerOptions options, IReadOnlyList<CellResult> cells)
    {
        var suites = new XElement("testsuites",
            new XAttribute("name", "Shiny.UniversalHubs.DeviceTests"),
            new XAttribute("tests", cells.Sum(x => x.Results.Count)),
            new XAttribute("failures", cells.Sum(x => x.Results.Count(r => !r.Passed))),
            new XElement("properties",
                new XElement("property", new XAttribute("name", "matrix"), new XAttribute("value", Describe(options))))
        );

        foreach (var cell in cells)
        {
            suites.Add(new XElement("testsuite",
                new XAttribute("name", cell.Cell.Name),
                new XAttribute("tests", cell.Results.Count),
                new XAttribute("failures", cell.Results.Count(x => !x.Passed)),
                new XAttribute("time", Seconds(cell.Results.Sum(x => x.DurationMs))),
                cell.Results.Select(r => TestCase(cell.Cell, r))
            ));
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        new XDocument(suites).Save(path);
    }


    public static string Describe(RunnerOptions options)
    {
        if (!options.IsNarrowed)
            return "full";

        var parts = new List<string> { $"devices={String.Join(',', options.Devices)}" };
        if (options.Pairs != null)
            parts.Add($"pairs={String.Join(',', options.Pairs)}");
        if (options.Transports != null)
            parts.Add($"transports={String.Join(',', options.Transports)}");
        if (options.Filter != null)
            parts.Add($"filter={options.Filter}");

        return "narrowed: " + String.Join(' ', parts);
    }


    static XElement TestCase(MatrixCell cell, ScenarioRunResult r)
    {
        var testCase = new XElement("testcase",
            new XAttribute("classname", cell.Name),
            new XAttribute("name", r.Name),
            new XAttribute("time", Seconds(r.DurationMs))
        );

        if (!r.Passed)
            testCase.Add(new XElement("failure", new XAttribute("message", r.Message ?? "failed"), r.StackTrace ?? r.Message ?? ""));

        var output = r.Log.Concat(r.Metrics.Select(m => $"metric {m.Key}={m.Value.ToString("0.###", CultureInfo.InvariantCulture)}"));
        testCase.Add(new XElement("system-out", String.Join('\n', output)));
        return testCase;
    }


    static string Seconds(double ms) => (ms / 1000).ToString("0.###", CultureInfo.InvariantCulture);
}
