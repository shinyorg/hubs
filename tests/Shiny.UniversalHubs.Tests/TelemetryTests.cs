using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs.Tests;

/// <summary>
/// What an app sees of its hubs through traces, metrics and logs: a client's call and the host's run of it in one trace,
/// slow calls, connections, and the app's own IMeterFactory - over real loopback sockets
/// </summary>
public class TelemetryTests : IAsyncLifetime
{
    static TelemetryTests() => Json.AddContext(TestJsonContext.Default);

    static readonly ActivitySource App = new("Shiny.UniversalHubs.Tests.App");

    readonly LogSink log = new();
    readonly List<ServiceProvider> containers = new();
    readonly ConcurrentQueue<Activity> spans = new();
    ActivityListener? listener;


    public ValueTask InitializeAsync()
    {
        this.listener = new ActivityListener
        {
            ShouldListenTo = x => x.Name == HubDiagnostics.Name || x.Name == App.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = this.spans.Enqueue
        };
        ActivitySource.AddActivityListener(this.listener);
        return ValueTask.CompletedTask;
    }


    public async ValueTask DisposeAsync()
    {
        this.listener?.Dispose();
        foreach (var container in Enumerable.Reverse(this.containers))
            await container.DisposeAsync();
    }


    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheHostsSpanCarriesOnTheClientsTrace(bool serverSentEvents)
    {
        var (url, state) = await this.Host();
        var client = await this.Connect(url, serverSentEvents);
        state.Release(1);

        ActivityTraceId trace;
        using (var app = App.StartActivity("tap"))
        {
            trace = app!.TraceId;
            await client.Hub.Hold(1);
            await client.Hub.HoldStream(1).ToListAsync(TestContext.Current.CancellationToken);
        }

        Activity? Span(string name) => this.spans.FirstOrDefault(x => x.TraceId == trace && x.DisplayName == name);
        await WaitFor(() => Span("LimitedHub/Hold") != null && Span("LimitedHub/HoldStream") != null);

        // app -> the client's call -> the host's run of it, one trace across the two
        var call = Span("limited/Hold")!;
        Assert.Equal(ActivityKind.Client, call.Kind);
        Assert.Equal(serverSentEvents ? "HTTP (SSE)" : "HTTP", call.GetTagItem("transport"));
        var run = Span("LimitedHub/Hold")!;
        Assert.Equal(ActivityKind.Server, run.Kind);
        Assert.Equal(call.SpanId, run.ParentSpanId);
        Assert.Equal(Span("limited/HoldStream")!.SpanId, Span("LimitedHub/HoldStream")!.ParentSpanId);
    }


    [Fact]
    public async Task ACallOutsideAnyTraceStartsItsOwn()
    {
        var (url, state) = await this.Host();
        var client = await this.Connect(url);
        state.Release(1);
        Activity.Current = null;

        await client.Hub.Hold(1);

        // the client's span is the root, and the host's hangs under it
        bool Rooted(Activity run) => this.spans.Any(x => x.DisplayName == "limited/Hold" && x.ParentSpanId == default && x.SpanId == run.ParentSpanId);
        await WaitFor(() => this.spans.Any(x => x.DisplayName == "LimitedHub/Hold" && Rooted(x)));
    }


    [Fact]
    public async Task ConnectingAndLeavingAreSpans()
    {
        var (url, _) = await this.Host();
        var client = await this.Connect(url);
        await client.Disconnect();

        await WaitFor(() => this.spans.Any(x => x.DisplayName == "connect LimitedHub" && x.GetTagItem("outcome") as string == "accepted"));
        Assert.Contains(this.spans, x => x.DisplayName == "connect limited" && x.Kind == ActivityKind.Client && x.GetTagItem("outcome") as string == "connected");
    }


    [Fact]
    public async Task SlowCallsAreLoggedAndCounted()
    {
        var slow = new ConcurrentQueue<string?>();
        using var meters = Listen((name, value, tags) =>
        {
            if (name == "shiny.hubs.call.slow")
                slow.Enqueue(tags["method"] as string);
        });
        var (url, state) = await this.Host(hub: h => h.SlowCalls(TimeSpan.FromMilliseconds(50)));
        var client = await this.Connect(url);

        var running = client.Hub.Hold(1);
        await WaitFor(() => state.Started.Contains(1));
        await Task.Delay(150, TestContext.Current.CancellationToken);
        state.Release(1);
        await running;
        state.Release(2);
        await client.Hub.Hold(2);

        await WaitFor(() => slow.Contains("Hold"));
        Assert.Single(this.log.Entries, x => x.Message.StartsWith("LimitedHub.Hold took", StringComparison.Ordinal));
    }


    [Fact]
    public async Task AHubCanTurnOffTheServersSlowCalls()
    {
        var (url, state) = await this.Host(hub: h => h.SlowCalls(TimeSpan.Zero), server: o => o.SlowCallThreshold = TimeSpan.FromMilliseconds(1));
        var client = await this.Connect(url);

        var running = client.Hub.Hold(1);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        state.Release(1);
        await running;

        Assert.DoesNotContain(this.log.Entries, x => x.Message.Contains(" took ", StringComparison.Ordinal));
    }


    [Fact]
    public void SlowCallsMustNotBeNegative()
        => Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceCollection().AddUniversalServer(s => s
            .AddHub<LimitedHub>("limited", h => h.SlowCalls(TimeSpan.FromSeconds(-1)))));


    [Fact]
    public async Task TheAppsMeterFactoryGetsTheInstruments()
    {
        var factory = new TestMeterFactory();
        var scopes = new ConcurrentQueue<object?>();
        using var meters = new MeterListener();
        meters.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == HubDiagnostics.Name && instrument.Name == "shiny.hubs.call.duration")
                l.EnableMeasurementEvents(instrument);
        };
        meters.SetMeasurementEventCallback<double>((instrument, _, tags, _) =>
        {
            if (tags.ToArray().Any(x => x.Key == "method" && x.Value as string == "Hold"))
                scopes.Enqueue(instrument.Meter.Scope);
        });
        meters.Start();

        var (url, state) = await this.Host(services: x => x.AddSingleton<IMeterFactory>(factory));
        var client = await this.Connect(url);
        state.Release(1);
        await client.Hub.Hold(1);

        // the host's container has the factory, the client's doesn't: one call, measured on both meters
        await WaitFor(() => scopes.Contains(factory));
        Assert.Contains(factory.Created, x => x.Name == HubDiagnostics.Name);
    }


    [Fact]
    public async Task ConnectionsAreMeasuredByHowTheyEnded()
    {
        var ended = new ConcurrentQueue<(string Name, string? Reason)>();
        using var meters = Listen((name, value, tags) =>
        {
            if (name is "shiny.hubs.connection.duration" or "shiny.hubs.client.disconnect" && tags["hub"] is "LimitedHub" or "limited")
                ended.Enqueue((name, tags["reason"] as string));
        });
        var (url, _) = await this.Host();
        var client = await this.Connect(url);
        await client.Disconnect();

        await WaitFor(() => ended.Contains(("shiny.hubs.connection.duration", nameof(HubDisconnectReason.ClientDisconnect))));
        Assert.Contains(("shiny.hubs.client.disconnect", nameof(HubDisconnectReason.ClientDisconnect)), ended);
    }


    // ---- the wire ----

    [Fact]
    public void ATracedPeerMessageIsTheCallWithItsTrace()
    {
        var trace = Enumerable.Range(1, HubDiagnostics.TraceSize).Select(x => (byte)x).ToArray();
        var arguments = System.Text.Encoding.UTF8.GetBytes(new string('a', 4000));
        foreach (var kind in new[] { PeerMessageKind.Invoke, PeerMessageKind.Send, PeerMessageKind.Stream })
        {
            // compressed or not, by name or by number
            var send = PeerProtocol.Pack(new PeerSend(kind, 5, "Hold", arguments) { Trace = trace }, 1024);
            Assert.True(send.Packed);
            var bytes = PeerProtocol.Encode(send);
            Assert.Equal((byte)PeerMessageKind.Traced | 0x80, bytes[1]);

            var message = PeerProtocol.Decode(bytes, null, 10_000);
            Assert.Equal(kind, message.Kind);
            Assert.Equal("Hold", message.Name);
            Assert.Equal(trace, message.Trace.ToArray());
            Assert.Equal(arguments, message.Payload.ToArray());

            var numbered = PeerProtocol.Decode(PeerProtocol.Encode(new PeerSend(kind, 5, "Hold", new byte[] { 1 }) { Number = 1, Trace = trace }), ["Hold"]);
            Assert.Equal("Hold", numbered.Name);
            Assert.Equal(trace, numbered.Trace.ToArray());
        }

        // nothing else carries one, and an untraced call is as it always was
        var cancel = PeerProtocol.Encode(new PeerSend(PeerMessageKind.Invoke, 5, null, default) { Trace = trace });
        cancel[4] = (byte)PeerMessageKind.Cancel; // version, kind, id, no name, then the call's own kind
        Assert.Throws<HubProtocolException>(() => PeerProtocol.Decode(cancel));
        Assert.True(PeerProtocol.Decode(PeerProtocol.Encode(new PeerSend(PeerMessageKind.Invoke, 5, "Hold", arguments))).Trace.IsEmpty);
    }


    // ---- the host and its clients ----

    async Task<(Uri Url, LimitedState State)> Host(
        Action<UniversalHubBuilder>? hub = null,
        Action<UniversalServerOptions>? server = null,
        Action<IServiceCollection>? services = null
    )
    {
        var state = new LimitedState();
        var collection = new ServiceCollection()
            .AddLogging(x => x.AddProvider(this.log))
            .AddSingleton(state);
        services?.Invoke(collection);
        var container = collection
            .AddUniversalServer(s => s
                .Configure(o => server?.Invoke(o))
                .HttpServer(x =>
                {
                    x.Options.Address = IPAddress.Loopback;
                    x.Options.Port = 0;
                })
                .Http(o => o.Advertise = false)
                .AddHub<LimitedHub>("limited", h =>
                {
                    h.UseHttp(serverSentEvents: true);
                    hub?.Invoke(h);
                }))
            .BuildServiceProvider();
        this.containers.Add(container);
        await container.GetRequiredService<IUniversalHubHost>().Start(TestContext.Current.CancellationToken);
        return (new Uri(container.GetRequiredService<HttpHostTransport>().ListenUrls[0]), state);
    }


    async Task<IUniversalHubClient<ILimitedHub>> Connect(Uri url, bool serverSentEvents = false)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddUniversalHubClient<ILimitedHub>("limited", o =>
            {
                if (serverSentEvents)
                    o.UseHttpSse();
                else
                    o.UseHttp();
            })
            .BuildServiceProvider();
        this.containers.Add(services);
        var client = services.GetRequiredService<IUniversalHubClient<ILimitedHub>>();
        await client.Connect(HttpHubHost.FromUrl(url), new HubConnectOptions("Tester"), TestContext.Current.CancellationToken);
        return client;
    }


    static MeterListener Listen(Action<string, double, Dictionary<string, object?>> measured)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == HubDiagnostics.Name)
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => measured(instrument.Name, value, tags.ToArray().ToDictionary(x => x.Key, x => x.Value)));
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => measured(instrument.Name, value, tags.ToArray().ToDictionary(x => x.Key, x => x.Value)));
        listener.Start();
        return listener;
    }


    static async Task WaitFor(Func<bool> condition)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "Timed out waiting");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }


    sealed class TestMeterFactory : IMeterFactory
    {
        public ConcurrentQueue<Meter> Created { get; } = new();

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options.Name, options.Version, options.Tags, this);
            this.Created.Enqueue(meter);
            return meter;
        }

        public void Dispose()
        {
            foreach (var meter in this.Created)
                meter.Dispose();
        }
    }
}
