using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs.Tests;

[UniversalHubContract]
public interface IWhoHub
{
    Task<string?> WhoAmI();
    Task<bool> Is(string role);
    Task Tell(string userId, string text);
    event Action<string> Told;
}


public class WhoHub : UniversalHub<IWhoHub>
{
    public Task<string?> WhoAmI() => Task.FromResult(this.Context.User == null ? null : $"{this.Context.UserId}:{this.Context.User.FindFirst("plan")?.Value}");
    public Task<bool> Is(string role) => Task.FromResult(this.Context.User?.IsInRole(role) == true);
    public Task Tell(string userId, string text) => this.Clients.User(userId).Told(text);
}


/// <summary>
/// Tokens here are "user", or "user@name" for one the authenticator knows more about
/// </summary>
public sealed class FakeTokens : IHubAuthenticator
{
    public ConcurrentQueue<string> Seen { get; } = new();
    public ConcurrentDictionary<string, DateTimeOffset> Expiries { get; } = new();
    public ConcurrentDictionary<string, DateTimeOffset> FirstSeen { get; } = new();

    public async ValueTask<HubSignIn?> Authenticate(string token, CancellationToken cancellationToken)
    {
        this.FirstSeen.TryAdd(token, DateTimeOffset.UtcNow);
        this.Seen.Enqueue(token);
        await Task.Yield();
        if (token.StartsWith("bad"))
            return null;
        if (token.StartsWith("boom"))
            throw new InvalidOperationException("the secret database");
        if (token.StartsWith("hangs"))
            await Task.Delay(Timeout.Infinite, CancellationToken.None);

        // "anon..." has no id at all
        var parts = token.Split('@');
        Claim[] claims = token.StartsWith("anon")
            ? [new("plan", parts.ElementAtOrDefault(1) ?? "free"), new(ClaimTypes.Role, "member")]
            : [new("sub", parts[0]), new("plan", parts.ElementAtOrDefault(1) ?? "free"), new(ClaimTypes.Role, "member")];
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            claims,
            token.StartsWith("nobody") ? null : "Fake"
        ));
        return new HubSignIn(user, this.Expiries.TryGetValue(token, out var expires) ? expires : null);
    }
}


public class SignInTests : IAsyncLifetime
{
    static SignInTests() => Json.AddContext(TestJsonContext.Default);
    static CancellationToken Token => TestContext.Current.CancellationToken;

    readonly LogSink log = new();
    readonly FakeTokens tokens = new();
    readonly List<ServiceProvider> containers = new();
    readonly List<DroppingRelay> relays = new();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var container in Enumerable.Reverse(this.containers))
            await container.DisposeAsync();
        foreach (var relay in this.relays)
            relay.Dispose();
    }


    async Task<(ServiceProvider Services, Uri Url)> Host(Action<UniversalHubBuilder>? hub = null, Action<UniversalServerOptions>? options = null)
    {
        var host = new ServiceCollection()
            .AddLogging(x => x.AddProvider(this.log).SetMinimumLevel(LogLevel.Trace))
            .AddUniversalServer(s => s
                .Configure(o => options?.Invoke(o))
                .Authenticate(_ => this.tokens)
                .HttpServer(x =>
                {
                    x.Options.Address = IPAddress.Loopback;
                    x.Options.Port = 0;
                })
                .Http(o => o.Advertise = false)
                .AddHub<WhoHub>("who", h =>
                {
                    h.UseHttp(serverSentEvents: true);
                    hub?.Invoke(h);
                }))
            .BuildServiceProvider();
        this.containers.Add(host);
        await host.GetRequiredService<IUniversalHubHost>().Start(Token);
        return (host, new Uri(host.GetRequiredService<HttpHostTransport>().ListenUrls[0]));
    }


    async Task<IUniversalHubClient<IWhoHub>> Connect(Uri url, Func<string?>? token, Action<UniversalHubClientOptions>? configure = null)
    {
        var services = new ServiceCollection()
            .AddLogging(x => x.AddProvider(this.log).SetMinimumLevel(LogLevel.Trace))
            .AddUniversalHubClient<IWhoHub>("who", o =>
            {
                if (token != null)
                    o.AccessToken(_ => Task.FromResult(token()));
                if (configure == null)
                    o.UseHttp();
                else
                    configure(o);
            })
            .BuildServiceProvider();
        this.containers.Add(services);
        var client = services.GetRequiredService<IUniversalHubClient<IWhoHub>>();
        await client.Connect(HttpHubHost.FromUrl(url), new HubConnectOptions("Tester"), Token);
        return client;
    }


    static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
            await Task.Delay(20, Token);
        Assert.True(condition(), "condition not met in time");
    }


    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATokenBecomesTheUser(bool sse)
    {
        var (_, url) = await this.Host(h => h.RequireUser());
        var ann = await this.Connect(url, () => "ann@pro", o => _ = sse ? o.UseHttpSse() : o.UseHttp());
        var ben = await this.Connect(url, () => "ben");

        Assert.Equal("ann:pro", await ann.Hub.WhoAmI());
        Assert.True(await ann.Hub.Is("member"));
        Assert.False(await ann.Hub.Is("admin"));

        // and its id is what Clients.User addresses
        var told = new TaskCompletionSource<string>();
        ann.Hub.Told += told.SetResult;
        await ben.Hub.Tell("ann", "hi");
        Assert.Equal("hi", await told.Task.WaitAsync(TimeSpan.FromSeconds(5), Token));
    }


    [Fact]
    public async Task WithoutATokenThereIsNoUser()
    {
        var (_, url) = await this.Host();
        Assert.Null(await (await this.Connect(url, null)).Hub.WhoAmI());
        Assert.Null(await (await this.Connect(url, () => null)).Hub.WhoAmI());
        Assert.Empty(this.tokens.Seen);
    }


    [Fact]
    public async Task AHubCanInsistOnAUser()
    {
        var (_, url) = await this.Host(h => h.RequireUser());
        Assert.Contains("Sign in", (await Assert.ThrowsAnyAsync<HubException>(() => this.Connect(url, null))).Message);
    }


    [Theory]
    [InlineData("bad")]
    [InlineData("boom")]
    [InlineData("nobody")]
    public async Task ABadTokenIsRefusedEvenWhereNoneIsNeeded(string token)
    {
        var (_, url) = await this.Host();
        var error = await Assert.ThrowsAnyAsync<HubException>(() => this.Connect(url, () => token));
        Assert.Contains("didn't accept your sign-in", error.Message);
        Assert.DoesNotContain("secret", error.Message);
    }


    [Fact]
    public async Task AnExpiredTokenIsRefused()
    {
        this.tokens.Expiries["ann"] = DateTimeOffset.UtcNow.AddSeconds(-1);
        var (_, url) = await this.Host();
        await Assert.ThrowsAnyAsync<HubException>(() => this.Connect(url, () => "ann"));
    }


    [Fact]
    public async Task AnAuthenticatorThatHangsIsGivenUpOn()
    {
        var (_, url) = await this.Host(options: o => o.AcceptTimeout = TimeSpan.FromMilliseconds(200));
        Assert.Contains("didn't accept", (await Assert.ThrowsAnyAsync<HubException>(() => this.Connect(url, () => "hangs"))).Message);
    }


    [Fact]
    public async Task ValidateClientSeesTheUserAndNotTheToken()
    {
        var seen = new List<(string? User, string? Token)>();
        var (_, url) = await this.Host(h => h.ValidateClient(x =>
        {
            seen.Add((x.User?.FindFirst("sub")?.Value, x.AccessToken));
            return null;
        }));
        await this.Connect(url, () => "ann");
        Assert.Equal([("ann", null)], seen);
    }


    [Fact]
    public async Task TheTokenIsNeverLogged()
    {
        var (_, url) = await this.Host();
        await this.Connect(url, () => "ann-very-secret");
        await Assert.ThrowsAnyAsync<HubException>(() => this.Connect(url, () => "boom-very-secret"));
        Assert.DoesNotContain(this.log.Entries, x => x.ToString()!.Contains("very-secret"));
        Assert.DoesNotContain("x1", new Protocol.HandshakeInfo(2, "n", null, null) { AccessToken = "x1" }.ToString());
        Assert.DoesNotContain("x1", new HubHandshake(3, "n", null, null) { AccessToken = "x1" }.ToString());
        Assert.DoesNotContain("x1", new PeerResume("x1") { AccessToken = "x1" }.ToString());
        Assert.DoesNotContain("x1", new Protocol.ResumeInfo(2, "x1") { AccessToken = "x1" }.ToString());
    }


    [Fact]
    public async Task ATokenIsNotSentOverAnOpenLink()
    {
        var asked = 0;
        Func<CancellationToken, Task<string?>> get = _ =>
        {
            asked++;
            return Task.FromResult<string?>("ann");
        };
        var error = await Assert.ThrowsAsync<HubException>(() => new HubAccessToken(get, false).Get(false, Token));
        Assert.Contains("isn't encrypted", error.Message);
        Assert.Equal(0, asked);
        Assert.Equal("ann", await new HubAccessToken(get, false).Get(true, Token));
        Assert.Equal("ann", await new HubAccessToken(get, true).Get(false, Token));

        Assert.True(HttpHubDialer.IsPrivate(new("wss://example.com/x")));
        Assert.True(HttpHubDialer.IsPrivate(new("ws://127.0.0.1:5000/x")));
        Assert.True(HttpHubDialer.IsPrivate(new("http://localhost/x")));
        Assert.False(HttpHubDialer.IsPrivate(new("ws://192.168.1.20:5000/x")));
        Assert.False(HttpHubDialer.IsPrivate(new("http://localhost.example.com/x")));
    }


    [Fact]
    public async Task ATokenIsRenewedBeforeItExpires()
    {
        // from when the host is up: starting it is no part of the token's life
        var (_, url) = await this.Host(h => h.RequireUser());
        this.tokens.Expiries["ann@1"] = DateTimeOffset.UtcNow.AddSeconds(1.5);
        var number = 0;
        var client = await this.Connect(url, () => $"ann@{++number}");
        Assert.Equal("ann:1", await client.Hub.WhoAmI());

        await WaitFor(() => this.tokens.Seen.Contains("ann@2"));
        await WaitFor(() => client.Hub.WhoAmI().Result == "ann:2");
        // asked for before the old one ran out (when the test's polling noticed depends on how busy the machine is)
        Assert.True(this.tokens.FirstSeen["ann@2"] < this.tokens.Expiries["ann@1"]);
        await Task.Delay(this.tokens.Expiries["ann@1"].AddMilliseconds(300) - DateTimeOffset.UtcNow is { } left && left > TimeSpan.Zero ? left : TimeSpan.Zero, Token);
        Assert.Equal(HubClientStatus.Connected, client.Status);
    }


    [Theory]
    [InlineData("the same one")]
    [InlineData("none")]
    [InlineData("ben")]
    public async Task WithoutANewTokenTheConnectionEnds(string next)
    {
        var (_, url) = await this.Host();
        this.tokens.Expiries["ann"] = DateTimeOffset.UtcNow.AddSeconds(1);
        var asked = 0;
        var client = await this.Connect(url, () => asked++ == 0 || next == "the same one" ? "ann" : next == "none" ? null : next);
        var ended = new TaskCompletionSource<HubDisconnect>();
        client.Disconnected += (_, x) => ended.TrySetResult(x);

        Assert.Equal(HubDisconnectReason.SignInExpired, (await ended.Task.WaitAsync(TimeSpan.FromSeconds(10), Token)).Reason);
        Assert.True(asked >= 2);
    }


    [Fact]
    public async Task AUserWithNoIdIsNeverTakenForTheSameOne()
    {
        // both tokens are good, and neither says whose it is
        this.tokens.Expiries["anon@1"] = DateTimeOffset.UtcNow.AddSeconds(1);
        var (_, url) = await this.Host();
        var asked = 0;
        var client = await this.Connect(url, () => asked++ == 0 ? "anon@1" : "anon@2");
        var ended = new TaskCompletionSource<HubDisconnect>();
        client.Disconnected += (_, x) => ended.TrySetResult(x);

        Assert.Equal(HubDisconnectReason.SignInExpired, (await ended.Task.WaitAsync(TimeSpan.FromSeconds(10), Token)).Reason);
        Assert.Contains("anon@2", this.tokens.Seen);

        // the app heard why when it got in, not only when it was dropped
        Assert.Single(this.log.Entries, x => x.Message.Contains("no name identifier, sub or name claim"));
    }


    [Theory]
    [InlineData("ann@later", true)]
    [InlineData("ben", false)]
    [InlineData("bad", false)]
    [InlineData(null, false)]
    public async Task ComingBackChecksTheTokenAgain(string? later, bool works)
    {
        var (_, url) = await this.Host();
        var relay = new DroppingRelay(url);
        this.relays.Add(relay);
        var token = "ann";
        var client = await this.Connect(relay.Url, () => token);
        token = later;
        relay.Drop();

        await WaitFor(() => client.Status == (works ? HubClientStatus.Connected : HubClientStatus.Disconnected) && (relay.Accepted > 1));
        if (works)
        {
            await WaitFor(() => client.Status == HubClientStatus.Connected);
            await WaitFor(() => this.tokens.Seen.Contains("ann@later"));
            await WaitFor(() =>
            {
                try
                {
                    return client.Hub.WhoAmI().Result == "ann:later";
                }
                catch (AggregateException)
                {
                    return false;
                }
            });
        }
    }


    [Fact]
    public void AJwtsExpiryIsReadFromItsClaim()
    {
        HubSignIn? signIn = new ClaimsPrincipal(new ClaimsIdentity([new("exp", "1800000000")], "x"));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1800000000), signIn!.Expires);
        signIn = new ClaimsPrincipal(new ClaimsIdentity([new("exp", "soon")], "x"));
        Assert.Null(signIn!.Expires);
        signIn = (ClaimsPrincipal?)null;
        Assert.Null(signIn);
    }


    [Fact]
    public void OneAuthenticatorForAServer()
        => Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddUniversalServer(s => s
            .Authenticate((_, _) => Task.FromResult<HubSignIn?>(null))
            .Authenticate((_, _) => Task.FromResult<HubSignIn?>(null))));


    // what the docs show: a ClaimsPrincipal is enough
    [Fact]
    public async Task AFunctionReturningAPrincipalWillDo()
    {
        await using var host = new ServiceCollection()
            .AddUniversalServer(s => s.HttpServer(_ => { }).AddHub<WhoHub>("who", h => h.UseHttp()).Authenticate(async (token, ct) =>
            {
                await Task.Yield();
                return token == "x" ? new ClaimsPrincipal(new ClaimsIdentity("Fake")) : null;
            }))
            .BuildServiceProvider();
        var authenticator = host.GetRequiredService<IHubAuthenticator>();
        Assert.NotNull(await authenticator.Authenticate("x", Token));
        Assert.Null(await authenticator.Authenticate("y", Token));
    }
}
