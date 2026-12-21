using System.Collections.Concurrent;
using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;

namespace Shiny.UniversalHubs.Tests;

[UniversalHubContract]
public interface IRoomHub
{
    Task<string> Say(string text);
    void Wave();
    Task Fail(string how);
    IAsyncEnumerable<int> Count(int to, CancellationToken cancellationToken);
    Task<int> Upload(HubFile file);
    Task Kick(string who);
    Task Close();
    Task Both();
    IAsyncEnumerable<int> Secrets(CancellationToken cancellationToken);
}


public abstract class RoomHubBase : UniversalHub<IRoomHub>
{
    [HubRequires("room.kick")]
    public virtual Task Kick(string who) => Task.CompletedTask;
}


public class RoomHub(CallLog log) : RoomHubBase
{
    public Task<string> Say(string text)
    {
        log.Add("Say");
        return Task.FromResult(text.ToUpperInvariant());
    }

    public void Wave() => log.Add("Wave");
    public Task Fail(string how) => throw (how == "hub" ? new HubException("said so") : new InvalidOperationException("/secret"));

    public async IAsyncEnumerable<int> Count(int to, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        for (var i = 1; i <= to; i++)
        {
            await Task.Yield();
            yield return i;
        }
        if (to == 3)
            throw new HubException("no further");
        if (to == 1000)
            await Task.Delay(Timeout.Infinite, cancellationToken);
        log.Add("Counted");
    }

    public async Task<int> Upload(HubFile file)
    {
        await using var stream = file.OpenRead();
        using var bytes = new MemoryStream();
        await stream.CopyToAsync(bytes);
        return (int)bytes.Length;
    }

    // overriding it doesn't open it up
    public override Task Kick(string who)
    {
        log.Add("Kick");
        return Task.CompletedTask;
    }

    [HubRequires(Role = "admin")]
    public Task Close()
    {
        log.Add("Close");
        return Task.CompletedTask;
    }

    [HubRequires("room.both", Role = "admin")]
    [HubRequires("room.also")]
    public Task Both()
    {
        log.Add("Both");
        return Task.CompletedTask;
    }

    [HubRequires("room.secrets")]
    public async IAsyncEnumerable<int> Secrets([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        log.Add("Secrets");
        await Task.Yield();
        yield return 42;
    }
}


[UniversalHubContract]
public interface IStaffHub { Task<string> Ping(); }

[HubRequires(Role = "admin")]
public class StaffHub : UniversalHub<IStaffHub>
{
    public Task<string> Ping() => Task.FromResult("pong");
}


public sealed class CallLog
{
    readonly ConcurrentQueue<string> lines = new();
    public void Add(string line) => this.lines.Enqueue(line);
    public List<string> Lines => this.lines.ToList();
}


public sealed class LoggingFilter(CallLog log) : IHubFilter
{
    public async ValueTask Invoke(HubFilterContext context, HubFilterDelegate next)
    {
        log.Add($"> {context.Hub}.{context.Method}{(context.IsStream ? "*" : "")} on {context.Transport?.DisplayName}");
        try
        {
            await next(context);
            log.Add($"< {context.Method}");
        }
        catch (Exception ex)
        {
            log.Add($"! {context.Method} {ex.GetType().Name}");
            throw;
        }
    }
}


public class FilterTests : IAsyncLifetime
{
    static FilterTests() => Json.AddContext(TestJsonContext.Default);
    static CancellationToken Token => TestContext.Current.CancellationToken;

    readonly FakeMultipeerNetwork network = new();
    readonly List<ServiceProvider> containers = new();
    readonly CallLog log = new();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var container in Enumerable.Reverse(this.containers))
            await container.DisposeAsync();
    }


    static ClaimsPrincipal User(string name, params string[] roles)
        => new(new ClaimsIdentity([new("sub", name), .. roles.Select(x => new Claim(ClaimTypes.Role, x))], "Test"));


    async Task<ServiceProvider> Host(Action<UniversalServerBuilder>? server = null, Action<UniversalHubBuilder>? hub = null, bool authorize = true)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(this.log)
            .AddSingleton<IMultipeerLink>(this.network)
            .AddUniversalServer(s =>
            {
                s.Multipeer("filters");
                s.Authenticate((token, _) => Task.FromResult<HubSignIn?>(User(token, token.StartsWith("admin") ? ["admin"] : [])));
                if (authorize)
                    s.Authorize((call, permission, _) =>
                    {
                        this.log.Add($"? {permission} {call.User?.FindFirst("sub")?.Value}");
                        if (permission == "room.also" && call.User?.FindFirst("sub")?.Value == "admin-breaks")
                            throw new InvalidOperationException("/secret");
                        return ValueTask.FromResult(call.User?.FindFirst("sub")?.Value is "admin" or "admin-breaks" or "bob");
                    });
                server?.Invoke(s);
                s.AddHub<RoomHub>("room", h =>
                {
                    h.UseMultipeer();
                    hub?.Invoke(h);
                });
                s.AddHub<StaffHub>("staff", h => h.UseMultipeer());
            })
            .BuildServiceProvider();
        this.containers.Add(services);
        await services.GetRequiredService<IUniversalHubHost>().Start(Token);
        return services;
    }


    async Task<T> Connect<T>(string hub, string? token = null) where T : class
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IMultipeerLink>(this.network)
            .AddUniversalHubClient<T>(hub, o =>
            {
                o.UseMultipeer("filters");
                if (token != null)
                    o.AccessToken(_ => Task.FromResult<string?>(token));
            })
            .BuildServiceProvider();
        this.containers.Add(services);
        var client = services.GetRequiredService<IUniversalHubClient<T>>();
        await Find(client);
        return client.Hub;
    }


    static async Task Find<T>(IUniversalHubClient<T> client) where T : class
    {
        var found = new TaskCompletionSource<HubHostInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (client.DiscoverAll().Subscribe(x => found.TrySetResult(x)))
            await client.Connect(await found.Task.WaitAsync(TimeSpan.FromSeconds(5), Token), new HubConnectOptions("Tester"), Token);
    }


    static async Task WaitFor(Func<bool> condition)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
            await Task.Delay(10, cts.Token);
    }


    static async Task<List<int>> Take(IAsyncEnumerable<int> items, int count = Int32.MaxValue)
    {
        var all = new List<int>();
        await foreach (var item in items)
        {
            all.Add(item);
            if (all.Count == count)
                break;
        }
        return all;
    }


    [Fact]
    public async Task FiltersRunAroundEveryCallInOrder()
    {
        await this.Host(
            s => s.Filter<LoggingFilter>(),
            h => h.Filter(async (context, next) =>
            {
                this.log.Add("hub>");
                await next(context);
                this.log.Add("<hub");
            })
        );
        var hub = await this.Connect<IRoomHub>("room");
        Assert.Equal("HI", await hub.Say("hi"));
        Assert.Equal(["> room.Say on Multipeer", "hub>", "Say", "<hub", "< Say"], this.log.Lines);

        // one nobody waits for
        hub.Wave();
        await WaitFor(() => this.log.Lines.Contains("< Wave"));

        // and one with a file
        Assert.Equal(5000, await hub.Upload(HubFile.FromStream(new MemoryStream(new byte[5000]), "a.bin", 5000)));
        await WaitFor(() => this.log.Lines.Contains("< Upload"));

        // the server's own filter runs on every hub; the hub's only on its own
        var staff = await this.Connect<IStaffHub>("staff", "admin");
        Assert.Equal("pong", await staff.Ping());
        await WaitFor(() => this.log.Lines[^1] == "< Ping");
        Assert.Equal("> staff.Ping on Multipeer", this.log.Lines[^2]);
    }


    [Fact]
    public async Task AFilterIsAroundAWholeStream()
    {
        await this.Host(s => s.Filter<LoggingFilter>());
        var hub = await this.Connect<IRoomHub>("room");
        Assert.Equal([1, 2, 3, 4, 5], await Take(hub.Count(5, Token)));
        await WaitFor(() => this.log.Lines.Count == 3);
        Assert.Equal(["> room.Count* on Multipeer", "Counted", "< Count"], this.log.Lines);

        // one that fails half way
        var failed = await Assert.ThrowsAsync<HubRemoteException>(() => Take(hub.Count(3, Token)));
        Assert.Equal("no further", failed.Message);
        await WaitFor(() => this.log.Lines[^1] == "! Count HubException");

        // and one its client leaves: the filter still sees the end
        var before = this.log.Lines.Count;
        Assert.Equal([1, 2], await Take(hub.Count(1000, Token), 2));
        await WaitFor(() => this.log.Lines.Count == before + 2);
    }


    [Fact]
    public async Task AFilterSeesFailuresAndCantHideThem()
    {
        await this.Host(s => s
            .Filter(async (context, next) =>
            {
                try
                {
                    await next(context);
                }
                catch (Exception ex)
                {
                    this.log.Add(ex.Message);
                    if (context.Method == "Say")
                        throw new HubException("instead");
                }
            }));
        var hub = await this.Connect<IRoomHub>("room");
        Assert.Equal("said so", (await Assert.ThrowsAsync<HubRemoteException>(() => hub.Fail("hub"))).Message);
        var hidden = await Assert.ThrowsAsync<HubRemoteException>(() => hub.Fail("other"));
        Assert.Equal(HubRemoteException.CallFailed, hidden.RemoteErrorType);
        Assert.DoesNotContain("secret", hidden.Message);
        // the filter is the host's own: it gets to see what the client doesn't
        Assert.Equal(["said so", "/secret"], this.log.Lines);
    }


    [Theory]
    [InlineData("throws", "not now", nameof(HubException))]
    [InlineData("skips", "Say was refused", HubRemoteException.NotAllowed)]
    [InlineData("twice", null, HubRemoteException.CallFailed)]
    public async Task AFilterThatDoesntGoOnRefusesTheCall(string how, string? message, string type)
    {
        await this.Host(s => s.Filter(async (context, next) =>
        {
            if (how == "throws")
                throw new HubException("not now");
            if (how == "twice")
            {
                await next(context);
                await next(context);
            }
        }));
        var hub = await this.Connect<IRoomHub>("room");
        var refused = await Assert.ThrowsAsync<HubRemoteException>(() => hub.Say("hi"));
        Assert.Equal(type, refused.RemoteErrorType);
        if (message != null)
            Assert.Equal(message, refused.Message);
        Assert.Equal(how == "twice" ? ["Say"] : [], this.log.Lines);

        if (how != "twice")
        {
            await Assert.ThrowsAsync<HubRemoteException>(() => Take(hub.Count(5, Token)));
            Assert.Empty(this.log.Lines);
        }
    }


    [Fact]
    public async Task ACallIsntOverBeforeItsMethodIs()
    {
        // a filter that forgets to wait
        await this.Host(s => s.Filter((context, next) =>
        {
            _ = next(context).AsTask();
            return ValueTask.CompletedTask;
        }));
        var hub = await this.Connect<IRoomHub>("room");
        Assert.Equal("HI", await hub.Say("hi"));
        Assert.Equal([1, 2], await Take(hub.Count(2, Token)));
        Assert.Equal(5000, await hub.Upload(HubFile.FromStream(new MemoryStream(new byte[5000]), "a.bin", 5000)));
    }


    [Fact]
    public async Task OnlyWhoIsAllowedToCanCall()
    {
        await this.Host(s => s.Filter<LoggingFilter>());
        var nobody = await this.Connect<IRoomHub>("room");
        var ann = await this.Connect<IRoomHub>("room", "ann");
        var bob = await this.Connect<IRoomHub>("room", "bob");
        var admin = await this.Connect<IRoomHub>("room", "admin");

        async Task Refused(Func<Task> call)
        {
            var refused = await Assert.ThrowsAsync<HubRemoteException>(call);
            Assert.Equal(HubRemoteException.NotAllowed, refused.RemoteErrorType);
        }

        // a permission: the app decides
        await Refused(() => nobody.Kick("x"));
        await Refused(() => ann.Kick("x"));
        await bob.Kick("x");
        // a role: the signed in user's
        await Refused(() => nobody.Close());
        await Refused(() => bob.Close());
        await admin.Close();
        // several: every one of them
        await Refused(() => bob.Both());
        await admin.Both();
        // a stream
        await Refused(() => Take(ann.Secrets(Token)));
        Assert.Equal([42], await Take(bob.Secrets(Token)));
        // nothing asked
        Assert.Equal("HI", await nobody.Say("hi"));
        // a whole hub
        await Refused(async () => await (await this.Connect<IStaffHub>("staff", "bob")).Ping());

        Assert.Equal(["Kick", "Close", "Both", "Secrets", "Say"], this.log.Lines.Where(x => !x.Contains(' ')));
        // refused before the app's own filters hear of it
        Assert.Single(this.log.Lines, x => x.StartsWith("> room.Kick"));
        // the role is looked at first: nobody asked the app about bob
        Assert.DoesNotContain("? room.both bob", this.log.Lines);
    }


    [Fact]
    public async Task AnAuthorizerThatFailsRefuses()
    {
        await this.Host();
        var hub = await this.Connect<IRoomHub>("room", "admin-breaks");
        var failed = await Assert.ThrowsAsync<HubRemoteException>(() => hub.Both());
        Assert.Equal(HubRemoteException.CallFailed, failed.RemoteErrorType);
        Assert.DoesNotContain("secret", failed.Message);
        Assert.DoesNotContain("Both", this.log.Lines);
    }


    [Fact]
    public async Task PermissionsNeedSomeoneToDecide()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => this.Host(authorize: false));
        Assert.Contains("RoomHub", ex.Message);
        Assert.Contains("Authorize", ex.Message);

        // roles don't
        new ServiceCollection().AddUniversalServer(s => s.Multipeer("filters").AddHub<StaffHub>("staff", h => h.UseMultipeer()));
        // one the app put in the container itself will do
        new ServiceCollection()
            .AddSingleton<IHubAuthorizer, NobodyMay>()
            .AddUniversalServer(s => s.Multipeer("filters").AddHub<RoomHub>("room", h => h.UseMultipeer()));
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddUniversalServer(s => s
            .Authorize<NobodyMay>()
            .Authorize(_ => new NobodyMay())));
    }

    public sealed class NobodyMay : IHubAuthorizer
    {
        public ValueTask<bool> IsAllowed(HubFilterContext context, string permission, CancellationToken cancellationToken) => ValueTask.FromResult(false);
    }


    [Fact]
    public async Task AFilterMayUseTheHubsOwnContext()
    {
        var created = 0;
        await this.Host(s => s.Filter(sp =>
        {
            Interlocked.Increment(ref created);
            return new ContextFilter(sp.GetRequiredService<IHubContext<RoomHub>>(), this.log);
        }));
        var hub = await this.Connect<IRoomHub>("room");
        await hub.Say("hi");
        var staff = await this.Connect<IStaffHub>("staff", "admin");
        await staff.Ping();
        Assert.Equal(["1", "Say", "1"], this.log.Lines);
        // one filter, however many hubs it is on
        Assert.Equal(1, created);
    }

    sealed class ContextFilter(IHubContext<RoomHub> context, CallLog log) : IHubFilter
    {
        public ValueTask Invoke(HubFilterContext call, HubFilterDelegate next)
        {
            log.Add(context.ConnectedClients.Count.ToString());
            return next(call);
        }
    }


    [Fact]
    public async Task DynamicHubsSayWhatTheyRequireInTheirDefinition()
    {
        var host = await this.Host(s => s.AllowDynamicHubs().Filter<LoggingFilter>());
        var hubs = host.GetRequiredService<IDynamicHubs>();
        var dynamic = hubs.Add(
            new DynamicHubDefinition("board").Requires("Wipe", "board.wipe").Requires("Close", role: "admin"),
            new EchoHandler(this.log)
        );
        await dynamic.Start(Token);

        var ann = await this.Dynamic("board", "ann");
        var bob = await this.Dynamic("board", "bob");
        foreach (var name in (string[])["Wipe", "wipe", "WIPE", "Close"])
        {
            var refused = await Assert.ThrowsAsync<HubRemoteException>(() => ann.Invoke(name, []));
            Assert.Equal(HubRemoteException.NotAllowed, refused.RemoteErrorType);
        }
        await ann.Invoke("Read", []);
        await bob.Invoke("wipe", []);
        Assert.Equal(["Read", "wipe"], this.log.Lines.Where(x => !x.Contains(' ')));

        Assert.Throws<ArgumentException>(() => new DynamicHubDefinition("x").Requires("Wipe"));
        var unguarded = await this.Bare();
        Assert.Throws<InvalidOperationException>(() => unguarded.Add(new DynamicHubDefinition("board").Requires(null, "board.use"), new EchoHandler(this.log)));
    }


    Task<IDynamicHubs> Bare()
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IMultipeerLink>(this.network)
            .AddUniversalServer(s => s.Multipeer("filters").AllowDynamicHubs())
            .BuildServiceProvider();
        this.containers.Add(services);
        return Task.FromResult(services.GetRequiredService<IDynamicHubs>());
    }


    async Task<IDynamicHubCalls> Dynamic(string hub, string token)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IMultipeerLink>(this.network)
            .AddDynamicHubClients(o => o.UseMultipeer("filters").AccessToken(_ => Task.FromResult<string?>(token)))
            .BuildServiceProvider();
        this.containers.Add(services);
        var client = services.GetRequiredService<IDynamicHubClients>().Create(hub);
        await Find(client);
        return client.Hub;
    }


    sealed class EchoHandler(CallLog log) : IDynamicHubHandler
    {
        public DynamicHubMethodKind GetMethodKind(string method) => DynamicHubMethodKind.Invoke;

        public Task<byte[]?> Invoke(DynamicHubCall call, CancellationToken cancellationToken)
        {
            log.Add(call.Method);
            return Task.FromResult<byte[]?>(null);
        }

        public IAsyncEnumerable<byte[]> Stream(DynamicHubCall call, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task OnConnectedAsync(HubConnection connection) => Task.CompletedTask;
        public Task OnDisconnectedAsync(HubConnection connection, HubDisconnect disconnect) => Task.CompletedTask;
    }
}
