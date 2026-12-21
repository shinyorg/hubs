using System.Collections.Concurrent;
using System.Diagnostics.Tracing;

namespace Shiny.UniversalHubs.Benchmarks;

/// <summary>
/// What is allocated, by type - the runtime reports one allocation in about every 100 KB
/// </summary>
sealed class AllocationSampler : EventListener
{
    readonly ConcurrentDictionary<string, int> samples = new();


    protected override void OnEventSourceCreated(EventSource source)
    {
        // GC keyword, verbose: AllocationTick
        if (source.Name == "Microsoft-Windows-DotNETRuntime")
            this.EnableEvents(source, EventLevel.Verbose, (EventKeywords)0x1);
    }


    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        if (e.EventName?.StartsWith("GCAllocationTick", StringComparison.Ordinal) == true && e.Payload is { Count: > 5 } values)
            this.samples.AddOrUpdate(values[5]?.ToString() ?? "?", 1, (_, x) => x + 1);
    }


    public void Print()
    {
        var total = Math.Max(1, this.samples.Values.Sum());
        foreach (var (type, count) in this.samples.OrderByDescending(x => x.Value).Take(40))
            Console.WriteLine($"  {count * 100.0 / total,5:F1}%  {type}");
    }
}
