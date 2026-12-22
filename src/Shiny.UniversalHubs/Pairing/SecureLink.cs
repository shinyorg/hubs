using System.Buffers.Binary;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs;

/// <summary>
/// Pairing, and the encrypted link after it, over any <see cref="IPeerConnection"/>. Everything travels as the payload of
/// <see cref="PeerMessageKind.Secure"/> messages, and the hub's session runs on a <see cref="WebSocketPeerConnection"/> inside
/// - so what is outside sees sizes and timing, and nothing else.
/// <code>
/// [0][text]    refused, and why - only before the link is up, and only good for telling the user
/// [1][bytes]   the next message, in this order:
///
/// client -> host   Noise 1
/// host -> client   Noise 2: a commitment to the host's random value, its name
/// client -> host   Noise 3: the client's random value, flags, its name
/// host -> client   sealed:  the host's random value, flags
/// both             sealed:  [1] the person confirmed the code, [0] didn't - only when the devices don't both know each other
/// both             sealed:  the hub's session
/// </code>
/// The code comes from the whole handshake and both random values. The host commits to its value before it sees the client's,
/// and the client sends its own before it sees the host's: someone in between has to settle on both of its handshakes before
/// it can know either code, so it gets one guess in a million, with two people looking.
/// </summary>
[UnsupportedOSPlatform("browser")]
internal sealed class SecureLink(IPeerConnection connection, HubPairingSide side, ILogger? logger) : IPeerConnectionHandler, IWebSocketFrames
{
    const byte Refused = 0;
    const byte Next = 1;
    const byte Knows = 1;
    const byte MayAsk = 2;
    const int RandomSize = 32;
    const int MaxNameLength = 64;
    // before the other side has proven anything: enough for the handshake and what an eager client sends right behind it
    const int MaxEarlyMessages = 16;
    const int MaxEarlySize = 64 * 1024;

    static readonly byte[] Prologue = Encoding.ASCII.GetBytes("shiny-hub-secure-1");
    static readonly byte[] CommitLabel = Encoding.ASCII.GetBytes("shiny-hub-commit-1");
    static readonly byte[] CodeLabel = Encoding.ASCII.GetBytes("shiny-hub-code-1");

    /// <summary>
    /// How long the other device gets for its part, while no person is asked
    /// </summary>
    internal static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(15);

    readonly Channel<byte[]> incoming = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    NoiseCipher? sending;
    NoiseCipher? receiving;
    volatile bool established;
    int early;


    /// <summary>
    /// The device at the other end, once the link is up
    /// </summary>
    public PairedDevice? Device { get; private set; }


    /// <summary>
    /// The client's side: pairs, or recognizes the host, and returns the encrypted connection. Closes
    /// <paramref name="connection"/> when it can't.
    /// </summary>
    /// <param name="mayAsk">Whether a person can be asked - not for a connection coming back on its own</param>
    /// <param name="asking">Told before a person is asked: it takes as long as it takes</param>
    public static async Task<IPeerConnection> Connect(IPeerConnection connection, HubPairingSide side, string name, bool mayAsk, Action? asking, ILogger? logger, CancellationToken cancellationToken)
    {
        var link = new SecureLink(connection, side, logger);
        connection.Start(link);
        return await link.Open(true, name, mayAsk, null, asking, cancellationToken).ConfigureAwait(false);
    }


    /// <summary>
    /// The host's side. What the client sent goes in through <see cref="Received"/>.
    /// </summary>
    public Task<IPeerConnection> Accept(string name, WebSocketFileLimits limits, CancellationToken cancellationToken)
        => this.Open(false, name, true, limits, null, cancellationToken);


    /// <summary>
    /// Tells a client this host can't make a secure link
    /// </summary>
    public static void Refuse(IPeerConnection connection, string reason)
        => connection.Send(new PeerSend(PeerMessageKind.Secure, 0, null, (byte[])[Refused, .. Encoding.UTF8.GetBytes(reason)]));


    async Task<IPeerConnection> Open(bool initiator, string name, bool mayAsk, WebSocketFileLimits? limits, Action? asking, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(StepTimeout);
        try
        {
            this.Device = await this.Handshake(initiator, Clean(side.Settings.DeviceName ?? name), mayAsk, asking, timeout).ConfigureAwait(false);
            this.established = true;

            var secured = new WebSocketPeerConnection(
                connection.RemoteName,
                this,
                logger,
                limits,
                connection.MaxMessageSize,
                isEncrypted: true
            );
            secured.SetDevice(this.Device);
            if (!side.Pairings.Track(this, this.Device.Id, this.Forgotten ?? secured.Dispose))
            {
                secured.Dispose();
                throw new HubPairingException("The device was forgotten");
            }
            return secured;
        }
        catch (Exception ex)
        {
            var failure = ex switch
            {
                HubPairingException => ex,
                CryptographicException => new HubPairingException("The other device's handshake didn't add up - it isn't the device it seems to be, or something in between changed it", ex),
                OperationCanceledException when !cancellationToken.IsCancellationRequested => new HubPairingException("Pairing took too long", ex),
                _ => ex
            };
            if (failure is HubPairingException)
                logger?.LogWarning(ex, "No secure link with {Peer}: {Reason}", connection.RemoteName, failure.Message);
            this.Drop(initiator ? null : failure as HubPairingException);
            if (ReferenceEquals(failure, ex))
                throw;
            throw failure;
        }
    }


    /// <summary>
    /// What to do when the device is forgotten, instead of closing the link
    /// </summary>
    public Action? Forgotten { get; set; }


    async Task<PairedDevice> Handshake(bool initiator, string name, bool mayAsk, Action? asking, CancellationTokenSource timeout)
    {
        var cancellationToken = timeout.Token;
        using var identity = await side.Pairings.GetIdentity(cancellationToken).ConfigureAwait(false);
        using var noise = new NoiseHandshake(initiator, identity, Prologue);
        var mine = RandomNumberGenerator.GetBytes(RandomSize);
        byte[] theirs;
        byte[] theirName;
        byte flags;
        PairedDevice? known;

        if (initiator)
        {
            this.Write(noise.Write([]));
            var second = noise.Read(await this.Read(cancellationToken).ConfigureAwait(false));
            Require(second.Length >= NoiseHandshake.HashSize);
            var commitment = second[..NoiseHandshake.HashSize];
            theirName = second[NoiseHandshake.HashSize..];

            known = await side.Pairings.Find(noise.RemoteIdentity!, cancellationToken).ConfigureAwait(false);
            mayAsk &= side.Settings.Asking.CurrentCount > 0;
            this.Write(noise.Write([.. mine, Flags(known, mayAsk), .. Encoding.UTF8.GetBytes(name)]));
            (this.sending, this.receiving) = noise.Split();

            var fourth = this.Unseal(await this.Read(cancellationToken).ConfigureAwait(false));
            Require(fourth.Length == RandomSize + 1);
            theirs = fourth[..RandomSize];
            flags = fourth[RandomSize];
            Require(CryptographicOperations.FixedTimeEquals(commitment, Commit(theirs)));
        }
        else
        {
            Require(noise.Read(await this.Read(cancellationToken).ConfigureAwait(false)).Length == 0);
            this.Write(noise.Write([.. Commit(mine), .. Encoding.UTF8.GetBytes(name)]));

            var third = noise.Read(await this.Read(cancellationToken).ConfigureAwait(false));
            Require(third.Length > RandomSize);
            theirs = third[..RandomSize];
            flags = third[RandomSize];
            theirName = third[(RandomSize + 1)..];
            known = await side.Pairings.Find(noise.RemoteIdentity!, cancellationToken).ConfigureAwait(false);
            (this.sending, this.receiving) = noise.Split();

            mayAsk = side.Settings.Asking.CurrentCount > 0;
            this.Write(this.Sealed([.. mine, Flags(known, mayAsk)]));
        }

        // both have to know: one that was forgotten by the other is a stranger to it
        if (known != null && (flags & Knows) != 0)
            return known;

        if (!mayAsk)
            throw new HubPairingException(side.Settings.Asking.CurrentCount == 0 ? "This device is busy pairing with another" : "The devices aren't paired");
        if ((flags & MayAsk) == 0)
            throw new HubPairingException("The other device can't pair right now");

        asking?.Invoke();
        timeout.CancelAfter(side.Settings.Timeout);
        var code = Code(noise.Hash, initiator ? mine : theirs, initiator ? theirs : mine);
        var theirDeviceName = Clean(Encoding.UTF8.GetString(theirName));
        await this.Agree(theirDeviceName, code, cancellationToken).ConfigureAwait(false);
        return await side.Pairings.Add(noise.RemoteIdentity!, theirDeviceName, cancellationToken).ConfigureAwait(false);
    }


    /// <summary>
    /// Both people say the codes match, or this throws
    /// </summary>
    async Task Agree(string device, string code, CancellationToken cancellationToken)
    {
        using var question = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var answer = this.Ask(device, code, question.Token);
        var verdict = this.ReadVerdict(cancellationToken);
        try
        {
            // the other person may say no first, or their device go: nobody needs this one's answer then
            if (await Task.WhenAny(answer, verdict).ConfigureAwait(false) == verdict)
                Confirmed(await verdict.ConfigureAwait(false));

            var agreed = await answer.WaitAsync(cancellationToken).ConfigureAwait(false);
            // the question ended because nobody answered in time: that is what failed (Open says so), not this person
            cancellationToken.ThrowIfCancellationRequested();
            if (agreed)
            {
                this.Write(this.Sealed([1]));
            }
            else
            {
                // the other device may have gone already: this device's no is the reason either way
                try
                {
                    this.Write(this.Sealed([0]));
                }
                catch (Exception ex)
                {
                    logger?.LogDebug(ex, "Could not tell {Peer} the code wasn't confirmed", connection.RemoteName);
                }
                throw new HubPairingException("The code wasn't confirmed on this device");
            }
            Confirmed(await verdict.ConfigureAwait(false));
        }
        finally
        {
            question.Cancel();
            // whichever is left over has nobody waiting for it
            _ = verdict.ContinueWith(x => _ = x.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
    }


    static void Confirmed(bool verdict)
    {
        if (!verdict)
            throw new HubPairingException("The code wasn't confirmed on the other device");
    }


    async Task<bool> ReadVerdict(CancellationToken cancellationToken)
        => this.Unseal(await this.Read(cancellationToken).ConfigureAwait(false)) is [1];


    // never throws. Holds the question's place until the app has let it go, whatever became of the pairing
    async Task<bool> Ask(string device, string code, CancellationToken cancellationToken)
    {
        if (!side.Settings.Asking.Wait(0, CancellationToken.None))
            return false;

        try
        {
            await Task.Yield();
            return await side.Settings.Confirm!(device, code, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!cancellationToken.IsCancellationRequested)
                logger?.LogError(ex, "Asking about the pairing code failed");
            return false;
        }
        finally
        {
            side.Settings.Asking.Release();
        }
    }


    static byte Flags(PairedDevice? known, bool mayAsk) => (byte)((known == null ? 0 : Knows) | (mayAsk ? MayAsk : 0));

    static byte[] Commit(byte[] value) => SHA256.HashData([.. CommitLabel, .. value]);

    /// <param name="hash">What was said in the handshake</param>
    internal static string Code(byte[] hash, byte[] client, byte[] host)
    {
        var bytes = HKDF.DeriveKey(HashAlgorithmName.SHA256, [.. client, .. host], 8, hash, CodeLabel);
        return (BinaryPrimitives.ReadUInt64BigEndian(bytes) % 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
    }

    // it goes on a screen, in a question: no line breaks or invisible characters to make it say something else
    internal static string Clean(string name)
    {
        var text = new String(name.Where(x => !Char.IsControl(x) && Char.GetUnicodeCategory(x) is not (System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator)).Take(MaxNameLength).ToArray()).Trim();
        return text.Length == 0 ? "Unnamed device" : text;
    }

    static void Require(bool condition)
    {
        if (!condition)
            throw new CryptographicException("Unexpected handshake message");
    }


    // ---- messages ----

    void Write(byte[] message) => connection.Send(new PeerSend(PeerMessageKind.Secure, 0, null, (byte[])[Next, .. message]));

    byte[] Sealed(ReadOnlySpan<byte> text) => this.sending!.Seal(text);

    byte[] Unseal(ReadOnlySpan<byte> data) => this.receiving!.Open(data);


    async ValueTask<byte[]> Read(CancellationToken cancellationToken)
    {
        byte[] message;
        try
        {
            message = await this.incoming.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            throw new HubDisconnectedException("The link closed before it was secure");
        }

        if (message[0] == Next)
            return message[1..];
        throw new HubPairingException(this.sending == null
            ? "Host refused: " + Clean(Encoding.UTF8.GetString(message.AsSpan(1, Math.Min(message.Length - 1, 256))))
            : "The other device gave up on the secure link");
    }


    /// <summary>
    /// Ends it: whoever waits here hears the link has gone, and the other side why, if it can be told
    /// </summary>
    void Drop(HubPairingException? reason)
    {
        try
        {
            if (reason != null)
                Refuse(connection, "It couldn't make a secure link with this device");
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "Could not tell {Peer} why it was refused", connection.RemoteName);
        }
        this.Closed();
        connection.Dispose();
    }


    /// <summary>
    /// Another message of the other side, as it arrived
    /// </summary>
    public void ReceivedSecure(ReadOnlySpan<byte> payload)
    {
        var fits = payload.Length > 0
            && (this.established || (payload.Length <= MaxEarlySize && Interlocked.Increment(ref this.early) <= MaxEarlyMessages));
        if (fits)
        {
            this.incoming.Writer.TryWrite(payload.ToArray());
        }
        else
        {
            logger?.LogWarning("Dropping {Peer}: not a secure link's message", connection.RemoteName);
            this.Closed();
            connection.Dispose();
        }
    }


    // ---- the client's connection reports here ----

    void IPeerConnectionHandler.Received(ReadOnlyMemory<byte> message)
    {
        var secure = false;
        try
        {
            var read = PeerProtocol.Decode(message);
            secure = read.Kind == PeerMessageKind.Secure;
            if (secure)
                this.ReceivedSecure(read.Payload.Span);
        }
        catch (HubException ex)
        {
            logger?.LogDebug(ex, "Unreadable message from {Peer}", connection.RemoteName);
        }

        // nothing else belongs on this link: whoever sent it isn't the other end of it
        if (!secure)
        {
            logger?.LogWarning("Dropping {Peer}: something on the secure link wasn't", connection.RemoteName);
            this.Closed();
            connection.Dispose();
        }
    }

    void IPeerConnectionHandler.FileProgress(string name, double fraction) { }

    void IPeerConnectionHandler.FileReceived(string name, string? path, Exception? error)
    {
        // files travel inside
        if (path != null)
            File.Delete(path);
    }

    public void Closed()
    {
        this.incoming.Writer.TryComplete();
        side.Pairings.Untrack(this);
    }


    // ---- the session inside sends and receives here, one at a time each way ----

    async ValueTask IWebSocketFrames.Send(ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
    {
        var payload = new byte[1 + message.Length + NoiseCipher.TagSize];
        payload[0] = Next;
        this.sending!.Seal(message.Span, payload.AsSpan(1));
        connection.Send(new PeerSend(PeerMessageKind.Secure, 0, null, payload));
        // the session inside decides what goes next, so as little as possible waits out here
        await connection.WaitForRoom(cancellationToken).ConfigureAwait(false);
    }


    async ValueTask<byte[]?> IWebSocketFrames.Receive(CancellationToken cancellationToken)
    {
        if (!await this.incoming.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false) || !this.incoming.Reader.TryRead(out var message))
            return null;

        try
        {
            Require(message[0] == Next);
            return this.Unseal(message.AsSpan(1));
        }
        catch (CryptographicException ex)
        {
            logger?.LogWarning(ex, "Dropping {Peer}: a message on the secure link was changed, repeated or missing", connection.RemoteName);
            return null;
        }
    }


    ValueTask IWebSocketFrames.Close(CancellationToken cancellationToken)
    {
        this.Closed();
        connection.Dispose();
        return ValueTask.CompletedTask;
    }
}
