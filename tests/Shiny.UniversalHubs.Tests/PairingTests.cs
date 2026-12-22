using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs.Tests;

sealed class MemoryKeys : IHubKeyStore
{
    readonly ConcurrentDictionary<string, byte[]> values = new();

    public ValueTask<byte[]?> Load(string name, CancellationToken cancellationToken) => new(this.values.GetValueOrDefault(name));

    public ValueTask Save(string name, byte[] value, CancellationToken cancellationToken)
    {
        this.values[name] = value;
        return ValueTask.CompletedTask;
    }
}


/// <summary>
/// The handshake on its own
/// </summary>
public class NoiseTests
{
    static readonly byte[] Prologue = [1, 2, 3];
    static ECDiffieHellman Key() => ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);


    [Fact]
    public void BothSidesEndUpWithEachOther()
    {
        using var clientKey = Key();
        using var hostKey = Key();
        using var client = new NoiseHandshake(true, clientKey, Prologue);
        using var host = new NoiseHandshake(false, hostKey, Prologue);

        Assert.Equal([], host.Read(client.Write([])));
        Assert.Equal([7], client.Read(host.Write([7])));
        Assert.Equal([8, 9], host.Read(client.Write([8, 9])));

        Assert.Equal(NoiseHandshake.Export(hostKey), client.RemoteIdentity);
        Assert.Equal(NoiseHandshake.Export(clientKey), host.RemoteIdentity);
        Assert.Equal(client.Hash, host.Hash);

        var (toHost, fromHost) = client.Split();
        var (toClient, fromClient) = host.Split();
        for (byte i = 0; i < 5; i++)
        {
            Assert.Equal([i], fromClient.Open(toHost.Seal([i])));
            Assert.Equal([i, i], fromHost.Open(toClient.Seal([i, i])));
        }
        Assert.NotEqual(toHost.Seal([1]), toClient.Seal([1]));
    }


    [Fact]
    public void AnyChangedByteEndsTheHandshake()
    {
        using var clientKey = Key();
        using var hostKey = Key();
        // the first message is only found out at the next: nothing is keyed before it
        for (var step = 0; step < 3; step++)
        {
            for (var at = 0; ; at += 13)
            {
                using var client = new NoiseHandshake(true, clientKey, Prologue);
                using var host = new NoiseHandshake(false, hostKey, Prologue);
                byte[] Change(byte[] message, int when)
                {
                    if (when == step)
                        message[at] ^= 1;
                    return message;
                }

                byte[] first = client.Write([]);
                if (step == 0 && at >= first.Length)
                    break;

                var length = 0;
                Assert.ThrowsAny<CryptographicException>(() =>
                {
                    host.Read(Change(first, 0));
                    var second = host.Write([1, 2, 3]);
                    length = second.Length;
                    client.Read(at < length || step != 1 ? Change(second, 1) : throw new CryptographicException());
                    var third = client.Write([4]);
                    length = third.Length;
                    host.Read(at < length || step != 2 ? Change(third, 2) : throw new CryptographicException());
                });
                if (step > 0 && at >= length)
                    break;
            }
        }
    }


    [Fact]
    public void ADifferentPrologueDoesntMatch()
    {
        using var clientKey = Key();
        using var hostKey = Key();
        using var client = new NoiseHandshake(true, clientKey, Prologue);
        using var host = new NoiseHandshake(false, hostKey, [9]);
        host.Read(client.Write([]));
        Assert.ThrowsAny<CryptographicException>(() => client.Read(host.Write([])));
    }


    [Fact]
    public void MessagesOnlyGoInTurn()
    {
        using var key = Key();
        using var client = new NoiseHandshake(true, key, Prologue);
        using var host = new NoiseHandshake(false, key, Prologue);
        Assert.Throws<CryptographicException>(() => host.Write([]));
        Assert.Throws<CryptographicException>(() => client.Read(new byte[65]));
        Assert.Throws<CryptographicException>(() => client.Split());
        client.Write([]);
        Assert.Throws<CryptographicException>(() => client.Write([]));
    }


    [Fact]
    public void OnlyPointsOnTheCurveAreKeys()
    {
        using var key = Key();
        var good = NoiseHandshake.Export(key);
        NoiseHandshake.Import(good).Dispose();

        byte[] offCurve = [.. good[..64], (byte)(good[64] ^ 1)];
        byte[] zero = [4, .. new byte[64]];
        // x + p is the same point, written as no honest peer writes it
        byte[] large = [4, .. Enumerable.Repeat((byte)0xFF, 64)];
        foreach (var bad in new[] { offCurve, zero, large, good[1..], [2, .. good[1..]], [], [.. good, 0] })
            Assert.ThrowsAny<CryptographicException>(() => NoiseHandshake.Import(bad));
    }


    [Fact]
    public void ACipherTakesEachMessageOnceAndInOrder()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var sending = new NoiseCipher(key.ToArray());
        NoiseCipher Receiving() => new(key.ToArray());
        var first = sending.Seal([1]);
        var second = sending.Seal([2]);

        Assert.ThrowsAny<CryptographicException>(() => Receiving().Open(second));
        var receiving = Receiving();
        Assert.Equal([1], receiving.Open(first));
        Assert.ThrowsAny<CryptographicException>(() => receiving.Open(first));
        Assert.Equal([2], receiving.Open(second));
        Assert.ThrowsAny<CryptographicException>(() => receiving.Open([]));
        Assert.ThrowsAny<CryptographicException>(() => Receiving().Open(first, [1]));
    }


    [Fact]
    public void KeysAreReplacedOnBothSidesAtOnce()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var sending = new NoiseCipher(key.ToArray());
        var receiving = new NoiseCipher(key.ToArray());
        for (ulong i = 0; i < NoiseCipher.RekeyAfter - 1; i++)
        {
            sending.Seal([]);
        }
        // only the count matters to the other side: bring it there the same way
        for (ulong i = 0; i < NoiseCipher.RekeyAfter - 1; i++)
            receiving.Seal([]);
        for (byte i = 0; i < 3; i++)
            Assert.Equal([i], receiving.Open(sending.Seal([i])));
    }
}


/// <summary>
/// Pairing between a real host and client, with someone in between who can read and change everything
/// </summary>
public class PairingTests : IAsyncLifetime
{
    static PairingTests() => Json.AddContext(TestJsonContext.Default);
    static CancellationToken Token => TestContext.Current.CancellationToken;
    static readonly HubConnectOptions AsTester = new("Tester");

    readonly FakeMultipeerNetwork network = new();
    readonly LogSink log = new();
    readonly List<ServiceProvider> containers = new();
    readonly ConcurrentQueue<(string Side, string Device, string Code)> asked = new();
    Func<string, CancellationToken, Task<bool>> answer = (_, _) => Task.FromResult(true);

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var container in Enumerable.Reverse(this.containers))
            await container.DisposeAsync();
    }


    void Pairing(HubPairingBuilder p, string side) => p
        .Timeout(TimeSpan.FromSeconds(3))
        .Confirm((device, code, ct) =>
        {
            this.asked.Enqueue((side, device, code));
            return this.answer(side, ct);
        });


    async Task<ServiceProvider> Host(bool pairs = true, bool requires = true, Action<UniversalServerBuilder>? configure = null)
    {
        var host = new ServiceCollection()
            .AddLogging(x => x.AddProvider(this.log).SetMinimumLevel(LogLevel.Trace))
            .AddSingleton<IMultipeerLink>(this.network)
            .AddSingleton<IHubKeyStore>(new MemoryKeys())
            .AddUniversalServer(s =>
            {
                s.Configure(o =>
                {
                    o.LocalName = "Den Mac";
                    o.ResumeWindow = TimeSpan.FromSeconds(20);
                }).Multipeer("pair-mc");
                if (pairs)
                    s.Pairing(p => this.Pairing(p, "host"));
                s.AddHub<WhoHub>("who", h =>
                {
                    h.UseMultipeer();
                    if (requires)
                        h.RequirePairing();
                });
                configure?.Invoke(s);
            })
            .BuildServiceProvider();
        this.containers.Add(host);
        await host.GetRequiredService<IUniversalHubHost>().Start(Token);
        return host;
    }


    ServiceProvider Client(bool pairs = true, Action<UniversalHubClientOptions>? configure = null, IHubKeyStore? keys = null)
    {
        var client = new ServiceCollection()
            .AddLogging(x => x.AddProvider(this.log).SetMinimumLevel(LogLevel.Trace))
            .AddSingleton<IMultipeerLink>(this.network)
            .AddSingleton(keys ?? new MemoryKeys())
            .AddUniversalHubClient<IWhoHub>("who", o =>
            {
                o.UseMultipeer("pair-mc");
                if (pairs)
                    o.Pairing(p => this.Pairing(p, "client"));
                configure?.Invoke(o);
            })
            .BuildServiceProvider();
        this.containers.Add(client);
        return client;
    }


    static async Task<IUniversalHubClient<IWhoHub>> Connect(ServiceProvider services)
    {
        var client = services.GetRequiredService<IUniversalHubClient<IWhoHub>>();
        var found = new TaskCompletionSource<HubHostInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (client.DiscoverAll().Subscribe(x => found.TrySetResult(x)))
            await client.Connect(await found.Task.WaitAsync(TimeSpan.FromSeconds(5), Token), AsTester, Token);
        return client;
    }


    static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
            await Task.Delay(20, Token);
        Assert.True(condition(), "condition not met in time");
    }


    static async Task<string> WhoAmI(IUniversalHubClient<IWhoHub> client) => (await client.Hub.WhoAmI().WaitAsync(TimeSpan.FromSeconds(5), Token))!;


    [Fact]
    public async Task APairedClientsMessagesAreCountedOnce()
    {
        await this.Host();
        var client = await Connect(this.Client());
        await WhoAmI(client);

        var arrived = 0;
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, x) =>
        {
            if (instrument.Name == "shiny.hubs.io")
                x.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            var all = tags.ToArray();
            if (all.Contains(new("direction", "in")) && all.Contains(new("hub", nameof(WhoHub))))
                Interlocked.Increment(ref arrived);
        });
        listener.Start();

        await WhoAmI(client);
        await WhoAmI(client);
        Assert.Equal(2, Volatile.Read(ref arrived));
    }


    [Fact]
    public async Task TwoDevicesPairOnceAndThenKnowEachOther()
    {
        var host = await this.Host();
        var services = this.Client();
        var client = await Connect(services);

        // the same code on both, each with the other's name
        Assert.Equal(2, this.asked.Count);
        Assert.Single(this.asked.Select(x => x.Code).Distinct());
        Assert.Matches("^[0-9]{6}$", this.asked.First().Code);
        Assert.Equal("Den Mac", this.asked.Single(x => x.Side == "client").Device);
        Assert.Equal("Tester", this.asked.Single(x => x.Side == "host").Device);

        // the hub knows it by what it proved
        var (hostSide, clientSide) = (host.GetRequiredService<IHubPairings>(), services.GetRequiredService<IHubPairings>());
        var clientId = await clientSide.GetId(Token);
        Assert.Equal(clientId + ":", await WhoAmI(client));
        Assert.Equal((clientId, "Tester"), ((await hostSide.GetAll(Token)).Single().Id, (await hostSide.GetAll(Token)).Single().Name));
        Assert.Equal((await hostSide.GetId(Token), "Den Mac"), ((await clientSide.GetAll(Token)).Single().Id, (await clientSide.GetAll(Token)).Single().Name));
        var connection = Assert.Single(host.GetRequiredService<IHubContext<WhoHub>>().ConnectedClients);
        Assert.Equal("Tester", connection.User!.Identity!.Name);

        await client.Disconnect();
        await Connect(services);
        Assert.Equal(2, this.asked.Count);
    }


    [Fact]
    public async Task NothingReadableLeavesTheDevice()
    {
        var sent = new ConcurrentQueue<byte[]>();
        this.network.Opening = (client, host) =>
        {
            foreach (var end in new[] { client, host })
            {
                end.InBetween = x =>
                {
                    sent.Enqueue(x);
                    return x;
                };
            }
        };
        await this.Host();
        var client = await Connect(this.Client(configure: o => o.AccessToken(_ => Task.FromResult<string?>("very-secret-token"))));
        var told = new TaskCompletionSource<string>();
        client.Hub.Told += told.SetResult;
        await client.Hub.Tell((await WhoAmI(client)).TrimEnd(':'), "a-secret-push");
        Assert.Equal("a-secret-push", await told.Task.WaitAsync(TimeSpan.FromSeconds(5), Token));

        Assert.True(sent.Count > 8);
        foreach (var message in sent)
        {
            Assert.Equal(PeerMessageKind.Secure, PeerProtocol.Decode(message).Kind);
            var text = Encoding.Latin1.GetString(message);
            foreach (var secret in new[] { "secret", "Tell", "WhoAmI", "Tester", "Den Mac", "protocol", "who" })
                Assert.DoesNotContain(secret, text);
        }
    }


    [Theory]
    [InlineData("host")]
    [InlineData("client")]
    public async Task EitherPersonCanSayNo(string who)
    {
        var host = await this.Host();
        var services = this.Client();
        // the other one hasn't answered yet: its question is taken away
        var withdrawn = new TaskCompletionSource();
        this.answer = async (side, ct) =>
        {
            if (side == who)
                return false;

            await using var _ = ct.Register(withdrawn.SetResult);
            await withdrawn.Task;
            return true;
        };
        await Assert.ThrowsAsync<HubPairingException>(() => Connect(services));
        await withdrawn.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);

        Assert.Empty(await host.GetRequiredService<IHubPairings>().GetAll(Token));
        Assert.Empty(await services.GetRequiredService<IHubPairings>().GetAll(Token));
        Assert.Empty(host.GetRequiredService<IHubContext<WhoHub>>().ConnectedClients);
    }


    [Fact]
    public async Task NobodyAnswering()
    {
        var host = await this.Host();
        this.answer = async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return true;
        };
        await Assert.ThrowsAsync<HubPairingException>(() => Connect(this.Client()));

        // the question is gone, so the next device can pair - once the app has let it go, which can be a moment after
        this.answer = (_, _) => Task.FromResult(true);
        await WaitFor(() => this.network.Sessions.Count == 1 && host.GetRequiredService<HubPairingSettings>().Asking.CurrentCount == 1);
        await Connect(this.Client());
    }


    // this device's own question ran out of time: that is the reason, not a person saying no - nor the link the host closed
    [Fact]
    public async Task AQuestionNobodyAnsweredInTimeSaysSo()
    {
        await this.Host();
        var client = this.Client(pairs: false, configure: o => o.Pairing(p => p
            .Timeout(TimeSpan.FromSeconds(1))
            .Confirm(async (_, _, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return true;
            })));
        this.answer = async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return true;
        };

        var error = await Assert.ThrowsAsync<HubPairingException>(() => Connect(client));
        Assert.Equal("Pairing took too long", error.Message);
    }


    [Fact]
    public async Task OneQuestionAtATime()
    {
        await this.Host();
        var release = new TaskCompletionSource<bool>();
        this.answer = (side, _) => side == "host" ? release.Task : Task.FromResult(true);
        var first = Connect(this.Client());
        await WaitFor(() => this.asked.Any(x => x.Side == "host"));

        await Assert.ThrowsAsync<HubPairingException>(() => Connect(this.Client()));
        Assert.Single(this.asked, x => x.Side == "host");
        release.SetResult(true);
        await first;
    }


    [Fact]
    public async Task AClientThatDoesntPairIsRefused()
    {
        var host = await this.Host();
        var error = await Assert.ThrowsAnyAsync<HubException>(() => Connect(this.Client(pairs: false)));
        Assert.Contains("only takes paired devices", error.Message);
        Assert.Empty(host.GetRequiredService<IHubContext<WhoHub>>().ConnectedClients);
        Assert.Empty(this.asked);
    }


    [Fact]
    public async Task AnOpenHubTakesBoth()
    {
        await this.Host(requires: false);
        Assert.Null(await (await Connect(this.Client(pairs: false))).Hub.WhoAmI());
        Assert.NotNull(await (await Connect(this.Client())).Hub.WhoAmI());
    }


    // a host that can't, or someone pretending it can't: either way the client says nothing more
    [Fact]
    public async Task AClientThatPairsNeverFallsBack()
    {
        await this.Host(pairs: false, requires: false);
        var sent = new ConcurrentQueue<PeerMessageKind>();
        this.network.Opening = (client, _) => client.InBetween = x =>
        {
            sent.Enqueue(PeerProtocol.Decode(x).Kind);
            return x;
        };
        var error = await Assert.ThrowsAsync<HubPairingException>(() => Connect(this.Client()));
        Assert.Contains("doesn't pair", error.Message);
        Assert.Equal([PeerMessageKind.Secure], sent.Distinct());
    }


    // two handshakes of its own, one with each: all it is missing is that both people see one code
    [Fact]
    public async Task SomeoneInBetweenCantShowBothTheSameCode()
    {
        var codes = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            using var victimKeys = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var (clientEnd, middleHost) = Wire();
            var (middleClient, hostEnd) = Wire();
            HubPairingSide Side(string who) => new(HubPairingBuilder.Build(p => this.Pairing(p, who)), new HubPairings(new MemoryKeys(), null));

            this.asked.Clear();
            this.answer = (side, _) => Task.FromResult(side.StartsWith("middle"));
            var client = SecureLink.Connect(clientEnd, Side("client"), "Phone", true, null, null, Token);
            var forged = Accept(middleHost, Side("middle1"), "Den Mac");
            var passed = SecureLink.Connect(middleClient, Side("middle2"), "Phone", true, null, null, Token);
            var host = Accept(hostEnd, Side("host"), "Den Mac");
            foreach (var end in new Task[] { client, forged, passed, host })
                await Assert.ThrowsAnyAsync<HubException>(() => end);

            // the names are right, and only the code gives it away
            Assert.Equal("Den Mac", this.asked.Single(x => x.Side == "client").Device);
            codes.Add(this.asked.Single(x => x.Side == "client").Code);
            codes.Add(this.asked.Single(x => x.Side == "host").Code);
        }
        // one pair could match by chance, once in a million
        Assert.True(codes.Distinct().Count() >= 5, String.Join(",", codes));
    }


    static (FakeMultipeerConnection Client, FakeMultipeerConnection Host) Wire()
    {
        var (client, host) = (new FakeMultipeerConnection("host"), new FakeMultipeerConnection("client"));
        (client.Other, host.Other) = (host, client);
        return (client, host);
    }


    static Task<IPeerConnection> Accept(IPeerConnection connection, HubPairingSide side, string name)
    {
        var link = new SecureLink(connection, side, null);
        connection.Start(link);
        return link.Accept(name, WebSocketFileLimits.Default, Token);
    }


    // each message of the handshake and the first after it, each way
    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    public async Task AChangedMessageEndsIt(bool fromClient, int which)
    {
        var host = await this.Host();
        this.network.Opening = (client, server) =>
        {
            var count = 0;
            (fromClient ? client : server).InBetween = x =>
            {
                if (count++ == which)
                    x[^1] ^= 1;
                return x;
            };
        };
        var services = this.Client();
        await Assert.ThrowsAnyAsync<HubException>(() => Connect(services));
        await WaitFor(() => !host.GetRequiredService<IHubContext<WhoHub>>().ConnectedClients.Any());

        // whoever got it knows nobody new. The last one is a person's yes: its sender has the other's by then, and may
        // rightly remember a device both people confirmed.
        var (receiver, sender) = fromClient ? (host, services) : (services, host);
        Assert.Empty(await receiver.GetRequiredService<IHubPairings>().GetAll(Token));
        if (which < 2)
            Assert.Empty(await sender.GetRequiredService<IHubPairings>().GetAll(Token));
    }


    // once it is up: a message changed, sent twice, left out, or never sealed at all
    [Theory]
    [InlineData("changed")]
    [InlineData("repeated")]
    [InlineData("missing")]
    [InlineData("open")]
    public async Task AnythingOffOnTheLinkDropsIt(string what)
    {
        await this.Host(configure: s => s.Configure(o => o.ResumeWindow = TimeSpan.Zero));
        var client = await Connect(this.Client());
        await WhoAmI(client);
        var wire = this.network.Sessions[^1].Client;
        wire.InBetween = x =>
        {
            wire.InBetween = null;
            switch (what)
            {
                case "changed":
                    x[^3] ^= 4;
                    break;
                case "repeated":
                    wire.Inject(x);
                    break;
                case "missing":
                    return null;
                case "open":
                    wire.Inject(PeerProtocol.Encode(PeerMessageKind.Invoke, 99, "WhoAmI", []));
                    break;
            }
            return x;
        };
        try
        {
            await client.Hub.WhoAmI().WaitAsync(TimeSpan.FromSeconds(1), Token);
        }
        catch (Exception ex) when (ex is HubException or TimeoutException)
        {
        }
        // a message left out shows when the next arrives
        if (what == "missing" && client.Status == HubClientStatus.Connected)
            await Assert.ThrowsAnyAsync<Exception>(() => client.Hub.WhoAmI().WaitAsync(TimeSpan.FromSeconds(3), Token));
        await WaitFor(() => client.Status == HubClientStatus.Disconnected);
    }


    [Fact]
    public async Task ADroppedClientComesBackWithoutAsking()
    {
        await this.Host();
        var client = await Connect(this.Client());
        var reconnected = new TaskCompletionSource();
        client.StatusChanged += (_, x) =>
        {
            if (x.Status == HubClientStatus.Connected)
                reconnected.TrySetResult();
        };
        this.network.Sessions[^1].Client.Drop();
        await reconnected.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await WhoAmI(client);
        Assert.Equal(2, this.asked.Count);
        Assert.Equal(2, this.network.Sessions.Count);
    }


    [Fact]
    public async Task AForgottenDeviceIsDisconnectedAndHasToPairAgain()
    {
        var host = await this.Host();
        var services = this.Client();
        var client = await Connect(services);
        var pairings = host.GetRequiredService<IHubPairings>();

        Assert.False(await pairings.Forget("someone else", Token));
        Assert.True(await pairings.Forget(await services.GetRequiredService<IHubPairings>().GetId(Token), Token));
        await WaitFor(() => client.Status == HubClientStatus.Disconnected);
        Assert.Empty(await pairings.GetAll(Token));

        // the client still knows the host, and that isn't enough
        Assert.Equal(2, this.asked.Count);
        await Connect(services);
        Assert.Equal(4, this.asked.Count);
    }


    [Fact]
    public async Task AHostForgottenByItsClientIsLeft()
    {
        await this.Host();
        var services = this.Client();
        var client = await Connect(services);
        var pairings = services.GetRequiredService<IHubPairings>();
        Assert.True(await pairings.Forget((await pairings.GetAll(Token)).Single().Id, Token));
        await WaitFor(() => client.Status == HubClientStatus.Disconnected);
        Assert.Equal(2, this.asked.Count);
    }


    // with the token itself, which only its own device has any use for - even without a key to sign with
    [Fact]
    public async Task AnotherDeviceCantTakeAPairedConnection()
    {
        await this.Host(requires: false);
        var (mine, other) = (new MemoryKeys(), new MemoryKeys());
        var (first, replies) = await this.Raw(mine);
        first.Send(PeerProtocol.Encode(PeerMessageKind.Handshake, 1, "who", new HubHandshake(PeerProtocol.Version, "Raw", null, null, true), PeerJsonContext.Default.HubHandshake));
        var joined = (await replies.Reader.ReadAsync(Token)).Read(PeerJsonContext.Default.PeerHandshakeReply);
        Assert.True(joined.Accepted, joined.Reason);

        Assert.False(await this.Resume(other, joined.ResumeToken!));
        Assert.False(await this.Resume(null, joined.ResumeToken!));
        Assert.True(await this.Resume(mine, joined.ResumeToken!));
    }

    async Task<bool> Resume(MemoryKeys? keys, string token)
    {
        var (link, replies) = await this.Raw(keys);
        link.Send(PeerProtocol.Encode(PeerMessageKind.Resume, 1, "who", new PeerResume(token), PeerJsonContext.Default.PeerResume));
        return (await replies.Reader.ReadAsync(Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), Token)).Read(PeerJsonContext.Default.PeerHandshakeReply).Accepted;
    }

    async Task<(IPeerConnection Link, System.Threading.Channels.Channel<PeerMessage> Replies)> Raw(MemoryKeys? keys)
    {
        var link = await this.network.Connect(new FakePeer("Den Mac"), new MultipeerInvite(MultipeerProtocol.EncodeInvitation("who", null), null), TimeSpan.FromSeconds(5), Token);
        if (keys != null)
            link = await SecureLink.Connect(link, new HubPairingSide(HubPairingBuilder.Build(p => this.Pairing(p, "raw")), new HubPairings(keys, null)), "Raw", true, null, null, Token);
        var replies = System.Threading.Channels.Channel.CreateUnbounded<PeerMessage>();
        link.Start(new Collector(replies));
        return (link, replies);
    }

    sealed class Collector(System.Threading.Channels.Channel<PeerMessage> answers) : IPeerConnectionHandler
    {
        public void Received(ReadOnlyMemory<byte> message) => answers.Writer.TryWrite(PeerProtocol.Decode(message));
        public void FileProgress(string name, double fraction) { }
        public void FileReceived(string name, string? path, Exception? error) { }
        public void Closed() => answers.Writer.TryComplete();
    }


    [Fact]
    public void MistakesShowAtRegistration()
    {
        Assert.Contains("server.Pairing", Assert.Throws<InvalidOperationException>(() => new ServiceCollection()
            .AddUniversalServer(s => s.Multipeer("x-mc").AddHub<WhoHub>("who", h => h.UseMultipeer().RequirePairing()))).Message);
        Assert.Contains("Confirm", Assert.Throws<InvalidOperationException>(() => new UniversalHubClientOptions().Pairing(_ => { })).Message);
    }


    [Fact]
    public async Task WithoutAKeyStoreItSaysSo()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new HubPairings(null, null).GetId(Token));
        Assert.Contains("IHubKeyStore", error.Message);
    }


    [Fact]
    public async Task KeyFilesLastAndAreTheirOwners()
    {
        var folder = Path.Combine(Path.GetTempPath(), "hub-keys-" + Guid.NewGuid().ToString("N"));
        try
        {
            var id = await new HubPairings(new HubKeyFiles(folder), null).GetId(Token);
            Assert.Equal(id, await new HubPairings(new HubKeyFiles(folder), null).GetId(Token));

            var file = Assert.Single(Directory.GetFiles(folder));
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));

            // a key that can't be read isn't a reason to become somebody else
            await File.WriteAllBytesAsync(file, [1, 2, 3], Token);
            await Assert.ThrowsAnyAsync<CryptographicException>(() => new HubPairings(new HubKeyFiles(folder), null).GetId(Token));
            await Assert.ThrowsAsync<ArgumentException>(async () => await new HubKeyFiles(folder).Load("../other", Token));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }


    [Fact]
    public async Task AMeshNodeKeepsItsKeyThereToo()
    {
        var keys = new MemoryKeys();
        using var first = await MeshIdentity.LoadOrCreate(keys, Token);
        using var again = await MeshIdentity.LoadOrCreate(keys, Token);
        Assert.Equal(first.NodeId, again.NodeId);
    }


    [Theory]
    [InlineData("Ann's Phone", "Ann's Phone")]
    [InlineData("a\nb\u202Ec\u200B", "abc")]
    [InlineData(" \t", "Unnamed device")]
    public void ANameIsOnlyAName(string sent, string shown) => Assert.Equal(shown, SecureLink.Clean(sent));
}
