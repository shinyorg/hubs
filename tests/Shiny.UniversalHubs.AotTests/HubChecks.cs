using System.Security.Claims;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text.Json.Serialization;
using MessagePack;
using Microsoft.Extensions.DependencyInjection;

namespace Shiny.UniversalHubs.AotTests;

[MessagePackObject]
public record Note([property: Key(0)] string Text, [property: Key(1)] int Number);

[MessagePackSerializable<List<Note>>]
partial class NoteRoots;

[JsonSerializable(typeof(Note))]
[JsonSerializable(typeof(List<Note>))]
[JsonSerializable(typeof(string))]
partial class NoteJson : JsonSerializerContext;


[UniversalHubContract]
public interface INoteHub
{
    Task<List<Note>> Save(Note note);
    Task<string> Fail(bool forTheClient);
    Task Hold();
    Task<string> Clear();
    Task<string> Close();
    event Action<Note> Saved;
}


public sealed class NoteStore
{
    readonly List<Note> notes = new();
    public SemaphoreSlim Gate { get; } = new(0);

    public List<Note> Add(Note note)
    {
        lock (this.notes)
        {
            this.notes.Add(note);
            return this.notes.ToList();
        }
    }
}


public class NoteHub(NoteStore store) : UniversalHub<INoteHub>
{
    public async Task<List<Note>> Save(Note note)
    {
        await this.Clients.All.Saved(note);
        return store.Add(note);
    }

    public Task<string> Fail(bool forTheClient) => throw (forTheClient ? new HubException("Not yours") : new IOException("/private/path"));
    public Task Hold() => store.Gate.WaitAsync();

    [HubRequires("notes.clear")]
    public Task<string> Clear() => Task.FromResult("cleared");

    [HubRequires(Role = "admin")]
    public Task<string> Close() => Task.FromResult("closed");
}


sealed class CountCalls : IHubFilter
{
    public int Count;

    public async ValueTask Invoke(HubFilterContext context, HubFilterDelegate next)
    {
        await next(context);
        Interlocked.Increment(ref this.Count);
    }
}


sealed class AnnMayClear : IHubAuthorizer
{
    public ValueTask<bool> IsAllowed(HubFilterContext context, string permission, CancellationToken cancellationToken)
        => new(permission == "notes.clear" && context.Client.UserId == "ann");
}


sealed class LetEveryoneIn : IHubAcceptor
{
    public ValueTask<HubAcceptResult> AcceptAsync(HubAcceptContext context, CancellationToken cancellationToken) => new(HubAcceptResult.Accepted);
}


/// <summary>
/// What a hub does around its calls, on a real loopback socket: formats, limits, hidden errors, metrics
/// </summary>
static class HubChecks
{
    public static async Task<int> Run()
    {
        Json.AddContext(NoteJson.Default);
        var calls = 0;
        var slow = 0;
        var spans = new ConcurrentQueue<Activity>();
        using var app = new ActivitySource("Shiny.UniversalHubs.AotTests");
        using var tracer = new ActivityListener
        {
            ShouldListenTo = x => x.Name == HubDiagnostics.Name || x.Name == app.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = spans.Enqueue
        };
        ActivitySource.AddActivityListener(tracer);
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, x) =>
        {
            if (instrument.Meter.Name == HubDiagnostics.Name)
                x.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((instrument, _, _, _) =>
        {
            if (instrument.Name == "shiny.hubs.call.duration")
                Interlocked.Increment(ref calls);
        });
        listener.SetMeasurementEventCallback<long>((instrument, _, _, _) =>
        {
            if (instrument.Name == "shiny.hubs.call.slow")
                Interlocked.Increment(ref slow);
        });
        listener.Start();

        await using var host = new ServiceCollection()
            .AddLogging()
            .AddSingleton<NoteStore>()
            .AddUniversalServer(server => server
                .Accept(_ => new LetEveryoneIn())
                .Filter<CountCalls>()
                .Authorize(_ => new AnnMayClear())
                .Authenticate((token, _) => Task.FromResult<HubSignIn?>(token == "ann" ? new ClaimsPrincipal(new ClaimsIdentity([new("sub", token)], "Test")) : null))
                .Http(o => o.Advertise = false)
                .HttpServer(http =>
                {
                    http.Options.Address = IPAddress.Loopback;
                    http.Options.Port = 0;
                })
                .AddHub<NoteHub>("notes", h => h
                    .MaxConcurrentCalls(1, waiting: 1)
                    .SlowCalls(TimeSpan.FromMilliseconds(1))
                    .RequireUser()
                    .UseHttp()
                    .Serializer<HttpHostTransport>(new MessagePackHubSerializer())))
            .BuildServiceProvider();
        await host.GetRequiredService<IUniversalHubHost>().Start();
        var address = HttpHubHost.FromUrl(new Uri(host.GetRequiredService<HttpHostTransport>().ListenUrls[0]));

        await using var packed = Client(o => o.Serializer<HttpClientTransport>(new MessagePackHubSerializer()));
        await using var json = Client(_ => { });
        var (first, second) = (packed.GetRequiredService<IUniversalHubClient<INoteHub>>(), json.GetRequiredService<IUniversalHubClient<INoteHub>>());
        var heard = 0;
        var failed = 0;

        failed += await Check("Hub formats", async () =>
        {
            first.Hub.Saved += x => Interlocked.Add(ref heard, x.Number);
            second.Hub.Saved += x => Interlocked.Add(ref heard, x.Number);
            await first.Connect(address, new HubConnectOptions("Packed"));
            await second.Connect(address, new HubConnectOptions("Json"));

            var endpoint = host.GetRequiredService<IHubContext<NoteHub>>();
            var formats = endpoint.ConnectedClients.OrderBy(x => x.Name).Select(x => endpoint.TransportEndpoint.GetSerializer(x.Id));
            Require(String.Join(",", formats) == "json,msgpack", $"formats were {String.Join(",", formats)}");

            await first.Hub.Save(new Note("a", 1));
            var notes = await second.Hub.Save(new Note("b", 10));
            Require(notes.SequenceEqual([new Note("a", 1), new Note("b", 10)]), "the notes came back wrong");
            await Until(() => Volatile.Read(ref heard) == 22);
        });
        failed += await Check("Resume proof", () =>
        {
            var key = HubResumeKey.Create()!;
            var challenge = new HubResumeChallenge("token");
            var proof = challenge.Answer(key.Sign(challenge.Nonce.Span, "token"));
            Require(proof.IsBy(Convert.FromBase64String(key.PublicKey), "token"), "the key's own signature was refused");
            Require(!proof.IsBy(Convert.FromBase64String(HubResumeKey.Create()!.PublicKey), "token"), "another key's signature was taken");
            return Task.CompletedTask;
        });
        failed += await Check("Sign-in", () =>
        {
            var users = host.GetRequiredService<IHubContext<NoteHub>>().ConnectedClients.Select(x => x.UserId).ToList();
            Require(users is ["ann", "ann"], $"users were {String.Join(",", users)}");
            return Task.CompletedTask;
        });
        failed += await Check("Filters and permissions", async () =>
        {
            var filter = host.GetRequiredService<CountCalls>();
            var before = Volatile.Read(ref filter.Count);
            Require(await first.Hub.Clear() == "cleared", "the wrong answer");
            Require(Volatile.Read(ref filter.Count) == before + 1, "the filter didn't run");
            var refused = await Error(() => first.Hub.Close());
            Require(refused.RemoteErrorType == HubRemoteException.NotAllowed, $"refused with {refused.RemoteErrorType}");
        });
        failed += await Check("Hub errors", async () =>
        {
            Require((await Error(() => first.Hub.Fail(true))).Message == "Not yours", "a HubException's message was lost");
            var hidden = await Error(() => first.Hub.Fail(false));
            Require(hidden.RemoteErrorType == HubRemoteException.CallFailed && !hidden.Message.Contains("private"), $"told the client: {hidden.Message}");
        });
        failed += await Check("Hub call limit", async () =>
        {
            Task[] held = [first.Hub.Hold(), first.Hub.Hold()];
            var refused = await Error(() => first.Hub.Hold());
            host.GetRequiredService<NoteStore>().Gate.Release(2);
            await Task.WhenAll(held);
            Require(refused.RemoteErrorType == HubRemoteException.TooManyCalls, $"refused with {refused.RemoteErrorType}");
        });
        failed += await Check("Hub metrics", async () =>
        {
            await Until(() => Volatile.Read(ref calls) >= 6);

            // held well past the hub's 1 ms: a native build answers loopback calls faster than that
            var held = first.Hub.Hold();
            await Task.Delay(30);
            host.GetRequiredService<NoteStore>().Gate.Release();
            await held;
            await Until(() => Volatile.Read(ref slow) >= 1);
        });
        failed += await Check("Hub traces", async () =>
        {
            ActivityTraceId trace;
            using (var root = app.StartActivity("tap"))
            {
                trace = root!.TraceId;
                await second.Hub.Save(new Note("c", 100));
            }
            Activity? Span(string name) => spans.FirstOrDefault(x => x.TraceId == trace && x.DisplayName == name);
            await Until(() => Span("NoteHub/Save") != null);
            Require(Span("notes/Save")?.SpanId == Span("NoteHub/Save")!.ParentSpanId, "the host's span isn't under the client's");
        });

        await host.GetRequiredService<IUniversalHubHost>().Stop();
        failed += await Check("Keep connected", KeepConnected);
        return failed;
    }


    // a hub that stops and starts again: the client connects again as a new connection, with keep-alive timeouts set
    static async Task KeepConnected()
    {
        int port;
        using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        await using var host = new ServiceCollection()
            .AddLogging()
            .AddSingleton<NoteStore>()
            .AddUniversalServer(server => server
                .Authorize(_ => new AnnMayClear())
                .Http(o => o.Advertise = false)
                .HttpServer(http =>
                {
                    http.Options.Address = IPAddress.Loopback;
                    http.Options.Port = port;
                })
                .AddHub<NoteHub>("notes", h => h.UseHttp()))
            .BuildServiceProvider();
        var hubs = host.GetRequiredService<IUniversalHubHost>();
        await hubs.Start();

        await using var services = new ServiceCollection()
            .AddLogging()
            .AddUniversalHubClient<INoteHub>("notes", o =>
            {
                o.KeepConnected = true;
                o.UseHttp(configure: h =>
                {
                    h.KeepAliveInterval = TimeSpan.FromSeconds(1);
                    h.KeepAliveTimeout = TimeSpan.FromSeconds(1);
                });
            })
            .BuildServiceProvider();
        var client = services.GetRequiredService<IUniversalHubClient<INoteHub>>();
        await client.Connect(HttpHubHost.FromUrl(new Uri($"http://127.0.0.1:{port}/")), new HubConnectOptions("Kept"));
        var connected = 0;
        client.Connected += (_, _) => Interlocked.Increment(ref connected);

        await hubs.Stop();
        await Until(() => client.Status == HubClientStatus.Disconnected);
        await hubs.Start();
        await Until(() => Volatile.Read(ref connected) == 1 && client.Status == HubClientStatus.Connected);
        Require((await client.Hub.Save(new Note("back", 1))).Count == 1, "the call after reconnecting failed");
        await client.Disconnect();
        await hubs.Stop();
    }


    static ServiceProvider Client(Action<UniversalHubClientOptions> configure) => new ServiceCollection()
        .AddLogging()
        .AddUniversalHubClient<INoteHub>("notes", o =>
        {
            o.AccessToken(_ => Task.FromResult<string?>("ann"));
            o.UseHttp();
            configure(o);
        })
        .BuildServiceProvider();


    static async Task<HubRemoteException> Error(Func<Task> call)
    {
        try
        {
            await call().WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (HubRemoteException ex)
        {
            return ex;
        }
        throw new InvalidOperationException("the call didn't fail");
    }


    static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }


    static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
            await Task.Delay(20);
        Require(condition(), "condition not met in time");
    }


    static async Task<int> Check(string name, Func<Task> check)
    {
        try
        {
            await check();
            return Report.Check(name, true);
        }
        catch (Exception ex)
        {
            return Report.Check(name, false, ex.Message, ex.StackTrace);
        }
    }
}
