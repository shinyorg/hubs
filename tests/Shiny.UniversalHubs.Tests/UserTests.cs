using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Shiny.UniversalHubs;
using Shiny.Net.HttpServer;
using Shiny.Net.HttpServer.Testing;

namespace Shiny.UniversalHubs.Tests;


[UniversalHubContract]
public interface IUserHub
{
    Task<string?> MyUser();
    Task TellUser(string userId, string text);
    Task TellUsers(string[] userIds, string text);

    event Action<string> Told;
}


public class UserHub : UniversalHub<IUserHub>
{
    public Task<string?> MyUser() => Task.FromResult(this.Context.UserId);
    public Task TellUser(string userId, string text) => this.Clients.User(userId).Told(text);
    public Task TellUsers(string[] userIds, string text) => this.Clients.Users(userIds).Told(text);
}


/// <summary>
/// Users: <see cref="UniversalServerOptions.GetUserId"/> names a connection's user, and Clients.User / Users and
/// DisconnectUser reach every connection of it - here over Multipeer, where the user comes from the handshake
/// </summary>
public class UserTests : IAsyncLifetime
{
    const string HubName = "users";
    const string ServiceType = "usertest-mc";

    static UserTests() => Json.AddContext(TestJsonContext.Default);

    readonly List<ServiceProvider> clientContainers = new();
    readonly FakeMultipeerNetwork network = new();
    TestHttpServer app = null!;
    IUniversalHubHost host = null!;


    public async ValueTask InitializeAsync()
    {
        var builder = HttpServer.CreateBuilder();
        builder.Options.Port = 0;
        builder.Services.AddSingleton(NoBluetoothHosting.Create());
        builder.Services.AddSingleton<IMultipeerLink>(this.network);
        builder.Services.AddUniversalServer(server => server
            .Configure(o => o.GetUserId = c =>
            {
                if (c.Client.Properties.TryGetValue("user", out var user))
                    return user == "bad" ? throw new InvalidOperationException("Unknown user") : user;

                return null;
            })
            .Multipeer(ServiceType)
            .AddHub<UserHub>(HubName, h => h.MaxClients(10).UseMultipeer())
        );
        this.app = TestHttpServer.For(builder.Build());
        this.host = this.app.Services.GetRequiredService<IUniversalHubHost>();
        TransportAssert.Equal([typeof(MultipeerHostTransport)], await this.host.Start());
    }


    public async ValueTask DisposeAsync()
    {
        foreach (var c in this.clientContainers)
            await c.DisposeAsync();

        await this.app.DisposeAsync();
    }


    async Task<IUniversalHubClient<IUserHub>> Connect(string name, string? user)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IMultipeerLink>(this.network)
            .AddUniversalHubClient<IUserHub>(HubName, o => o.UseMultipeer(ServiceType, mc => mc.DisplayName = name))
            .BuildServiceProvider();
        this.clientContainers.Add(services);

        var client = services.GetRequiredService<IUniversalHubClient<IUserHub>>();
        var found = await client.DiscoverAll([typeof(MultipeerClientTransport)]).FirstAsync().ToTask().WaitAsync(TimeSpan.FromSeconds(5));
        var properties = user == null ? null : new Dictionary<string, string> { ["user"] = user };
        await client.Connect(found, new HubConnectOptions(name, "1.0", properties));
        return client;
    }


    static List<string> Listen(IUniversalHubClient<IUserHub> client)
    {
        var heard = new List<string>();
        client.Hub.Told += x =>
        {
            lock (heard)
                heard.Add(x);
        };
        return heard;
    }


    static int Count(List<string> heard)
    {
        lock (heard)
            return heard.Count;
    }


    [Fact]
    public async Task TheUserIdComesFromGetUserId()
    {
        var alice = await this.Connect("phone", "alice");
        var anonymous = await this.Connect("tablet", null);

        Assert.Equal("alice", await alice.Hub.MyUser());
        Assert.Null(await anonymous.Hub.MyUser());

        var context = this.app.Services.GetRequiredService<IHubContext<UserHub>>();
        Assert.Contains(context.ConnectedClients, x => x.Name == "phone" && x.UserId == "alice");
        Assert.Contains(context.ConnectedClients, x => x.Name == "tablet" && x.UserId == null);
    }


    [Fact]
    public async Task AUserIsReachedOnEveryConnection()
    {
        var alicePhone = await this.Connect("alice-phone", "alice");
        var aliceTablet = await this.Connect("alice-tablet", "alice");
        var bob = await this.Connect("bob-phone", "bob");
        var phoneHeard = Listen(alicePhone);
        var tabletHeard = Listen(aliceTablet);
        var bobHeard = Listen(bob);

        await bob.Hub.TellUser("alice", "hi alice");

        await WaitFor(() => Count(phoneHeard) == 1 && Count(tabletHeard) == 1);
        Assert.Equal(["hi alice"], phoneHeard);
        Assert.Equal(["hi alice"], tabletHeard);

        // user ids are case-sensitive, and a user with no connection is nobody
        await bob.Hub.TellUser("ALICE", "nope");
        await bob.Hub.TellUser("carol", "nope");
        await bob.Hub.TellUser("bob", "marker");
        await WaitFor(() => Count(bobHeard) == 1);
        Assert.Equal(1, Count(phoneHeard));
    }


    [Fact]
    public async Task SeveralUsersAtOnce()
    {
        var alice = await this.Connect("alice-phone", "alice");
        var bob = await this.Connect("bob-phone", "bob");
        var carol = await this.Connect("carol-phone", "carol");
        var aliceHeard = Listen(alice);
        var bobHeard = Listen(bob);
        var carolHeard = Listen(carol);

        await carol.Hub.TellUsers(["alice", "bob"], "both");
        await WaitFor(() => Count(aliceHeard) == 1 && Count(bobHeard) == 1);

        await carol.Hub.TellUser("carol", "marker");
        await WaitFor(() => Count(carolHeard) == 1);
        Assert.Equal(["marker"], carolHeard);
    }


    [Fact]
    public async Task UsersFromTheHubContext()
    {
        var alice = await this.Connect("alice-phone", "alice");
        var heard = Listen(alice);

        var context = this.app.Services.GetRequiredService<IHubContext<UserHub>>();
        await context.Clients.User("alice").Told("from outside");
        await WaitFor(() => Count(heard) == 1);
    }


    [Fact]
    public async Task DisconnectUserEndsEveryConnectionOfIt()
    {
        var alicePhone = await this.Connect("alice-phone", "alice");
        var aliceTablet = await this.Connect("alice-tablet", "alice");
        var bob = await this.Connect("bob-phone", "bob");

        var context = this.app.Services.GetRequiredService<IHubContext<UserHub>>();
        Assert.Equal(2, await context.DisconnectUser("alice", "banned"));

        await WaitFor(() => alicePhone.Status == HubClientStatus.Disconnected && aliceTablet.Status == HubClientStatus.Disconnected);
        Assert.Equal(HubClientStatus.Connected, bob.Status);
        await WaitFor(() => context.ConnectedClients.Count == 1);
        Assert.Equal(0, await context.DisconnectUser("alice"));
    }


    [Fact]
    public async Task AGetUserIdThatThrowsRefusesTheClient()
    {
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => this.Connect("intruder", "bad"));
        Assert.Contains("Unknown user", ex.Message);

        var context = this.app.Services.GetRequiredService<IHubContext<UserHub>>();
        Assert.Empty(context.ConnectedClients);
    }


    static async Task WaitFor(Func<bool> condition, int timeoutMs = 5000)
    {
        for (var i = 0; i < timeoutMs / 20 && !condition(); i++)
            await Task.Delay(20);
        Assert.True(condition(), "condition not met in time");
    }
}
