namespace Shiny.UniversalHubs;

/// <summary>
/// One session with one remote peer over a peer-to-peer radio (Multipeer, Nearby). Messages are reliable and ordered.
/// </summary>
internal interface IPeerConnection : IDisposable
{
    string RemoteName { get; }

    /// <summary>
    /// Starts delivering to <paramref name="handler"/> - anything that arrived before is delivered first, in order
    /// </summary>
    void Start(IPeerConnectionHandler handler);

    /// <summary>
    /// Sends one message. Throws when the session is gone.
    /// </summary>
    void Send(byte[] message);

    /// <summary>
    /// Sends one message the way it asks to travel: a link that queues lets a newer state replace an unsent older one.
    /// Throws when the session is gone, and <see cref="PeerQueueFullException"/> when too much is waiting already.
    /// </summary>
    void Send(in PeerSend message) => this.Send(PeerProtocol.Encode(message));

    /// <summary>
    /// Drops what hasn't been sent: the other side is too far behind and is about to be told goodbye
    /// </summary>
    void Abandon() { }

    /// <summary>
    /// Sends a file as a resource named <paramref name="name"/>, reporting the fraction sent
    /// </summary>
    Task SendFile(string path, string name, Action<double>? progress, CancellationToken cancellationToken);

    /// <summary>
    /// Waits while the connection holds more than a little that it hasn't sent yet. A producer that can outrun the link
    /// (a hub stream) calls it before each message: without it a fast stream over Bluetooth queued seconds of items, and
    /// after a cancel the next call's reply waited behind all of them. Completes at once on a link that doesn't queue.
    /// </summary>
    ValueTask WaitForRoom(CancellationToken cancellationToken);

    /// <summary>
    /// Whether only the two sides can read what it carries
    /// </summary>
    bool IsEncrypted => false;

    /// <summary>
    /// The paired device at the other end - null on a link that isn't paired
    /// </summary>
    PairedDevice? Device => null;

    /// <summary>
    /// The largest message taken in, and so the largest a compressed one may be once unpacked
    /// </summary>
    int MaxMessageSize => WebSocketPeerConnection.DefaultMaxMessageSize;

    /// <summary>
    /// What suits this link for files, media and streams
    /// </summary>
    HubLaneSettings Lanes => HubLaneSettings.Default;

    /// <summary>
    /// Sends a lane's message, whose payload may be used again once this completes. A link that doesn't queue passes it on
    /// at once: what its lanes may send ahead of their readers is what limits it.
    /// </summary>
    ValueTask SendLane(PeerSend message)
    {
        this.Send(message);
        return ValueTask.CompletedTask;
    }
}


/// <summary>
/// What a session reports. Called one at a time, in order, and must not block.
/// </summary>
internal interface IPeerConnectionHandler
{
    void Received(ReadOnlyMemory<byte> message);

    /// <summary>
    /// A resource is arriving
    /// </summary>
    void FileProgress(string name, double fraction);

    /// <summary>
    /// A resource arrived - <paramref name="path"/> is a file the handler now owns (and deletes) - or failed
    /// </summary>
    void FileReceived(string name, string? path, Exception? error);

    /// <summary>
    /// The session ended, whoever ended it. Called once.
    /// </summary>
    void Closed();
}


/// <summary>
/// Holds what a session reports until <see cref="IPeerConnection.Start"/>, then passes it on in order. The radio links
/// (Apple Multipeer, Nearby) and the in-memory test networks build on it.
/// </summary>
/// <remarks>
/// The handler never runs under the gate: whoever raises while nobody is delivering delivers everything queued, in order,
/// outside the lock. A handler that sends to another connection (a hub pushing to its other clients) can't deadlock with
/// that connection's handler sending back, and <see cref="IsClosed"/> never waits on a handler.
/// </remarks>
internal abstract class PeerConnectionBase : IPeerConnection
{
    readonly object gate = new();
    readonly Queue<Report> pending = new();
    IPeerConnectionHandler? handler;
    bool delivering;
    int closed;


    public abstract string RemoteName { get; }
    public abstract void Send(byte[] message);
    public virtual void Send(in PeerSend message) => this.Send(PeerProtocol.Encode(message));
    public virtual void Abandon() { }
    public abstract Task SendFile(string path, string name, Action<double>? progress, CancellationToken cancellationToken);
    public abstract void Dispose();
    public virtual ValueTask WaitForRoom(CancellationToken cancellationToken) => ValueTask.CompletedTask;
    public virtual bool IsEncrypted => false;
    public virtual PairedDevice? Device => null;
    public virtual int MaxMessageSize => WebSocketPeerConnection.DefaultMaxMessageSize;
    public virtual HubLaneSettings Lanes => HubLaneSettings.Default;

    public virtual ValueTask SendLane(PeerSend message)
    {
        this.Send(message);
        return ValueTask.CompletedTask;
    }


    public void Start(IPeerConnectionHandler handler)
    {
        lock (this.gate)
        {
            if (this.handler != null)
                throw new InvalidOperationException("A peer-link connection has one handler");

            this.handler = handler;
        }
        this.Deliver();
    }


    protected void RaiseReceived(ReadOnlyMemory<byte> message) => this.Raise(new Report(ReportKind.Received) { Message = message });
    protected void RaiseFileProgress(string name, double fraction) => this.Raise(new Report(ReportKind.FileProgress) { Name = name, Fraction = fraction });
    protected void RaiseFileReceived(string name, string? path, Exception? error) => this.Raise(new Report(ReportKind.FileReceived) { Name = name, Path = path, Error = error });

    protected void RaiseClosed()
    {
        if (Interlocked.Exchange(ref this.closed, 1) == 1)
            return;

        // queued after everything raised before it, and nothing is queued after it
        this.Raise(new Report(ReportKind.Closed), force: true);
    }

    protected bool IsClosed => Volatile.Read(ref this.closed) == 1;


    void Raise(in Report report, bool force = false)
    {
        lock (this.gate)
        {
            if (this.IsClosed && !force)
                return;

            this.pending.Enqueue(report);
        }
        this.Deliver();
    }


    /// <summary>
    /// Runs what is queued, in order, outside the gate - unless another thread is delivering already (it runs this too) or
    /// there's no handler yet
    /// </summary>
    void Deliver()
    {
        IPeerConnectionHandler target;
        lock (this.gate)
        {
            if (this.delivering || this.handler == null)
                return;

            this.delivering = true;
            target = this.handler;
        }

        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure = null;
        var more = true;
        while (more)
        {
            Report? next = null;
            lock (this.gate)
            {
                if (this.pending.Count == 0)
                {
                    this.delivering = false;
                    more = false;
                }
                else
                {
                    next = this.pending.Dequeue();
                }
            }

            if (next is { } report)
            {
                try
                {
                    report.Tell(target);
                }
                catch (Exception ex)
                {
                    // the rest still goes out (Closed above all) - the raiser sees the first failure, as it did before
                    failure ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
                }
            }
        }
        failure?.Throw();
    }


    enum ReportKind
    {
        Received,
        FileProgress,
        FileReceived,
        Closed
    }


    /// <summary>
    /// Something the handler is told - a value, since there is one for every message
    /// </summary>
    readonly record struct Report(ReportKind Kind)
    {
        public ReadOnlyMemory<byte> Message { get; init; }
        public string? Name { get; init; }
        public string? Path { get; init; }
        public double Fraction { get; init; }
        public Exception? Error { get; init; }

        public void Tell(IPeerConnectionHandler handler)
        {
            switch (this.Kind)
            {
                case ReportKind.Received:
                    handler.Received(this.Message);
                    break;

                case ReportKind.FileProgress:
                    handler.FileProgress(this.Name!, this.Fraction);
                    break;

                case ReportKind.FileReceived:
                    handler.FileReceived(this.Name!, this.Path, this.Error);
                    break;

                case ReportKind.Closed:
                    handler.Closed();
                    break;
            }
        }
    }
}
