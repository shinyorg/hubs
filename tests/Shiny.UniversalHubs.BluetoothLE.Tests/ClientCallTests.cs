using Microsoft.Extensions.DependencyInjection;
using Shiny.UniversalHubs.Protocol;

namespace Shiny.UniversalHubs.Tests;


[UniversalHubContract]
public interface IAskHub
{
    Task<string> AskMe(string question);
    Task PokeMe();
    Task<string> NoteThenAsk(int notes);

    event Action<string> Note;

    Func<string, Task<string>> Question { get; set; }
    Func<int, CancellationToken, Task> Wait { get; set; }
    Func<Task> Poke { get; set; }
}


public class AskHub : UniversalHub<IAskHub>
{
    public Task<string> AskMe(string question) => this.Clients.Caller.Question(question);
    public Task PokeMe() => this.Clients.Caller.Poke();

    public async Task<string> NoteThenAsk(int notes)
    {
        for (var i = 0; i < notes; i++)
            await this.Clients.Caller.Note(i.ToString());

        return await this.Clients.Caller.Question("how many?");
    }
}


/// <summary>
/// Client calls - the host calls a client's handler (a contract delegate property) and waits for its answer - over BLE
/// GATT frames: the generated proxy against a real HubRuntime through FrameHostSession
/// </summary>
public class ClientCallTests : IAsyncLifetime
{
    const string HubName = "ask";

    static ClientCallTests() => Json.AddContext(TestJsonContext.Default);

    readonly HubProtocolOptions options = new() { RequestTimeout = TimeSpan.FromSeconds(10) };
    readonly Dictionary<string, HubProxy> clients = new();
    readonly IHubSerializer serializer = new JsonHubSerializer();
    ServiceProvider services = null!;
    HubRuntime runtime = null!;
    FrameHostSession session = null!;


    public ValueTask InitializeAsync()
    {
        this.services = new ServiceCollection().AddTransient<AskHub>().BuildServiceProvider();
        this.runtime = new HubRuntime(
            new HubDefinition(typeof(AskHub), HubName, new HubOptions { MaxClients = 4 }),
            HubDispatchers.Get(typeof(AskHub)),
            this.services,
            this.options,
            this.serializer,
            null
        )
        {
            HostName = "TestHost",
            IsRunning = true
        };
        this.session = new FrameHostSession(this.runtime, this.options, null)
        {
            Notify = (peer, frame, _) =>
            {
                if (this.clients.TryGetValue(peer.Id, out var client))
                    client.ReceiveFrame(frame);
                return Task.CompletedTask;
            }
        };
        return ValueTask.CompletedTask;
    }


    public async ValueTask DisposeAsync() => await this.services.DisposeAsync();


    async Task<IAskHub> Connect(string peerId)
    {
        var client = HubProxyFactories.Create<IAskHub>(new HubClientServices(this.options, this.serializer), HubName);
        this.clients[peerId] = client;
        await client.ConnectTransport(
            (frame, _) =>
            {
                if (!this.session.OnFrame(peerId, 23, null, frame))
                    throw new InvalidOperationException("GATT write failed");
                return Task.CompletedTask;
            },
            23,
            new HubHandshakeOptions(peerId, "1.0"),
            CancellationToken.None
        );
        return (IAskHub)client;
    }


    IHubClients<HubPush<IAskHub>> Clients => new HubClients<HubPush<IAskHub>>(this.runtime, t => new HubPush<IAskHub>(t, this.serializer));


    [Fact]
    public async Task TheHostGetsTheClientsAnswer()
    {
        var hub = await this.Connect("peer-1");
        hub.Question = q => Task.FromResult($"{q}? {new string('y', 300)}");   // longer than a frame

        Assert.Equal($"why? {new string('y', 300)}", await hub.AskMe("why"));
        Assert.Equal($"how? {new string('y', 300)}", await this.Clients.Client("peer-1").Question("how"));
    }


    [Fact]
    public async Task TheHandlerRunsAfterThePushesSentBeforeIt()
    {
        var hub = await this.Connect("peer-1");
        var seen = 0;
        hub.Note += _ =>
        {
            // a slow push handler: the call right behind the pushes must still wait for them to be raised
            Thread.Sleep(30);
            Interlocked.Increment(ref seen);
        };
        hub.Question = _ => Task.FromResult(Volatile.Read(ref seen).ToString());

        Assert.Equal("5", await hub.NoteThenAsk(5));
    }


    [Fact]
    public async Task AClientCallReturningTaskWaitsForTheHandler()
    {
        var hub = await this.Connect("peer-1");
        var poked = 0;
        hub.Poke = async () =>
        {
            await Task.Delay(50);
            Interlocked.Increment(ref poked);
        };

        await hub.PokeMe();
        Assert.Equal(1, poked);
    }


    [Fact]
    public async Task AMissingHandlerFailsOnTheHost()
    {
        await this.Connect("peer-1");
        var ex = await Assert.ThrowsAsync<HubRemoteException>(() => this.Clients.Client("peer-1").Question("anyone?"));
        Assert.Contains("no handler for Question", ex.Message);
    }


    [Fact]
    public async Task AFailingHandlerFailsOnTheHostAndTheConnectionCarriesOn()
    {
        var hub = await this.Connect("peer-1");
        hub.Question = _ => throw new InvalidOperationException("not telling");

        var ex = await Assert.ThrowsAsync<HubRemoteException>(() => this.Clients.Client("peer-1").Question("tell me"));
        Assert.Equal("not telling", ex.Message);

        hub.Question = q => Task.FromResult(q);
        Assert.Equal("ok", await hub.AskMe("ok"));
    }


    [Fact]
    public async Task AClientCallNeedsExactlyOneClient()
    {
        var one = await this.Connect("peer-1");
        var two = await this.Connect("peer-2");
        one.Question = two.Question = q => Task.FromResult(q);

        await Assert.ThrowsAsync<InvalidOperationException>(() => this.Clients.All.Question("everyone?"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => this.Clients.Client("nobody").Question("you?"));
        Assert.Equal("just you", await this.Clients.AllExcept("peer-2").Question("just you"));
    }


    [Fact]
    public async Task ATimedOutCallCancelsTheClientsHandler()
    {
        this.runtime.ClientCallTimeout = TimeSpan.FromMilliseconds(300);
        var hub = await this.Connect("peer-1");
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.Wait = async (_, ct) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
                throw;
            }
        };

        await Assert.ThrowsAsync<TimeoutException>(() => this.Clients.Client("peer-1").Wait(5));
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }


    [Fact]
    public async Task TheHostCancellingCancelsTheClientsHandler()
    {
        var hub = await this.Connect("peer-1");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.Wait = async (_, ct) =>
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
                throw;
            }
        };

        using var cts = new CancellationTokenSource();
        var call = this.Clients.Client("peer-1").Wait(5, cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }


    [Fact]
    public async Task AClientThatLeavesFailsItsWaitingCalls()
    {
        var hub = await this.Connect("peer-1");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.Wait = async (_, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        };

        var call = this.Clients.Client("peer-1").Wait(5);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        this.session.OnPeerGone("peer-1", new HubDisconnect(HubDisconnectReason.ClientDisconnect));

        await Assert.ThrowsAsync<HubDisconnectedException>(() => call.WaitAsync(TimeSpan.FromSeconds(5)));
    }


    [Fact]
    public async Task AnOlderClientIsNeverCalled()
    {
        // a client from before client calls doesn't say ClientCalls in its handshake
        var rejection = await this.runtime.Connect("old-1", new HandshakeInfo(FrameCodec.ProtocolVersion, "Old", "1.0", null), new NoCallsChannel(), CancellationToken.None);
        Assert.Null(rejection);

        var ex = await Assert.ThrowsAsync<HubException>(() => this.Clients.Client("old-1").Question("hello?"));
        Assert.Contains("older than client calls", ex.Message);
    }


    sealed class NoCallsChannel : IHubPeerChannel
    {
        public Task Push(string eventName, byte[] arguments, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task Disconnect(HubDisconnect disconnect, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
