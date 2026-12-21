using System.Diagnostics;
using System.Diagnostics.Metrics;
using Shiny.UniversalHubs;
using Sample.Hub;

namespace Sample.Services;

/// <summary>
/// One line of the host's log
/// </summary>
public sealed record ClubCall(string Text, bool IsRefused)
{
    public string Icon => this.IsRefused ? "⛔️" : "✅";
}


/// <summary>
/// This device's own club: its counter, and what the filter and the library's metrics say about its calls
/// </summary>
[Singleton]
public sealed class ClubHost : IDisposable
{
    const int LogSize = 30;

    readonly IUniversalHubHost host;
    readonly TransportDriver transports;
    readonly PlayerSettings settings;
    readonly UniversalServerOptions options;
    readonly MeterListener metrics = new();
    readonly object gate = new();
    readonly LinkedList<ClubCall> log = new();
    int count;
    long bytesIn;
    long bytesOut;
    long tooMany;


    public ClubHost(IUniversalHubHost host, TransportDriver transports, PlayerSettings settings, UniversalServerOptions options)
    {
        this.host = host;
        this.transports = transports;
        this.settings = settings;
        this.options = options;

        // the same numbers OpenTelemetry would collect
        this.metrics.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == HubDiagnostics.Name && instrument.Name is "shiny.hubs.io" or "shiny.hubs.call.refused")
                listener.EnableMeasurementEvents(instrument);
        };
        this.metrics.SetMeasurementEventCallback<long>(this.OnMeasured);
        this.metrics.Start();
    }


    public event EventHandler? Changed;

    public bool IsOpen => this.host.GetRunningTransports<ClubHub>().Count > 0;
    public string OpenOver => TransportDriver.Describe(this.host.GetRunningTransports<ClubHub>());
    public long BytesIn => Interlocked.Read(ref this.bytesIn);
    public long BytesOut => Interlocked.Read(ref this.bytesOut);
    public long TooManyCalls => Interlocked.Read(ref this.tooMany);

    public IReadOnlyList<ClubCall> Log
    {
        get
        {
            lock (this.gate)
                return this.log.ToList();
        }
    }


    public async Task Open()
    {
        this.options.LocalName ??= this.settings.Name;
        await this.host.StartHub<ClubHub>(this.transports.HostTypes);
        this.Changed?.Invoke(this, EventArgs.Empty);
    }


    public async Task Close()
    {
        await this.host.StopHub<ClubHub>("The club closed");
        this.Changed?.Invoke(this, EventArgs.Empty);
    }


    // ---- the hub ----

    public int Add() => Interlocked.Increment(ref this.count);
    public void Clear() => Interlocked.Exchange(ref this.count, 0);

    public void Write(ClubCall call)
    {
        lock (this.gate)
        {
            this.log.AddFirst(call);
            if (this.log.Count > LogSize)
                this.log.RemoveLast();
        }
        this.Changed?.Invoke(this, EventArgs.Empty);
    }


    // runs inside the call or message that was measured, so it only counts
    void OnMeasured(Instrument instrument, long value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
    {
        string? hub = null;
        string? direction = null;
        foreach (var tag in tags)
        {
            if (tag.Key == "hub")
                hub = tag.Value as string;
            else if (tag.Key == "direction")
                direction = tag.Value as string;
        }

        // metrics name a hub by its class
        if (hub == nameof(ClubHub))
        {
            if (instrument.Name == "shiny.hubs.call.refused")
                Interlocked.Add(ref this.tooMany, value);
            else if (direction == "in")
                Interlocked.Add(ref this.bytesIn, value);
            else
                Interlocked.Add(ref this.bytesOut, value);
        }
    }


    public void Dispose() => this.metrics.Dispose();
}


/// <summary>
/// Runs around every call that reaches the club: who, what, how long, and whether the method refused it. A call the limit or
/// [HubRequires] turns away never gets this far - the visitor sees those, and the metrics count the ones over the limit.
/// </summary>
public class ClubLog(ClubHost club) : IHubFilter
{
    public async ValueTask Invoke(HubFilterContext context, HubFilterDelegate next)
    {
        var started = Stopwatch.GetTimestamp();
        string? refused = null;
        try
        {
            await next(context);
        }
        catch (Exception ex)
        {
            // seen and passed on: a filter that keeps an exception can't make the call succeed
            refused = ex is HubException ? ex.Message : ex.GetType().Name;
            throw;
        }
        finally
        {
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var who = context.User?.Identity?.Name ?? context.Client.Name;
            var over = TransportDriver.Describe(context.Transport);
            club.Write(new ClubCall($"{who} · {context.Method} · {refused ?? $"{elapsed:0} ms"} · {over}", refused != null));
        }
    }
}
