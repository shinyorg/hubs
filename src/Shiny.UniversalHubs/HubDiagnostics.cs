using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;

namespace Shiny.UniversalHubs;

/// <summary>
/// The names metrics and traces are published under - listen with OpenTelemetry's <c>AddMeter(HubDiagnostics.Name)</c> and
/// <c>AddSource(HubDiagnostics.Name)</c>, or <c>dotnet-counters</c>. Tags name the hub, method and transport, never a
/// connection or user.
/// </summary>
public static class HubDiagnostics
{
    /// <summary>
    /// The name of the Meter and the ActivitySource
    /// </summary>
    public const string Name = "Shiny.UniversalHubs";

    internal static readonly ActivitySource Source = new(Name);
    static readonly Meter Meter = new(Name);

    static readonly Histogram<double> CallDuration = Meter.CreateHistogram<double>("shiny.hubs.call.duration", "s", "How long hub calls and streams ran on the host");
    static readonly Counter<long> CallsRefused = Meter.CreateCounter<long>("shiny.hubs.call.refused", "{call}", "Calls refused because the client had too many running");
    static readonly Counter<long> Pushes = Meter.CreateCounter<long>("shiny.hubs.push.sent", "{push}", "Pushes, one for each client they went to");
    static readonly Counter<long> Replacements = Meter.CreateCounter<long>("shiny.hubs.message.replaced", "{message}", "Unsent state messages a newer one took the place of");
    static readonly Counter<long> Bytes = Meter.CreateCounter<long>("shiny.hubs.io", "By", "Hub messages in and out of this device's hosts");
    static readonly Histogram<double> RoundTrip = Meter.CreateHistogram<double>("shiny.hubs.client.round_trip", "s", "A client's pings to its host");

    // weak, so a host or connection the app let go of isn't kept alive by being measured
    static readonly ConditionalWeakTable<HubRuntime, object> Runtimes = new();
    static readonly ConditionalWeakTable<WebSocketPeerConnection, object> Links = new();


    static HubDiagnostics()
    {
        Meter.CreateObservableUpDownCounter("shiny.hubs.lanes", () => Volatile.Read(ref openLanes), "{lane}", "Files, media and client streams open, on hosts and clients");
        Meter.CreateObservableUpDownCounter("shiny.hubs.connections", ObserveConnections, "{connection}", "Clients connected to this device's hubs, held ones included");
        Meter.CreateObservableUpDownCounter("shiny.hubs.queued", ObserveQueued, "By", "Bytes waiting to be sent, on every link");
    }


    static int openLanes;
    internal static void LaneOpened() => Interlocked.Increment(ref openLanes);
    internal static void LaneClosed() => Interlocked.Decrement(ref openLanes);


    internal static void Track(HubRuntime runtime) => Runtimes.AddOrUpdate(runtime, runtime.Name);
    internal static void Track(WebSocketPeerConnection link) => Links.AddOrUpdate(link, link.RemoteName);


    static IEnumerable<Measurement<int>> ObserveConnections() => Runtimes
        .SelectMany(x => x.Key.ReadyPeers.Select(peer => (Hub: x.Key.Name, Transport: TransportOf(peer.Channel))))
        .GroupBy(x => x)
        .Select(x => new Measurement<int>(x.Count(), new("hub", x.Key.Hub), new("transport", x.Key.Transport)))
        .ToList();


    static long ObserveQueued() => Links.Sum(x => Math.Max(0, x.Key.QueuedBytes));


    internal static string TransportOf(IHubPeerChannel? channel) => channel?.Transport?.DisplayName ?? "Unknown";


    internal static HubCallMeasure StartCall(string hub, string method, IHubPeerChannel? channel, bool stream)
    {
        var activity = Source.HasListeners() ? Source.StartActivity($"{hub}/{method}", ActivityKind.Server) : null;
        if (activity == null && !CallDuration.Enabled)
            return default;

        var transport = TransportOf(channel);
        activity?.SetTag("hub", hub).SetTag("method", method).SetTag("transport", transport);
        return new HubCallMeasure(hub, method, transport, stream, Stopwatch.GetTimestamp(), activity);
    }


    internal static void EndCall(in HubCallMeasure call, Exception? error)
    {
        var tags = new TagList
        {
            { "hub", call.Hub },
            { "method", call.Method },
            { "transport", call.Transport },
            { "stream", call.Stream }
        };
        if (error != null)
            tags.Add("error.type", error is OperationCanceledException ? "cancelled" : error.GetType().Name);

        CallDuration.Record(Stopwatch.GetElapsedTime(call.Started).TotalSeconds, tags);
        if (call.Activity is { } activity)
        {
            // the type only: messages can hold anything, and traces leave the device
            if (error is not (null or OperationCanceledException))
                activity.SetStatus(ActivityStatusCode.Error, error.GetType().Name);
            activity.Dispose();
        }
    }


    internal static void Refused(string hub, string method, IHubPeerChannel? channel)
        => CallsRefused.Add(1, new("hub", hub), new("method", method), new("transport", TransportOf(channel)));


    internal static void Pushed(string hub, string? name, IHubPeerChannel? channel)
    {
        if (Pushes.Enabled)
            Pushes.Add(1, new("hub", hub), new("method", name), new("transport", TransportOf(channel)));
    }


    internal static bool MeasuresBytes => Bytes.Enabled;


    internal static void Moved(int bytes, bool received, string? hub, IHubTransport transport)
    {
        if (Bytes.Enabled)
            Bytes.Add(bytes, new("direction", received ? "in" : "out"), new("hub", hub ?? "none"), new("transport", transport.DisplayName));
    }


    static readonly Histogram<double> TickDuration = Meter.CreateHistogram<double>("shiny.hubs.game.tick.duration", "s", "How long a game's tick took");

    internal static void Ticked(string hub, TimeSpan elapsed)
    {
        if (TickDuration.Enabled)
            TickDuration.Record(elapsed.TotalSeconds, new KeyValuePair<string, object?>("hub", hub));
    }


    internal static void Replaced() => Replacements.Add(1);
    internal static void RoundTripped(TimeSpan elapsed) => RoundTrip.Record(elapsed.TotalSeconds);
}


/// <summary>
/// One call being measured - the default when nobody listens
/// </summary>
internal readonly record struct HubCallMeasure(string Hub, string Method, string Transport, bool Stream, long Started, Activity? Activity)
{
    public void End(Exception? error)
    {
        if (this.Hub != null)
            HubDiagnostics.EndCall(this, error);
    }
}
