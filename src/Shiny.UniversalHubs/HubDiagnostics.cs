using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;

namespace Shiny.UniversalHubs;

/// <summary>
/// The names metrics and traces are published under - listen with OpenTelemetry's <c>AddMeter(HubDiagnostics.Name)</c> and
/// <c>AddSource(HubDiagnostics.Name)</c>, or <c>dotnet-counters</c>. Tags name the hub, method and transport, never a
/// connection or user. With an <see cref="IMeterFactory"/> in the app's services (<c>AddMetrics()</c>, which a .NET host
/// adds), each container gets its own Meter, under the same name; without one, every host and client shares one.
/// </summary>
public static class HubDiagnostics
{
    /// <summary>
    /// The name of the Meter and the ActivitySource
    /// </summary>
    public const string Name = "Shiny.UniversalHubs";

    internal static readonly ActivitySource Source = new(Name);


    // ---- the trace a call carries from its client to its host ----

    /// <summary>
    /// A trace on the wire: the trace id (16), the span id (8) and the flags (1)
    /// </summary>
    internal const int TraceSize = 25;

    static readonly AsyncLocal<byte[]?> incoming = new();

    /// <summary>
    /// The client's trace for the call a transport is about to run - set in the method that runs it, so only that call
    /// sees it
    /// </summary>
    internal static ReadOnlyMemory<byte> Incoming
    {
        get => incoming.Value;
        set
        {
            if (!value.IsEmpty || incoming.Value != null)
                incoming.Value = value.IsEmpty ? null : value.ToArray();
        }
    }


    /// <summary>
    /// What to send with a call: the caller's span - null when there is none, or it isn't a W3C one
    /// </summary>
    internal static byte[]? Outgoing()
    {
        if (Activity.Current is not { IdFormat: ActivityIdFormat.W3C } current)
            return null;

        var bytes = new byte[TraceSize];
        // each takes exactly its own size
        current.TraceId.CopyTo(bytes.AsSpan(0, 16));
        current.SpanId.CopyTo(bytes.AsSpan(16, 8));
        bytes[24] = (byte)(current.ActivityTraceFlags & ActivityTraceFlags.Recorded);
        return bytes;
    }


    /// <summary>
    /// The parent a call's span takes from what the client sent - null for nothing, or nothing usable
    /// </summary>
    internal static ActivityContext? ReadTrace(ReadOnlySpan<byte> trace)
    {
        if (trace.Length != TraceSize || trace[..16].IndexOfAnyExcept((byte)0) < 0 || trace[16..24].IndexOfAnyExcept((byte)0) < 0)
            return null;

        return new ActivityContext(
            ActivityTraceId.CreateFromBytes(trace[..16]),
            ActivitySpanId.CreateFromBytes(trace[16..24]),
            (ActivityTraceFlags)(trace[24] & (byte)ActivityTraceFlags.Recorded),
            isRemote: true
        );
    }


    internal static string TransportOf(IHubPeerChannel? channel) => channel?.Transport?.DisplayName ?? "Unknown";


    internal static string ErrorType(Exception error) => error is OperationCanceledException ? "cancelled" : error.GetType().Name;


    /// <summary>
    /// A span's end: an error by type only - messages can hold anything, and traces leave the device
    /// </summary>
    internal static void Finish(Activity? activity, Exception? error)
    {
        if (activity == null)
            return;

        if (error is not (null or OperationCanceledException))
        {
            activity.SetStatus(ActivityStatusCode.Error, error.GetType().Name);
            activity.SetTag("error.type", error.GetType().Name);
        }
        activity.Dispose();
    }
}


/// <summary>
/// Every instrument, on one Meter: the app's (from its <see cref="IMeterFactory"/>), or <see cref="Shared"/>
/// </summary>
internal sealed class HubMetrics
{
    /// <summary>
    /// For hosts, clients and links built without services, or whose services have no <see cref="IMeterFactory"/>
    /// </summary>
    public static HubMetrics Shared { get; } = new(new Meter(HubDiagnostics.Name));

    /// <summary>
    /// The container's instruments - <see cref="Shared"/> when it has none
    /// </summary>
    public static HubMetrics From(IServiceProvider? services) => services?.GetService<HubMetrics>() ?? Shared;

    /// <summary>
    /// Registered once per container (AddHubCore)
    /// </summary>
    public static HubMetrics Create(IServiceProvider services)
        => services.GetService<IMeterFactory>() is { } factory ? new HubMetrics(factory.Create(HubDiagnostics.Name)) : Shared;


    // ---- the host ----
    readonly Histogram<double> callDuration;
    readonly Counter<long> callsRefused;
    readonly Counter<long> slowCalls;
    readonly Counter<long> pushes;
    readonly Counter<long> replacements;
    readonly Counter<long> bytes;
    readonly Histogram<double> handshakeDuration;
    readonly Histogram<double> acceptDuration;
    readonly Histogram<double> connectionDuration;
    readonly Counter<long> resumes;
    readonly Histogram<double> clientCallDuration;
    readonly Histogram<double> tickDuration;

    // ---- the client ----
    readonly Histogram<double> roundTrip;
    readonly Histogram<double> outgoingCallDuration;
    readonly Histogram<double> connectDuration;
    readonly Counter<long> disconnects;
    readonly Counter<long> reconnects;
    readonly Counter<long> pushesReceived;

    // weak, so a host or connection the app let go of isn't kept alive by being measured
    readonly ConditionalWeakTable<HubRuntime, object> runtimes = new();
    readonly ConditionalWeakTable<WebSocketPeerConnection, object> links = new();
    int openLanes;


    public HubMetrics(Meter meter)
    {
        this.callDuration = meter.CreateHistogram<double>("shiny.hubs.call.duration", "s", "How long hub calls and streams ran on the host");
        this.callsRefused = meter.CreateCounter<long>("shiny.hubs.call.refused", "{call}", "Calls refused because the client had too many running");
        this.slowCalls = meter.CreateCounter<long>("shiny.hubs.call.slow", "{call}", "Calls that ran longer than the hub's SlowCalls threshold");
        this.pushes = meter.CreateCounter<long>("shiny.hubs.push.sent", "{push}", "Pushes, one for each client they went to");
        this.replacements = meter.CreateCounter<long>("shiny.hubs.message.replaced", "{message}", "Unsent state messages a newer one took the place of");
        this.bytes = meter.CreateCounter<long>("shiny.hubs.io", "By", "Hub messages in and out of this device's hosts");
        this.handshakeDuration = meter.CreateHistogram<double>("shiny.hubs.handshake.duration", "s", "How long the host took to admit or refuse a client: sign-in, ValidateClient and OnConnectedAsync");
        this.acceptDuration = meter.CreateHistogram<double>("shiny.hubs.accept.duration", "s", "How long the app's acceptor took to accept or refuse a peer");
        this.connectionDuration = meter.CreateHistogram<double>("shiny.hubs.connection.duration", "s", "How long clients stayed connected to a hub, by why they left");
        this.resumes = meter.CreateCounter<long>("shiny.hubs.connection.resume", "{connection}", "Dropped clients held for resume, and how it ended");
        this.clientCallDuration = meter.CreateHistogram<double>("shiny.hubs.client_call.duration", "s", "How long clients took to answer the host's client calls");
        this.tickDuration = meter.CreateHistogram<double>("shiny.hubs.game.tick.duration", "s", "How long a game's tick took");

        this.roundTrip = meter.CreateHistogram<double>("shiny.hubs.client.round_trip", "s", "A client's pings to its host");
        this.outgoingCallDuration = meter.CreateHistogram<double>("shiny.hubs.client.call.duration", "s", "How long a client waited for its calls and streams, the link included");
        this.connectDuration = meter.CreateHistogram<double>("shiny.hubs.client.connect.duration", "s", "How long a client took to connect over a transport, or to fail");
        this.disconnects = meter.CreateCounter<long>("shiny.hubs.client.disconnect", "{connection}", "Client connections that ended, by why");
        this.reconnects = meter.CreateCounter<long>("shiny.hubs.client.reconnect", "{connection}", "Client links that dropped and were or weren't got back");
        this.pushesReceived = meter.CreateCounter<long>("shiny.hubs.client.push.received", "{push}", "Pushes a client received");

        meter.CreateObservableUpDownCounter("shiny.hubs.lanes", () => Volatile.Read(ref this.openLanes), "{lane}", "Files, media and client streams open, on hosts and clients");
        meter.CreateObservableUpDownCounter("shiny.hubs.connections", this.ObserveConnections, "{connection}", "Clients connected to this device's hubs, held ones included");
        meter.CreateObservableUpDownCounter("shiny.hubs.queued", this.ObserveQueued, "By", "Bytes waiting to be sent, on every link");
    }


    public void LaneOpened() => Interlocked.Increment(ref this.openLanes);
    public void LaneClosed() => Interlocked.Decrement(ref this.openLanes);


    public void Track(HubRuntime runtime) => this.runtimes.AddOrUpdate(runtime, runtime.Name);
    public void Track(WebSocketPeerConnection link) => this.links.AddOrUpdate(link, link.RemoteName);


    IEnumerable<Measurement<int>> ObserveConnections() => this.runtimes
        .SelectMany(x => x.Key.ReadyPeers.Select(peer => (Hub: x.Key.Name, Transport: HubDiagnostics.TransportOf(peer.Channel))))
        .GroupBy(x => x)
        .Select(x => new Measurement<int>(x.Count(), new("hub", x.Key.Hub), new("transport", x.Key.Transport)))
        .ToList();


    long ObserveQueued() => this.links.Sum(x => Math.Max(0, x.Key.QueuedBytes));


    // ---- calls on the host ----

    /// <param name="timed">Measure even when nobody listens - the hub warns about slow calls</param>
    public HubCallMeasure StartCall(string hub, string method, IHubPeerChannel? channel, bool stream, bool timed = false)
    {
        // under the client's span when it sent one
        var activity = HubDiagnostics.Source.HasListeners()
            ? HubDiagnostics.Source.StartActivity($"{hub}/{method}", ActivityKind.Server, HubDiagnostics.ReadTrace(HubDiagnostics.Incoming.Span) ?? default)
            : null;
        if (activity == null && !this.callDuration.Enabled && !timed)
            return default;

        var transport = HubDiagnostics.TransportOf(channel);
        activity?.SetTag("hub", hub).SetTag("method", method).SetTag("transport", transport).SetTag("stream", stream);
        return new HubCallMeasure(this, hub, method, transport, stream, Stopwatch.GetTimestamp(), activity);
    }


    public TimeSpan EndCall(in HubCallMeasure call, Exception? error)
    {
        var elapsed = Stopwatch.GetElapsedTime(call.Started);
        if (this.callDuration.Enabled)
        {
            var tags = new TagList
            {
                { "hub", call.Hub },
                { "method", call.Method },
                { "transport", call.Transport },
                { "stream", call.Stream }
            };
            if (error != null)
                tags.Add("error.type", HubDiagnostics.ErrorType(error));

            this.callDuration.Record(elapsed.TotalSeconds, tags);
        }
        HubDiagnostics.Finish(call.Activity, error);
        return elapsed;
    }


    public void Slow(string hub, string method, string transport)
        => this.slowCalls.Add(1, new("hub", hub), new("method", method), new("transport", transport));


    public void Refused(string hub, string method, IHubPeerChannel? channel)
        => this.callsRefused.Add(1, new("hub", hub), new("method", method), new("transport", HubDiagnostics.TransportOf(channel)));


    public void Pushed(string hub, string? name, IHubPeerChannel? channel)
    {
        if (this.pushes.Enabled)
            this.pushes.Add(1, new("hub", hub), new("method", name), new("transport", HubDiagnostics.TransportOf(channel)));
    }


    public bool MeasuresBytes => this.bytes.Enabled;


    public void Moved(int size, bool received, string? hub, IHubTransport transport)
    {
        if (this.bytes.Enabled)
            this.bytes.Add(size, new("direction", received ? "in" : "out"), new("hub", hub ?? "none"), new("transport", transport.DisplayName));
    }


    public void Ticked(string hub, TimeSpan elapsed)
    {
        if (this.tickDuration.Enabled)
            this.tickDuration.Record(elapsed.TotalSeconds, new KeyValuePair<string, object?>("hub", hub));
    }


    public void Replaced() => this.replacements.Add(1);


    // ---- connections on the host ----

    /// <summary>
    /// A client's handshake, from the hub's first look at it to its answer
    /// </summary>
    public HubActionMeasure StartHandshake(string hub, IHubPeerChannel? channel)
        => this.Start($"connect {hub}", ActivityKind.Server, this.handshakeDuration.Enabled, hub, HubDiagnostics.TransportOf(channel));


    public void EndHandshake(in HubActionMeasure measure, string? rejection)
        => this.End(measure, this.handshakeDuration, rejection == null ? "accepted" : "refused", null);


    /// <summary>
    /// The app's acceptor deciding on a peer - <paramref name="hub"/> is null when the transport doesn't know it yet
    /// </summary>
    public HubActionMeasure StartAccept(string? hub, string transport)
        => this.Start("accept", ActivityKind.Internal, this.acceptDuration.Enabled, hub ?? "any", transport);


    public void EndAccept(in HubActionMeasure measure, bool accepted, Exception? error)
        => this.End(measure, this.acceptDuration, accepted ? "accepted" : "refused", error);


    public void ConnectionEnded(string hub, IHubPeerChannel? channel, DateTimeOffset connectedAt, HubDisconnect disconnect)
    {
        if (this.connectionDuration.Enabled)
            this.connectionDuration.Record(
                (DateTimeOffset.UtcNow - connectedAt).TotalSeconds,
                new("hub", hub),
                new("transport", HubDiagnostics.TransportOf(channel)),
                new("reason", disconnect.Reason.ToString())
            );
    }


    /// <param name="outcome">held, resumed, expired or failed</param>
    public void Resume(string hub, IHubPeerChannel? channel, string outcome)
        => this.resumes.Add(1, new("hub", hub), new("transport", HubDiagnostics.TransportOf(channel)), new("outcome", outcome));


    /// <summary>
    /// The host calling a client's handler (a contract delegate property)
    /// </summary>
    public HubActionMeasure StartClientCall(string hub, string name, IHubPeerChannel? channel)
        => this.Start($"{hub}/{name}", ActivityKind.Client, this.clientCallDuration.Enabled, hub, HubDiagnostics.TransportOf(channel), name);


    public void EndClientCall(in HubActionMeasure measure, Exception? error)
        => this.End(measure, this.clientCallDuration, null, error);


    // ---- the client ----

    public void RoundTripped(TimeSpan elapsed) => this.roundTrip.Record(elapsed.TotalSeconds);


    /// <summary>
    /// A client's call, stream or one-way call - its span is what the host's span hangs under. A one-way call is a span only.
    /// </summary>
    public HubActionMeasure StartOutgoingCall(string hub, string method, string transport, string kind)
    {
        var measure = this.Start($"{hub}/{method}", ActivityKind.Client, kind != "send" && this.outgoingCallDuration.Enabled, hub, transport, method);
        measure.Activity?.SetTag("stream", kind == "stream").SetTag("one_way", kind == "send");
        return measure;
    }


    public void EndOutgoingCall(in HubActionMeasure measure, bool stream, Exception? error)
        => this.End(measure, this.outgoingCallDuration, null, error, stream);


    public HubActionMeasure StartConnect(string hub, string transport)
        => this.Start($"connect {hub}", ActivityKind.Client, this.connectDuration.Enabled, hub, transport);


    public void EndConnect(in HubActionMeasure measure, Exception? error)
        => this.End(measure, this.connectDuration, error == null ? "connected" : UniversalHubClientErrors.IsRefusal(error) ? "refused" : "failed", error);


    public void Disconnected(string hub, string transport, HubDisconnect disconnect)
        => this.disconnects.Add(1, new("hub", hub), new("transport", transport), new("reason", disconnect.Reason.ToString()));


    /// <param name="outcome">dropped, resumed or lost</param>
    public void Reconnect(string hub, string transport, string outcome)
        => this.reconnects.Add(1, new("hub", hub), new("transport", transport), new("outcome", outcome));


    public void PushReceived(string hub, string name)
    {
        if (this.pushesReceived.Enabled)
            this.pushesReceived.Add(1, new("hub", hub), new("method", name));
    }


    // ---- shared ----

    HubActionMeasure Start(string name, ActivityKind kind, bool timed, string hub, string transport, string? method = null)
    {
        var activity = HubDiagnostics.Source.HasListeners() ? HubDiagnostics.Source.StartActivity(name, kind) : null;
        if (activity == null && !timed)
            return default;

        activity?.SetTag("hub", hub).SetTag("transport", transport);
        if (method != null)
            activity?.SetTag("method", method);
        return new HubActionMeasure(hub, transport, method, Stopwatch.GetTimestamp(), activity);
    }


    void End(in HubActionMeasure measure, Histogram<double> histogram, string? outcome, Exception? error, bool? stream = null)
    {
        if (measure.Hub == null)
            return;

        if (histogram.Enabled)
        {
            var tags = new TagList { { "hub", measure.Hub }, { "transport", measure.Transport } };
            if (measure.Method != null)
                tags.Add("method", measure.Method);
            if (stream != null)
                tags.Add("stream", stream.Value);
            if (outcome != null)
                tags.Add("outcome", outcome);
            if (error != null)
                tags.Add("error.type", HubDiagnostics.ErrorType(error));

            histogram.Record(Stopwatch.GetElapsedTime(measure.Started).TotalSeconds, tags);
        }
        if (outcome != null)
            measure.Activity?.SetTag("outcome", outcome);
        HubDiagnostics.Finish(measure.Activity, error);
    }
}


/// <summary>
/// One call being measured on the host - the default when nobody listens and the hub doesn't time its calls
/// </summary>
internal readonly record struct HubCallMeasure(HubMetrics? Metrics, string Hub, string Method, string Transport, bool Stream, long Started, Activity? Activity)
{
    /// <summary>
    /// How long it ran - null when it wasn't measured
    /// </summary>
    public TimeSpan? End(Exception? error) => this.Metrics?.EndCall(this, error);
}


/// <summary>
/// Anything else being measured - the default when nobody listens
/// </summary>
internal readonly record struct HubActionMeasure(string? Hub, string Transport, string? Method, long Started, Activity? Activity);
