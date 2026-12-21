using System.Security.Cryptography;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;

namespace Shiny.UniversalHubs.Tests;

/// <summary>
/// Taking a connection back: the token alone, which anyone listening on a plain link has, isn't enough
/// </summary>
public class ResumeProofTests : IAsyncLifetime
{
    const string HubName = "aborting";

    readonly FakeMultipeerNetwork network = new();
    ServiceProvider host = null!;


    public async ValueTask InitializeAsync()
    {
        this.host = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IMultipeerLink>(this.network)
            .AddUniversalServer(s => s
                .Configure(o => o.LocalName = "TestHost")
                .Multipeer("proof-mc")
                .AddHub<AbortingHub>(HubName, h => h.UseMultipeer()))
            .BuildServiceProvider();
        await this.host.GetRequiredService<IUniversalHubHost>().Start();
    }


    public async ValueTask DisposeAsync() => await this.host.DisposeAsync();


    async Task<(Session Session, string Token)> Join(string? resumeKey)
    {
        var session = await Session.Open(this.network);
        session.Send(PeerProtocol.Encode(
            PeerMessageKind.Handshake, 1, HubName,
            new HubHandshake(PeerProtocol.Version, "Raw", null, null, true) { ResumeKey = resumeKey },
            PeerJsonContext.Default.HubHandshake
        ));
        var reply = (await session.Next()).Read(PeerJsonContext.Default.PeerHandshakeReply);
        Assert.True(reply.Accepted, reply.Reason);
        return (session, reply.ResumeToken!);
    }


    async Task<(Session Session, PeerMessage Answer)> Resume(string token)
    {
        var session = await Session.Open(this.network);
        session.Send(PeerProtocol.Encode(PeerMessageKind.Resume, 7, HubName, new PeerResume(token), PeerJsonContext.Default.PeerResume));
        return (session, await session.Next());
    }


    static async Task<bool> Prove(Session session, byte[] signature)
    {
        session.Send(PeerProtocol.Encode(PeerMessageKind.ResumeProof, 7, null, signature));
        return (await session.Next()).Read(PeerJsonContext.Default.PeerHandshakeReply).Accepted;
    }


    [Fact]
    public async Task TheKeysOwnerResumes()
    {
        var key = HubResumeKey.Create()!;
        var (_, token) = await this.Join(key.PublicKey);
        var (session, challenge) = await this.Resume(token);

        Assert.Equal(PeerMessageKind.ResumeChallenge, challenge.Kind);
        Assert.True(await Prove(session, key.Sign(challenge.Payload.Span, token)));
    }


    [Fact]
    public async Task AStolenTokenIsNoUse()
    {
        var key = HubResumeKey.Create()!;
        var (owner, token) = await this.Join(key.PublicKey);

        var (thief, challenge) = await this.Resume(token);
        Assert.False(await Prove(thief, HubResumeKey.Create()!.Sign(challenge.Payload.Span, token)));
        (thief, _) = await this.Resume(token);
        Assert.False(await Prove(thief, []));

        // and its owner never noticed
        owner.Send(PeerProtocol.Encode(PeerMessageKind.Ping, 9, null, []));
        Assert.Equal(PeerMessageKind.Pong, (await owner.Next()).Kind);
        Assert.Single(this.host.GetRequiredService<IHubContext<AbortingHub>>().ConnectedClients);
    }


    [Fact]
    public async Task ASignatureWorksOnce()
    {
        var key = HubResumeKey.Create()!;
        var (_, token) = await this.Join(key.PublicKey);
        var (session, challenge) = await this.Resume(token);
        var signature = key.Sign(challenge.Payload.Span, token);
        Assert.True(await Prove(session, signature));

        // overheard, and played again
        var (thief, next) = await this.Resume(token);
        Assert.Equal(PeerMessageKind.ResumeChallenge, next.Kind);
        Assert.NotEqual(challenge.Payload.ToArray(), next.Payload.ToArray());
        Assert.False(await Prove(thief, signature));
    }


    [Fact]
    public async Task ProofWithoutAChallengeIsIgnored()
    {
        var key = HubResumeKey.Create()!;
        var (_, token) = await this.Join(key.PublicKey);
        var thief = await Session.Open(this.network);
        thief.Send(PeerProtocol.Encode(PeerMessageKind.ResumeProof, 7, null, key.Sign(new byte[32], token)));

        // still nobody: a call is refused
        thief.Send(PeerProtocol.Encode(PeerMessageKind.Invoke, 8, "Anything", []));
        Assert.Equal(PeerMessageKind.Error, (await thief.Next()).Kind);
    }


    [Theory]
    [InlineData("")]
    [InlineData("not base64!")]
    [InlineData("AAAA")]
    public async Task AKeyThatCantBeReadIsntNoKey(string resumeKey)
    {
        var (_, token) = await this.Join(resumeKey);
        var (session, challenge) = await this.Resume(token);
        Assert.Equal(PeerMessageKind.ResumeChallenge, challenge.Kind);
        Assert.False(await Prove(session, new byte[64]));
    }


    [Fact]
    public async Task AnotherCurveIsRefused()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP521);
        var (_, token) = await this.Join(Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()));
        var (session, challenge) = await this.Resume(token);
        Assert.False(await Prove(session, key.SignData(HubResumeProof.ToSign(challenge.Payload.Span, token), HashAlgorithmName.SHA256)));
    }


    // a browser has no such keys
    [Fact]
    public async Task WithoutAKeyTheTokenIsEnough()
    {
        var (_, token) = await this.Join(null);
        var (_, reply) = await this.Resume(token);
        Assert.Equal(PeerMessageKind.HandshakeReply, reply.Kind);
        Assert.True(reply.Read(PeerJsonContext.Default.PeerHandshakeReply).Accepted);
    }


    sealed class Session : IPeerConnectionHandler
    {
        readonly Channel<PeerMessage> received = Channel.CreateUnbounded<PeerMessage>();
        IPeerConnection connection = null!;

        public static async Task<Session> Open(FakeMultipeerNetwork network)
        {
            var session = new Session();
            session.connection = await network.Connect(new FakePeer(network.Advertisements.Single().DisplayName), new MultipeerInvite(null), TimeSpan.FromSeconds(5), CancellationToken.None);
            session.connection.Start(session);
            return session;
        }

        public void Send(byte[] message) => this.connection.Send(message);
        public async Task<PeerMessage> Next() => await this.received.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        public void Received(ReadOnlyMemory<byte> message) => this.received.Writer.TryWrite(PeerProtocol.Decode(message));
        public void FileProgress(string name, double fraction) { }
        public void FileReceived(string name, string? path, Exception? error) { }
        public void Closed() => this.received.Writer.TryComplete();
    }
}
