using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Shiny.UniversalHubs.Protocol;

namespace Shiny.UniversalHubs;

/// <summary>
/// Carries one hub connection over a peer-link session (Multipeer, Nearby). When the session drops and the host holds the
/// connection, it opens a new session and resumes on it - same connection on the host, missed pushes replayed.
/// </summary>
internal sealed class PeerHubTransport : IHubConnectionTransport
{
    static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(10);
    static readonly TimeSpan MaxResumeDelay = TimeSpan.FromSeconds(2);

    readonly Func<CancellationToken, Task<IPeerConnection>>? reopen;
    readonly Func<CancellationToken, Task<int?>>? signalStrength;
    readonly CancellationTokenSource lifetime = new();
    readonly IHubConnectionTransportEvents events;
    readonly string characteristicUuid;
    readonly ILogger? logger;
    readonly object sendLock = new();
    readonly ConcurrentDictionary<uint, TaskCompletionSource<PeerMessage>> replies = new();
    readonly ConcurrentDictionary<uint, Channel<PeerMessage>> streams = new();
    readonly ConcurrentDictionary<uint, TaskCompletionSource<PeerMessage>> fileDone = new();
    readonly ConcurrentDictionary<uint, PendingDownload> downloads = new();
    // the host's calls this client is answering, by the host's id
    readonly ConcurrentDictionary<uint, CancellationTokenSource> hostCalls = new();
    PeerMediaChannel? media;
    HubDisconnect? hostDisconnect;
    IPeerConnection connection = null!;
    Link? current;
    string? resumeToken;
    int resumeWindowSeconds;
    int nextId;
    int mediaMaxPacketSize;
    bool files;
    bool ping;
    // the hub's names as the host numbered them, from its handshake reply
    IReadOnlyList<string>? names;
    // what the host said to compress from - null when it doesn't
    int? compressFrom;
    HubResumeKey? resumeKey;
    HubAccessToken? tokens;
    HubPairingSide? pairing;
    string pairingName = String.Empty;
    readonly Action? asking;
    volatile IReadOnlyDictionary<string, int> numbers = new Dictionary<string, int>();
    volatile bool leaving;
    volatile bool closed;
    volatile bool resuming;


    /// <param name="reopen">Opens a new session to the same host, for a resume - null when this transport can't</param>
    /// <param name="signalStrength">Reads the link's signal strength in dBm - null when the link has no radio to read</param>
    /// <param name="asking">Told when a person is about to be asked for a pairing code, which no connect timeout should cut short</param>
    public PeerHubTransport(
        string transport,
        IPeerConnection connection,
        IHubConnectionTransportEvents events,
        string characteristicUuid,
        ILogger? logger,
        Func<CancellationToken, Task<IPeerConnection>>? reopen = null,
        Func<CancellationToken, Task<int?>>? signalStrength = null,
        Action? asking = null
    )
    {
        this.signalStrength = signalStrength;
        this.Transport = transport;
        this.events = events;
        this.characteristicUuid = characteristicUuid;
        this.logger = logger;
        this.reopen = reopen;
        this.asking = asking;
        this.connection = connection;
    }


    /// <summary>
    /// Makes <paramref name="session"/> the one this connection talks over - anything an earlier session reports from now
    /// on is ignored
    /// </summary>
    // a session came out of Secure: for a client that pairs, the link inside
    volatile bool attached;

    void Attach(IPeerConnection session)
    {
        this.attached = true;
        var link = new Link(this, session);
        this.current = link;
        this.connection = session;
        session.Start(link);
    }


    public bool CanPair => true;


    /// <summary>
    /// The link to talk over: <paramref name="session"/>, or the secure one inside it for a client that pairs
    /// </summary>
    async Task<IPeerConnection> Secure(IPeerConnection session, bool mayAsk, CancellationToken cancellationToken)
    {
        if (this.pairing == null)
            return session;
        if (OperatingSystem.IsBrowser())
            throw new PlatformNotSupportedException("A browser can't pair");

        return await SecureLink.Connect(session, this.pairing, this.pairingName, mayAsk, this.asking, this.logger, cancellationToken).ConfigureAwait(false);
    }


    /// <summary>
    /// The transport's name, for logs
    /// </summary>
    public string Transport { get; }

    /// <summary>
    /// The host's id, from the handshake reply
    /// </summary>
    public string? HostId { get; private set; }


    public async Task<HandshakeAck> Handshake(HandshakeInfo info, CancellationToken cancellationToken)
    {
        this.pairing = info.Pairing;
        this.pairingName = info.Name ?? Environment.MachineName;
        this.Attach(await this.Secure(this.connection, true, cancellationToken).ConfigureAwait(false));

        if (info.Resumable && this.reopen != null)
            this.resumeKey = HubResumeKey.Create();

        this.tokens = info.Tokens;
        var accessToken = info.Tokens == null ? null : await info.Tokens.Get(this.connection.IsEncrypted, cancellationToken).ConfigureAwait(false);
        var reply = (await this.Request(
            PeerMessageKind.Handshake,
            this.characteristicUuid,
            id => Record(
                PeerMessageKind.Handshake, id, this.characteristicUuid,
                new HubHandshake(PeerProtocol.Version, info.Name, info.AppVersion, info.Properties, info.Resumable && this.reopen != null, info.Serializer)
                {
                    ClientCalls = info.ClientCalls,
                    Compression = HubCompression.Deflate,
                    ResumeKey = this.resumeKey?.PublicKey,
                    AccessToken = accessToken,
                    Serializers = info.Serializers
                },
                PeerJsonContext.Default.HubHandshake
            ),
            cancellationToken
        ).ConfigureAwait(false)).Read(PeerJsonContext.Default.PeerHandshakeReply);

        this.files = reply.Files;
        this.ping = reply.Ping == true;
        this.mediaMaxPacketSize = reply.MediaMaxPacketSize ?? 0;
        this.HostId = reply.HostId;
        this.resumeToken = reply.ResumeToken;
        this.resumeWindowSeconds = reply.ResumeWindowSeconds ?? 0;

        if (!reply.Accepted)
            this.Shutdown();

        return new HandshakeAck(reply.Accepted, reply.Reason, reply.HostName, 0, false) { Serializer = reply.Serializer };
    }


    public async Task<ReadOnlyMemory<byte>> Invoke(string method, byte[] arguments, CancellationToken cancellationToken)
    {
        var reply = await this.Request(
            PeerMessageKind.Invoke,
            method,
            id => new PeerSend(PeerMessageKind.Invoke, id, method, arguments) { Number = this.NumberOf(method) },
            cancellationToken
        ).ConfigureAwait(false);

        return reply.Payload;
    }


    public void Send(string method, byte[] arguments, HubMessageDelivery delivery)
    {
        // state isn't worth an error: it is out of date by the time the link is back
        if (!delivery.IsReplaceable || !(this.closed || this.resuming))
            this.Send(new PeerSend(PeerMessageKind.Send, 0, method, arguments) { Number = this.NumberOf(method), Delivery = delivery });
    }


    public async IAsyncEnumerable<ReadOnlyMemory<byte>> Stream(string method, byte[] arguments, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var id = this.NextId();
        var items = Channel.CreateUnbounded<PeerMessage>(new UnboundedChannelOptions { SingleReader = true });
        this.streams[id] = items;
        var ended = false;
        try
        {
            this.Send(new PeerSend(PeerMessageKind.Stream, id, method, arguments) { Number = this.NumberOf(method) });
            while (true)
            {
                // what already arrived first - a StreamEnd that came just before a disconnect still ends the stream, and
                // ReadAsync checks the token before it looks at what is queued
                PeerMessage message;
                try
                {
                    message = items.Reader.TryRead(out var queued)
                        ? queued
                        : await items.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (ChannelClosedException ex) when (ex.InnerException != null)
                {
                    // the link went - the reason it was failed with, as before
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(ex.InnerException);
                    throw;
                }

                if (message.Kind == PeerMessageKind.StreamEnd)
                {
                    ended = true;
                    yield break;
                }
                if (message.Kind == PeerMessageKind.Error)
                {
                    ended = true;
                    throw ToRemote(message);
                }
                yield return message.Payload;
            }
        }
        finally
        {
            this.streams.TryRemove(id, out _);
            if (!ended && !this.closed)
                this.TrySend(PeerProtocol.Encode(PeerMessageKind.Cancel, id, null, []));
        }
    }


    public async Task Rename(string? name, CancellationToken cancellationToken)
        => await this.Request(
            PeerMessageKind.Rename,
            null,
            id => Record(PeerMessageKind.Rename, id, null, new PeerRename(name), PeerJsonContext.Default.PeerRename),
            cancellationToken
        ).ConfigureAwait(false);


    public bool CanPing => this.ping && !this.closed && !this.resuming;

    public Task<int?> ReadSignalStrength(CancellationToken cancellationToken)
        => this.signalStrength?.Invoke(cancellationToken) ?? Task.FromResult<int?>(null);


    public async Task<TimeSpan?> Ping(CancellationToken cancellationToken)
    {
        if (!this.ping)
            throw new NotSupportedException("The host does not answer pings");

        var reply = await this.Request(
            PeerMessageKind.Ping,
            null,
            id => new PeerSend(PeerMessageKind.Ping, id, null, default),
            cancellationToken
        ).ConfigureAwait(false);

        if (reply.Kind != PeerMessageKind.Pong)
            throw new HubProtocolException($"Unexpected {reply.Kind} reply to a ping", null);

        return DeviceClock.Read(reply.Payload.Span);
    }


    // ---- files ----

    public bool CanTransferFiles => this.files && !this.closed && !this.resuming;


    public async Task<HubFileTransferResult> Upload(Stream source, long length, string remoteFileName, IProgress<HubTransferProgress>? progress, CancellationToken cancellationToken)
    {
        if (!this.files)
            throw new HubFileTransferNotSupportedException("The host does not serve file transfers");

        var sw = Stopwatch.StartNew();
        var temp = Path.Combine(Path.GetTempPath(), "shiny-peerlink-" + Guid.NewGuid().ToString("N"));
        uint id = 0;
        try
        {
            // a Multipeer resource is a file - stage the stream as one first
            await using (var file = File.Create(temp))
                await source.CopyToAsync(file, cancellationToken).ConfigureAwait(false);

            var reply = await this.Request(
                PeerMessageKind.FileRequest,
                null,
                x =>
                {
                    id = x;
                    this.fileDone[x] = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    return Record(PeerMessageKind.FileRequest, x, null, new PeerFileRequest(true, remoteFileName, length), PeerJsonContext.Default.PeerFileRequest);
                },
                cancellationToken
            ).ConfigureAwait(false);
            ThrowIfRefused(reply.Read(PeerJsonContext.Default.PeerFileReply), "Upload");

            await this.connection.SendFile(
                temp,
                PeerProtocol.FileResourceName(id),
                fraction => progress?.Report(Progress((long)(fraction * length), length, sw.Elapsed)),
                cancellationToken
            ).ConfigureAwait(false);

            var done = (await this.fileDone[id].Task.WaitAsync(cancellationToken).ConfigureAwait(false)).Read(PeerJsonContext.Default.PeerFileDone);
            if (!done.Succeeded)
                throw new HubException($"Upload failed: {done.Message}");

            progress?.Report(Progress(length, length, sw.Elapsed));
            return new HubFileTransferResult(HubTransferDirection.Upload, remoteFileName, length, sw.Elapsed);
        }
        finally
        {
            this.fileDone.TryRemove(id, out _);
            File.Delete(temp);
        }
    }


    public async Task<HubFileTransferResult> Download(string remoteFileName, Stream destination, IProgress<HubTransferProgress>? progress, CancellationToken cancellationToken)
    {
        if (!this.files)
            throw new HubFileTransferNotSupportedException("The host does not serve file transfers");

        var sw = Stopwatch.StartNew();
        uint id = 0;
        PendingDownload? download = null;
        try
        {
            var reply = (await this.Request(
                PeerMessageKind.FileRequest,
                null,
                x =>
                {
                    // waiting before asking: the resource follows the reply straight away
                    id = x;
                    download = new PendingDownload(sw, progress);
                    this.downloads[x] = download;
                    return Record(PeerMessageKind.FileRequest, x, null, new PeerFileRequest(false, remoteFileName, null), PeerJsonContext.Default.PeerFileRequest);
                },
                cancellationToken
            ).ConfigureAwait(false)).Read(PeerJsonContext.Default.PeerFileReply);
            ThrowIfRefused(reply, "Download");
            download!.Length = reply.Length;

            var path = await download.Arrived.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                long copied;
                await using (var file = File.OpenRead(path))
                {
                    await file.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
                    copied = file.Length;
                }
                progress?.Report(Progress(copied, copied, sw.Elapsed));
                return new HubFileTransferResult(HubTransferDirection.Download, remoteFileName, copied, sw.Elapsed);
            }
            finally
            {
                File.Delete(path);
            }
        }
        finally
        {
            this.downloads.TryRemove(id, out _);
        }
    }


    // ---- media ----

    public bool CanOpenMediaChannel => this.mediaMaxPacketSize > 0 && !this.closed && !this.resuming;


    public async Task<IHubMediaChannel> OpenMediaChannel(CancellationToken cancellationToken)
    {
        if (!this.CanOpenMediaChannel)
            throw new NotSupportedException("The host has no media channels");

        if (Volatile.Read(ref this.media) is { IsOpen: true } open)
            return open;

        var channel = new PeerMediaChannel((kind, packet) => this.Send(new PeerSend(kind, 0, null, packet.ToArray())), null, this.mediaMaxPacketSize);
        Interlocked.Exchange(ref this.media, channel)?.Closed();
        try
        {
            await this.Request(
                PeerMessageKind.MediaOpen,
                null,
                id => new PeerSend(PeerMessageKind.MediaOpen, id, null, default),
                cancellationToken
            ).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Interlocked.CompareExchange(ref this.media, null, channel);
            channel.Closed();
            throw new HubException($"Could not open a media channel: {ex.Message}", ex);
        }
        return channel;
    }


    // ---- lanes ----

    public HubLaneSettings? Lanes => this.connection.Lanes;


    public ValueTask SendLane(HubLaneMessage message)
    {
        this.AssertOpen();
        lock (this.sendLock)
            return this.connection.SendLane(PeerProtocol.ToSend(message));
    }


    // ---- closing ----

    public async Task Close(CancellationToken cancellationToken)
    {
        if (this.closed)
            return;

        this.leaving = true;
        this.lifetime.Cancel();

        // a client that pairs and never got its secure link says nothing outside one, not even goodbye
        if (this.pairing != null && !this.attached)
        {
            this.connection.Dispose();
            return;
        }

        this.TrySend(PeerProtocol.Encode(
            PeerMessageKind.Disconnect, 0, null,
            new HubHangUp((int)HubDisconnectReason.ClientDisconnect, null),
            PeerJsonContext.Default.HubHangUp
        ));

        // give the goodbye a moment to leave before the session goes - otherwise the host sees a dropped link
        try
        {
            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        this.connection.Dispose();
    }


    void Shutdown()
    {
        this.leaving = true;
        this.lifetime.Cancel();
        this.connection.Dispose();
    }


    // ---- from the host ----

    public void Received(ReadOnlyMemory<byte> data)
    {
        // whoever calls this is the radio or the socket, so nothing the host sent may throw into it. What was in a message
        // that can't be read is anyone's guess - an answer someone waits for, perhaps: a new link starts clean.
        try
        {
            this.Take(data);
        }
        catch (Exception ex)
        {
            this.logger?.LogWarning(ex, "Unreadable message from the host - dropping the link");
            this.connection.Dispose();
        }
    }


    void Take(ReadOnlyMemory<byte> data)
    {
        var message = PeerProtocol.Decode(data, Volatile.Read(ref this.names), this.connection.MaxMessageSize);
        // here rather than where the reply is awaited: the next message may use a number already
        if (message.Kind == PeerMessageKind.HandshakeReply)
        {
            var reply = message.Read(PeerJsonContext.Default.PeerHandshakeReply);
            this.UseNames(reply.Names ?? []);
            this.compressFrom = reply.CompressFrom;
        }

        if (PeerProtocol.TryReadLane(message, out var lane))
        {
            this.events.LaneReceived(lane);
            return;
        }

        switch (message.Kind)
        {
            case PeerMessageKind.Push:
                this.events.Pushed(message.Name ?? String.Empty, message.Payload);
                break;

            case PeerMessageKind.HostRenamed:
                this.events.HostRenamed(message.Read(PeerJsonContext.Default.PeerRename).Name);
                break;

            case PeerMessageKind.StreamItem:
            case PeerMessageKind.StreamEnd:
                if (this.streams.TryGetValue(message.Id, out var stream))
                    stream.Writer.TryWrite(message);
                break;

            case PeerMessageKind.Error:
                if (this.streams.TryGetValue(message.Id, out var failed))
                    failed.Writer.TryWrite(message);
                else if (this.replies.TryRemove(message.Id, out var waiting))
                    waiting.TrySetException(ToRemote(message));
                break;

            case PeerMessageKind.ResumeChallenge:
                this.ProveResume(message);
                break;

            case PeerMessageKind.FileDone:
                if (this.fileDone.TryGetValue(message.Id, out var done))
                    done.TrySetResult(message);
                break;

            case PeerMessageKind.Disconnect:
                this.hostDisconnect = ReadHangUp(message);
                this.connection.Dispose();
                break;

            case PeerMessageKind.MediaPacket:
                Volatile.Read(ref this.media)?.Deliver(message.Payload);
                break;

            case PeerMessageKind.MediaClose:
                Interlocked.Exchange(ref this.media, null)?.Closed();
                break;

            case PeerMessageKind.ClientCall:
                _ = this.AnswerHost(message);
                break;

            case PeerMessageKind.ClientCallCancel:
                if (this.hostCalls.TryRemove(message.Id, out var call))
                    CancelQuietly(call);
                break;

            default:
                // HandshakeReply, Completion, FileReply, MediaOpened, Pong
                if (this.replies.TryRemove(message.Id, out var reply))
                    reply.TrySetResult(message);
                break;
        }
    }


    // goodbye is goodbye, also when its reason can't be read
    static HubDisconnect ReadHangUp(PeerMessage message)
    {
        try
        {
            var hangUp = message.Read(PeerJsonContext.Default.HubHangUp);
            return new HubDisconnect((HubDisconnectReason)hangUp.Reason, hangUp.Message);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or HubProtocolException)
        {
            return new HubDisconnect(HubDisconnectReason.ServerDisconnect);
        }
    }


    public void FileProgress(string name, double fraction)
    {
        if (PeerProtocol.ReadFileResourceId(name) is { } id && this.downloads.TryGetValue(id, out var download) && download.Length is { } length)
            download.Progress?.Report(Progress((long)(fraction * length), length, download.Elapsed.Elapsed));
    }


    public void FileReceived(string name, string? path, Exception? error)
    {
        if (PeerProtocol.ReadFileResourceId(name) is not { } id || !this.downloads.TryRemove(id, out var download))
        {
            if (path != null)
                File.Delete(path);
            return;
        }

        if (path == null)
            download.Arrived.TrySetException(new HubException($"Download failed: {error?.Message ?? "the file did not arrive"}"));
        else
            download.Arrived.TrySetResult(path);
    }


    void UseNames(IReadOnlyList<string> listed)
    {
        this.numbers = listed.Select((x, i) => (Name: x, Number: i + 1)).DistinctBy(x => x.Name).ToDictionary(x => x.Name, x => x.Number, StringComparer.Ordinal);
        Volatile.Write(ref this.names, listed);
    }


    // the token may have been overheard: only this process has the key
    void ProveResume(PeerMessage challenge)
    {
        if (this.resuming && this.resumeKey is { } key && this.resumeToken is { } token)
        {
            var proof = new PeerSend(PeerMessageKind.ResumeProof, challenge.Id, null, key.Sign(challenge.Payload.Span, token));
            lock (this.sendLock)
                this.connection.Send(proof);
        }
    }


    void LinkClosed(Link link)
    {
        // a session this connection already moved off
        if (!ReferenceEquals(this.current, link))
            return;

        // the connection already ended (the resume gave up and closed its last session) - nothing more to report
        if (this.closed)
            return;

        var disconnect = this.hostDisconnect ?? new HubDisconnect(HubDisconnectReason.ClientTimeout, $"The {this.Transport} session ended");
        this.FailPending(new HubDisconnectedException("The connection to the host was closed", disconnect));

        // a resume attempt's session failing - the resume loop tries again
        if (this.resuming)
            return;

        if (this.CanResume)
        {
            this.resuming = true;
            this.events.Reconnecting(disconnect);
            _ = this.Resume(disconnect);
            return;
        }

        this.closed = true;

        // the app asked to leave (or the host refused us) - HubProxy already knows
        if (!this.leaving)
            this.events.Closed(disconnect);
    }


    void DisposeQuietly(IPeerConnection session)
    {
        try
        {
            session.Dispose();
        }
        catch (Exception ex)
        {
            this.logger?.LogDebug(ex, "Session did not close cleanly");
        }
    }


    // a dropped session, not a goodbye - and the host said it holds this connection
    bool CanResume =>
        !this.leaving
        && this.hostDisconnect == null
        && this.reopen != null
        && this.resumeToken != null
        && this.resumeWindowSeconds > 0;


    /// <summary>
    /// Runs the host's call through the proxy's handler and sends the answer - or the failure - back on whichever session
    /// is current by then
    /// </summary>
    async Task AnswerHost(PeerMessage message)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(this.lifetime.Token);
        this.hostCalls[message.Id] = cts;
        try
        {
            var result = await this.events.Call(message.Name ?? String.Empty, message.Payload, cts.Token).ConfigureAwait(false);
            if (this.hostCalls.TryRemove(message.Id, out _))
                this.TrySend(new PeerSend(PeerMessageKind.ClientCallResult, message.Id, null, result ?? []));
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // the host stopped waiting, or the link went - nobody wants the answer
        }
        catch (Exception ex)
        {
            if (this.hostCalls.TryRemove(message.Id, out _))
            {
                this.TrySend(PeerProtocol.Encode(
                    PeerMessageKind.ClientCallError, message.Id, null,
                    new PeerError(HubRemoteException.TypeOf(ex), ex.Message),
                    PeerJsonContext.Default.PeerError
                ));
            }
        }
        finally
        {
            this.hostCalls.TryRemove(message.Id, out _);
        }
    }


    static void CancelQuietly(CancellationTokenSource cts)
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }


    void FailPending(Exception gone)
    {
        // the host failed its calls to us when the session went - their answers have nowhere to go
        foreach (var call in this.hostCalls)
        {
            if (this.hostCalls.TryRemove(call))
                CancelQuietly(call.Value);
        }

        foreach (var reply in this.replies.Values)
            reply.TrySetException(gone);
        foreach (var stream in this.streams.Values)
            stream.Writer.TryComplete(gone);
        foreach (var done in this.fileDone.Values)
            done.TrySetException(gone);
        foreach (var download in this.downloads.Values)
            download.Arrived.TrySetException(gone);
        Interlocked.Exchange(ref this.media, null)?.Closed();
    }


    /// <summary>
    /// Opens new sessions to the host and offers it the resume token, until it takes the connection back, refuses, or its
    /// resume window runs out
    /// </summary>
    async Task Resume(HubDisconnect drop)
    {
        this.logger?.LogInformation("{Transport} session dropped ({Reason}) - resuming", this.Transport, drop);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(this.resumeWindowSeconds);
        var delay = TimeSpan.FromMilliseconds(250);
        string? refusal = null;
        IPeerConnection? lastDisposed = null;

        while (refusal == null && !this.leaving && DateTimeOffset.UtcNow < deadline)
        {
            var remaining = deadline - DateTimeOffset.UtcNow;
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(this.lifetime.Token);
            attempt.CancelAfter(remaining < AttemptTimeout ? remaining : AttemptTimeout);
            var id = this.NextId();
            // this attempt's session - disposed unless the host takes the connection back on it
            IPeerConnection? session = null;
            var accepted = false;
            try
            {
                session = await this.reopen!(attempt.Token).ConfigureAwait(false);
                // nobody is asked: a host that forgot this device isn't one to come back to
                session = await this.Secure(session, false, attempt.Token).ConfigureAwait(false);
                var accessToken = this.tokens == null ? null : await this.tokens.Get(session.IsEncrypted, attempt.Token).ConfigureAwait(false);
                var waiting = new TaskCompletionSource<PeerMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
                this.replies[id] = waiting;
                this.Attach(session);
                lock (this.sendLock)
                    session.Send(PeerProtocol.Encode(PeerMessageKind.Resume, id, this.characteristicUuid, new PeerResume(this.resumeToken!) { AccessToken = accessToken }, PeerJsonContext.Default.PeerResume));

                var reply = (await waiting.Task.WaitAsync(attempt.Token).ConfigureAwait(false)).Read(PeerJsonContext.Default.PeerHandshakeReply);
                if (!reply.Accepted)
                {
                    refusal = reply.Reason ?? "The host could not resume the connection";
                }
                else
                {
                    accepted = true;
                    this.resumeToken = reply.ResumeToken ?? this.resumeToken;
                    this.files = reply.Files;
                    this.ping = reply.Ping == true;
                    this.mediaMaxPacketSize = reply.MediaMaxPacketSize ?? 0;
                    this.resuming = false;
                    this.logger?.LogInformation("Resumed over {Transport}", this.Transport);
                    this.events.Reconnected();
                    return;
                }
            }
            catch (HubPairingException ex)
            {
                refusal = ex.Message;
            }
            catch (Exception ex) when (!this.leaving)
            {
                this.logger?.LogDebug(ex, "Resume attempt failed - retrying");
                try
                {
                    await Task.Delay(delay, this.lifetime.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                delay = delay * 2 > MaxResumeDelay ? MaxResumeDelay : delay * 2;
            }
            catch (Exception)
            {
                // the app is leaving
            }
            finally
            {
                this.replies.TryRemove(id, out _);
                if (!accepted && session != null)
                {
                    this.DisposeQuietly(session);
                    lastDisposed = session;
                }
            }
        }

        this.resuming = false;
        this.closed = true;
        // the dropped session, when no attempt replaced it (a failed attempt's session is already disposed)
        if (!ReferenceEquals(this.connection, lastDisposed))
            this.DisposeQuietly(this.connection);

        if (!this.leaving)
        {
            this.logger?.LogInformation("Could not resume over {Transport}: {Reason}", this.Transport, refusal ?? "the resume window ran out");
            this.events.Closed(new HubDisconnect(drop.Reason, refusal ?? drop.Message ?? "Could not get back to the host in time"));
        }
    }


    /// <summary>
    /// Hears one session for this connection - and goes quiet once the connection has moved to a newer one
    /// </summary>
    sealed class Link(PeerHubTransport owner, IPeerConnection session) : IPeerConnectionHandler
    {
        public IPeerConnection Session => session;

        bool IsCurrent => ReferenceEquals(owner.current, this);

        public void Received(ReadOnlyMemory<byte> message)
        {
            if (this.IsCurrent)
                owner.Received(message);
        }

        public void FileProgress(string name, double fraction)
        {
            if (this.IsCurrent)
                owner.FileProgress(name, fraction);
        }

        public void FileReceived(string name, string? path, Exception? error)
        {
            if (this.IsCurrent)
                owner.FileReceived(name, path, error);
            else if (path != null)
                File.Delete(path);
        }

        public void Closed() => owner.LinkClosed(this);
    }


    // ---- plumbing ----

    async Task<PeerMessage> Request(PeerMessageKind kind, string? name, Func<uint, PeerSend> create, CancellationToken cancellationToken)
    {
        var id = this.NextId();
        var reply = new TaskCompletionSource<PeerMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        this.replies[id] = reply;
        try
        {
            this.Send(create(id));
            return await reply.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (reply.Task.IsCompletedSuccessfully)
        {
            // the reply arrived just before the session ended (Context.Abort) - it still counts
            return reply.Task.Result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (kind is PeerMessageKind.Invoke)
                this.TrySend(PeerProtocol.Encode(PeerMessageKind.Cancel, id, null, []));
            throw;
        }
        finally
        {
            this.replies.TryRemove(id, out _);
        }
    }


    uint NextId() => (uint)Interlocked.Increment(ref this.nextId);


    static PeerSend Record<T>(PeerMessageKind kind, uint id, string? name, T value, JsonTypeInfo<T> type)
        => new(kind, id, name, JsonSerializer.SerializeToUtf8Bytes(value, type));


    int NumberOf(string method) => this.numbers.TryGetValue(method, out var number) ? number : 0;


    void Send(in PeerSend message)
    {
        this.AssertOpen();
        var packed = PeerProtocol.Pack(message, this.compressFrom);
        lock (this.sendLock)
            this.connection.Send(packed);
    }


    void AssertOpen()
    {
        if (this.closed)
            throw new HubDisconnectedException("The connection to the host was closed", this.hostDisconnect);
        if (this.resuming)
            throw new HubDisconnectedException("The link to the host dropped - resuming");
    }


    void Send(byte[] message)
    {
        this.AssertOpen();
        lock (this.sendLock)
            this.connection.Send(message);
    }


    void TrySend(in PeerSend message)
    {
        try
        {
            this.Send(message);
        }
        catch (Exception ex)
        {
            this.logger?.LogDebug(ex, "Could not send to the host");
        }
    }


    void TrySend(byte[] message)
    {
        try
        {
            this.Send(message);
        }
        catch (Exception ex)
        {
            this.logger?.LogDebug(ex, "Could not send to the host");
        }
    }


    static HubRemoteException ToRemote(PeerMessage message)
    {
        var error = message.Read(PeerJsonContext.Default.PeerError);
        return new HubRemoteException(error.Type, error.Message);
    }


    // the same exceptions as the Wi-Fi transport for the same refusals
    static void ThrowIfRefused(PeerFileReply reply, string what)
    {
        if (reply.Status == 200)
            return;

        var message = reply.Message ?? $"Status {reply.Status}";
        throw reply.Status == 404 && message.Contains("does not serve files", StringComparison.Ordinal)
            ? new HubFileTransferNotSupportedException(message)
            : new HubException($"{what} failed ({reply.Status}): {message}");
    }


    static HubTransferProgress Progress(long transferred, long? total, TimeSpan elapsed)
        => new(elapsed.TotalSeconds <= 0 ? 0 : (long)(transferred / elapsed.TotalSeconds), total, transferred);


    sealed class PendingDownload(Stopwatch elapsed, IProgress<HubTransferProgress>? progress)
    {
        public Stopwatch Elapsed => elapsed;
        public IProgress<HubTransferProgress>? Progress => progress;
        public long? Length { get; set; }
        public TaskCompletionSource<string> Arrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
