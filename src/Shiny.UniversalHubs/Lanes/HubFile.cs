using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs;

/// <summary>
/// A file in a hub contract: an argument or result of a hub method or client call. Its bytes travel beside the call, so
/// neither side holds the whole file, and the method runs while they arrive.
/// <code>
/// Task&lt;string&gt; SharePhoto(HubFile photo, string caption);
/// Task&lt;HubFile&gt; GetPhoto(string id);
/// </code>
/// Sent once: make another <see cref="HubFile"/> to send the same file again. A file a method was given is stopped when the
/// method ends, so read or save it before then.
/// </summary>
public sealed class HubFile : IAsyncDisposable
{
    static readonly long ProgressSpacing = Stopwatch.Frequency / 10;

    readonly string? path;
    readonly Stream? source;
    readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly CancellationTokenSource disposing = new();
    HubLane? lane;
    DateTime modified;
    long started = Stopwatch.GetTimestamp();
    long reported;
    long moved;
    int used;
    int disposed;


    HubFile(string? path, Stream? source, HubLane? lane, string name, long? length, string? contentType)
    {
        this.path = path;
        this.source = source;
        this.lane = lane;
        this.Name = name;
        this.Length = length;
        this.ContentType = contentType;
        // nobody has to look at it
        _ = this.completion.Task.ContinueWith(x => _ = x.Exception, TaskContinuationOptions.OnlyOnFaulted);
    }


    /// <summary>
    /// A file on this device. It is read as it is sent, and carries on after a dropped link. Throws when there is no such file.
    /// </summary>
    /// <param name="path">Where it is - only its name is sent</param>
    /// <param name="contentType">What it is, eg. <c>image/jpeg</c>, for the other side to read</param>
    /// <param name="properties">Anything else to say about it. Sent with the call, so keep it small.</param>
    public static HubFile FromPath(string path, string? contentType = null, IReadOnlyDictionary<string, string>? properties = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var info = new FileInfo(path);
        if (!info.Exists)
            throw new FileNotFoundException("There is no such file to send", path);

        return new HubFile(info.FullName, null, null, info.Name, info.Length, contentType) { modified = info.LastWriteTimeUtc, Properties = properties };
    }


    /// <summary>
    /// Whatever <paramref name="stream"/> holds, from where it is. The file owns the stream and disposes it. One that can
    /// seek carries on after a dropped link; any other fails then.
    /// </summary>
    /// <param name="stream">Read as it is sent</param>
    /// <param name="name">The name the other side sees</param>
    /// <param name="length">Its size - read from the stream when it knows</param>
    /// <param name="contentType">What it is, eg. <c>image/jpeg</c>, for the other side to read</param>
    /// <param name="properties">Anything else to say about it. Sent with the call, so keep it small.</param>
    public static HubFile FromStream(Stream stream, string name, long? length = null, string? contentType = null, IReadOnlyDictionary<string, string>? properties = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!stream.CanRead)
            throw new ArgumentException("The stream can't be read", nameof(stream));

        return new HubFile(null, stream, null, name, length ?? (stream.CanSeek ? stream.Length - stream.Position : null), contentType) { Properties = properties };
    }


    /// <summary>
    /// The file's name, without a folder. From the other side it is only their word: don't store a file under it without
    /// thinking about what it may overwrite.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Its size, when the sender knows
    /// </summary>
    public long? Length { get; }

    /// <summary>
    /// What the sender says it is
    /// </summary>
    public string? ContentType { get; }

    /// <summary>
    /// What else the sender said about it
    /// </summary>
    public IReadOnlyDictionary<string, string>? Properties { get; private init; }

    /// <summary>
    /// How far it has got - about ten times a second, on any thread, and once at the end
    /// </summary>
    public event EventHandler<HubTransferProgress>? Progress;

    /// <summary>
    /// Completes when all of it has moved. Fails when it stopped before that, the reader having enough included.
    /// </summary>
    public Task Completion => this.completion.Task;


    /// <summary>
    /// Reads it as it arrives, once. Disposing the stream before the end stops the sender.
    /// </summary>
    public Stream OpenRead()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref this.disposed) == 1, this);
        this.Use();
        if (this.lane != null)
            return new HubFileStream(this, this.lane);

        return this.source ?? File.OpenRead(this.path!);
    }


    /// <summary>
    /// Saves it, replacing any file there. The file only appears under <paramref name="path"/> once all of it has arrived.
    /// </summary>
    public async Task SaveTo(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var target = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var partial = $"{target}.{Guid.NewGuid():N}.part";
        try
        {
            await using (var reading = this.OpenRead())
            await using (var writing = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, true))
                await reading.CopyToAsync(writing, 64 * 1024, cancellationToken).ConfigureAwait(false);

            File.Move(partial, target, true);
        }
        finally
        {
            File.Delete(partial);
        }
    }


    /// <summary>
    /// Lets it go: one still being sent or received is stopped
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) == 1)
            return;

        this.disposing.Cancel();
        if (this.IsIncoming)
            this.Release();
        else if (Volatile.Read(ref this.used) == 0 && this.source != null)
            await this.source.DisposeAsync().ConfigureAwait(false);
    }


    void Use()
    {
        if (Interlocked.Exchange(ref this.used, 1) == 1)
            throw new InvalidOperationException($"{this.Name} was read or sent already - a HubFile is used once");
    }


    // ---- receiving ----

    bool IsIncoming => this.path == null && this.source == null;


    /// <summary>
    /// A file the other side sends on <paramref name="handle"/>'s lane
    /// </summary>
    internal static HubFile Receive(HubLanes lanes, HubLaneHandle handle)
    {
        var max = lanes.Limits.MaxFileSize;
        if (handle.Length < 0)
            throw new HubProtocolException("A file can't have a negative size");
        if (handle.Length > max)
            throw new HubException($"The file is too large: {handle.Length} bytes, and this hub takes {max}");

        var lane = lanes.Join(handle.Lane, HubLaneKind.File, handle.Resumable);
        // a sender that lied about the size is caught when it runs past it
        lane.MaxBytes = handle.Length ?? max;
        lane.Claim();
        return new HubFile(null, null, lane, SafeName(handle.Name), handle.Length, handle.ContentType) { Properties = handle.Properties };
    }


    /// <summary>
    /// A name with no folder in it, whatever a peer sent
    /// </summary>
    internal static string SafeName(string? name)
    {
        var last = (name ?? "").Split('/', '\\').Last().Trim();
        var safe = new string(last.Where(x => !Char.IsControl(x)).ToArray());
        return safe is "" or "." or ".." ? "file" : safe;
    }


    /// <summary>
    /// Whoever was given it is done: a sender still sending stops
    /// </summary>
    internal void Release()
    {
        if (this.lane is { IsOver: false } open)
        {
            open.Stop();
            // all of it, by a reader that knew when to stop
            if (Interlocked.Read(ref this.moved) == this.Length)
                this.Finished(this.Length.Value);
            this.completion.TrySetException(new HubException($"{this.Name} was not read to the end"));
        }
    }


    internal void Moved(long bytes)
    {
        Interlocked.Exchange(ref this.moved, bytes);
        var now = Stopwatch.GetTimestamp();
        if (now - this.reported >= ProgressSpacing)
        {
            this.reported = now;
            this.Report(bytes);
        }
    }


    void Report(long bytes)
    {
        var elapsed = Stopwatch.GetElapsedTime(this.started).TotalSeconds;
        this.Progress?.Invoke(this, new HubTransferProgress(elapsed > 0 ? (long)(bytes / elapsed) : 0, this.Length, bytes));
    }


    internal void Finished(long bytes)
    {
        if (this.completion.Task.IsCompleted)
            return;

        this.Report(bytes);
        this.completion.TrySetResult();
    }


    internal void Failed(Exception error) => this.completion.TrySetException(error);


    // ---- sending ----

    /// <summary>
    /// Puts it on a lane - the sending starts when the other side reads
    /// </summary>
    internal (HubLaneHandle Handle, HubLane Lane) Send(HubLanes lanes)
    {
        this.IsSent = true;
        ObjectDisposedException.ThrowIf(Volatile.Read(ref this.disposed) == 1, this);
        // passing on a file that is still arriving
        var canRewind = this.CanResume;
        var outgoing = lanes.Open(HubLaneKind.File, canRewind);
        try
        {
            this.Use();
        }
        catch
        {
            outgoing.Fail(new HubException("Not sent"));
            throw;
        }
        this.sending = Task.Run(() => this.Pump(lanes, outgoing, canRewind));
        return (new HubLaneHandle(outgoing.Id, this.Name, this.Length, this.ContentType, this.Properties, canRewind), outgoing);
    }


    Task? sending;
    static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Waits for the sending to notice that the other side is done. Only a source that ignores its token takes longer than
    /// a moment, and that isn't waited for.
    /// </summary>
    internal async ValueTask Settled()
    {
        if (this.sending is { IsCompleted: false } task)
            await Task.WhenAny(task, Task.Delay(SettleTime)).ConfigureAwait(false);
    }


    /// <summary>
    /// It went on to someone else: the method that was given it no longer decides when it is done
    /// </summary>
    internal bool IsSent { get; private set; }

    internal bool CanResume => this.path != null || this.source?.CanSeek == true;


    async Task Pump(HubLanes lanes, HubLane outgoing, bool canRewind)
    {
        Stream? reading = null;
        var turn = 0;
        long position = 0;
        // a slow source isn't read for a receiver that has gone
        using var wanted = CancellationTokenSource.CreateLinkedTokenSource(this.disposing.Token);
        _ = outgoing.Ended.ContinueWith(_ => CancelQuietly(wanted), TaskScheduler.Default);
        try
        {
            // nothing is opened for a file nobody reads
            await outgoing.Turn(this.disposing.Token).ConfigureAwait(false);
            this.started = Stopwatch.GetTimestamp();
            reading = this.OpenSource();
            var origin = canRewind ? reading.Position : 0;
            var buffer = new byte[lanes.Settings.ChunkSize];
            var done = false;
            while (!done)
            {
                var previous = turn;
                (var from, turn) = await outgoing.Turn(this.disposing.Token).ConfigureAwait(false);
                if (turn != previous)
                    this.CheckUnchanged();
                if (from != position)
                {
                    reading.Position = origin + from;
                    position = from;
                }

                var read = await reading.ReadAsync(buffer, wanted.Token).ConfigureAwait(false);
                if (read > 0)
                {
                    // the receiver stops once it has the file's length: before that goes, this is still the file that started
                    if (this.Length is { } size && position + read >= size)
                        this.CheckUnchanged();
                    if (await outgoing.Send(buffer.AsMemory(0, read), turn, HubLaneClass.Bulk).ConfigureAwait(false))
                    {
                        position += read;
                        this.Moved(position);
                    }
                    else
                    {
                        // whatever the receiver has is where it goes on
                        position = -1;
                    }
                }
                else
                {
                    if (this.Length is { } length && position != length)
                        throw new HubException($"{this.Name} holds {position} bytes where {length} were expected");
                    this.CheckUnchanged();

                    done = await outgoing.End(null, turn, HubLaneClass.Bulk).ConfigureAwait(false)
                        && await outgoing.WaitForStop(turn, this.disposing.Token).ConfigureAwait(false);
                    if (!done)
                        position = -1;
                }
            }
            this.Finished(position);
        }
        catch (Exception ex)
        {
            // the reader knew the size, and stopped once it had that much
            if (outgoing.IsOver && outgoing.Failure == null && position == this.Length)
                this.Finished(position);
            if (!outgoing.IsOver)
                await GiveUp(outgoing, turn, ex).ConfigureAwait(false);
            lanes.Logger?.LogDebug(ex, "Sending {File} stopped", this.Name);
            this.Failed(ex switch
            {
                OperationCanceledException when this.disposing.IsCancellationRequested => new HubException($"{this.Name} was disposed while it was sent"),
                OperationCanceledException => outgoing.Failure ?? new HubException("The other side stopped reading"),
                _ => ex
            });
        }
        finally
        {
            if (reading != null)
                await reading.DisposeAsync().ConfigureAwait(false);
            else if (this.source != null)
                await this.source.DisposeAsync().ConfigureAwait(false);
        }
    }


    static void CancelQuietly(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // the sending was over first
        }
    }


    static async Task GiveUp(HubLane outgoing, int turn, Exception reason)
    {
        try
        {
            var told = reason is OperationCanceledException ? new HubException("The sender gave up on the file") : reason;
            await outgoing.End(told, turn, HubLaneClass.Bulk).ConfigureAwait(false);
        }
        catch
        {
            // the link went too
        }
        finally
        {
            outgoing.Fail(reason);
        }
    }


    Stream OpenSource()
    {
        if (this.lane != null)
            return new HubFileStream(this, this.lane);

        this.CheckUnchanged();
        return this.source ?? new FileStream(this.path!, FileMode.Open, FileAccess.Read, FileShare.Read, 1, true);
    }


    // two versions of a file are never joined
    void CheckUnchanged()
    {
        if (this.path == null)
            return;

        var info = new FileInfo(this.path);
        if (!info.Exists || info.Length != this.Length || info.LastWriteTimeUtc != this.modified)
            throw new HubException($"{this.Name} changed while it was being sent");
    }
}


/// <summary>
/// An arriving file, read once
/// </summary>
internal sealed class HubFileStream : Stream
{
    readonly HubFile file;
    readonly HubLane lane;
    ReadOnlyMemory<byte> current;
    int currentLength;
    long position;
    bool atEnd;


    public HubFileStream(HubFile file, HubLane lane)
    {
        this.file = file;
        this.lane = lane;
        lane.Accept();
    }


    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => this.file.Length ?? throw new NotSupportedException();
    public override long Position { get => this.position; set => throw new NotSupportedException(); }


    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty || this.atEnd)
            return 0;

        if (this.current.IsEmpty)
        {
            ReadOnlyMemory<byte>? next;
            try
            {
                next = await this.lane.Read(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                this.file.Failed(ex);
                throw;
            }

            if (next is not { } data)
            {
                this.End();
                return 0;
            }
            this.current = data;
            this.currentLength = data.Length;
        }

        var count = Math.Min(buffer.Length, this.current.Length);
        this.current[..count].CopyTo(buffer);
        this.current = this.current[count..];
        this.position += count;
        if (this.current.IsEmpty)
            this.lane.Consumed(this.currentLength);
        this.file.Moved(this.position);
        return count;
    }


    void End()
    {
        this.atEnd = true;
        if (this.file.Length is { } length && length != this.position)
        {
            var error = new HubException($"{this.file.Name} ended after {this.position} of {length} bytes");
            this.lane.Stop(error);
            this.file.Failed(error);
            throw error;
        }
        // tells the sender that everything is here
        this.lane.Stop();
        this.file.Finished(this.position);
    }


    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => this.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    // for readers that only read this way: blocks its thread until bytes arrive
    public override int Read(byte[] buffer, int offset, int count)
        => this.ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();


    protected override void Dispose(bool disposing)
    {
        if (disposing)
            this.file.Release();
        base.Dispose(disposing);
    }


    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
