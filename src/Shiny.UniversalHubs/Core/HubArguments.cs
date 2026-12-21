using System.Buffers;
using System.Buffers.Binary;
using System.ComponentModel;

namespace Shiny.UniversalHubs;

/// <summary>
/// Writes hub method/push arguments: <c>[count:1]</c> then <c>count x ([length:4][value])</c>.
/// Each value is serialized with its static type so the serializer stays AOT friendly, and only when the message is sent:
/// a push goes out in the format of each client it reaches. Used by generated code.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class HubArgumentWriter(IHubSerializer serializer)
{
    // linked rather than in a list: most calls have one or two, and a game makes hundreds a second
    Argument? first;
    Argument? last;
    int count;
    IHubSerializer? encodedWith;
    byte[] encoded = [];
    List<HubLane>? lanes;

    public HubArgumentWriter Write<T>(T value) => this.Add(new Argument<T>(value));


    /// <summary>
    /// Adds a value that is already serialized - exactly as <see cref="IHubSerializer"/> wrote it. For hubs dispatched by
    /// name (IHubHandler), which never see the values' types.
    /// </summary>
    public HubArgumentWriter WriteSerialized(ReadOnlySpan<byte> value) => this.Add(new SerializedArgument(value.ToArray()));


    HubFile? file;


    /// <summary>
    /// Adds a file: its handle travels here, its bytes beside the call
    /// </summary>
    public HubArgumentWriter WriteFile(HubFile? file)
    {
        this.HasLanes = true;
        this.IsDurable |= file?.CanResume == true;
        this.file = file ?? this.file;
        return this.Add(new LaneArgument((lanes, _) => file?.Send(lanes)));
    }


    /// <summary>
    /// Adds media: its handle travels here, its packets beside the call
    /// </summary>
    public HubArgumentWriter WriteMedia(HubMedia? media)
    {
        this.HasLanes = true;
        return this.Add(new LaneArgument((lanes, _) => media?.Offer(lanes)));
    }


    /// <summary>
    /// Adds a stream of the caller's: its handle travels here, its items beside the call
    /// </summary>
    public HubArgumentWriter WriteStream<T>(IAsyncEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        this.HasLanes = this.HasStream = true;
        return this.Add(new LaneArgument((lanes, format) => HubStreamLane.Send(lanes, items, format)));
    }


    /// <summary>
    /// Some arguments travel on lanes, so this goes to one place, once
    /// </summary>
    internal bool HasLanes { get; private set; }
    internal bool HasStream { get; private set; }

    /// <summary>
    /// A file that carries on after a dropped link: the call has to as well
    /// </summary>
    internal bool IsDurable { get; private set; }

    /// <summary>
    /// The lanes the arguments went on
    /// </summary>
    internal IReadOnlyList<HubLane> Lanes => this.lanes ?? [];


    public byte[] ToArray() => this.ToArray(serializer);


    /// <summary>
    /// The arguments for one connection, each lane argument on a lane of its own there
    /// </summary>
    internal byte[] ToArray(IHubSerializer format, HubLanes connection)
    {
        if (!this.HasLanes)
            return this.ToArray(format);
        if (this.lanes != null)
            throw new InvalidOperationException("Files, media and streams are sent once");

        this.lanes = new();
        try
        {
            return this.Encode(format, connection);
        }
        catch (Exception ex)
        {
            this.StopLanes(ex);
            throw;
        }
    }


    /// <summary>
    /// The call was answered: a file the other side has all of says so - its last progress, its
    /// <see cref="HubFile.Completion"/> - before the caller goes on
    /// </summary>
    internal ValueTask FileSettled() => this.file is { } sent && this.Lanes.Any(x => x.Kind == HubLaneKind.File && x.IsOver)
        ? sent.Settled()
        : default;


    /// <summary>
    /// The call failed or was given up: what it was sending goes no further
    /// </summary>
    internal void StopLanes(Exception reason)
    {
        foreach (var lane in this.Lanes)
            lane.Fail(reason);
    }


    /// <summary>
    /// The arguments in one format. Asked again for the same one, it returns the same bytes.
    /// </summary>
    internal byte[] ToArray(IHubSerializer format)
    {
        if (ReferenceEquals(this.encodedWith, format))
            return this.encoded;
        if (this.HasLanes)
            throw new HubException("Files, media and streams go to one connection - not in a push");

        this.encoded = this.Encode(format, null);
        this.encodedWith = format;
        return this.encoded;
    }


    byte[] Encode(IHubSerializer format, HubLanes? connection)
    {
        using var buffer = new PooledBuffer();
        buffer.GetSpan(1)[0] = (byte)this.count;
        buffer.Advance(1);
        for (var value = this.first; value != null; value = value.Next)
        {
            var start = buffer.Length;
            buffer.GetSpan(4);
            buffer.Advance(4);
            if (value is LaneArgument lane)
                this.OpenLane(lane, format, connection!, buffer);
            else
                value.Write(format, buffer);
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.Written[start..], (uint)(buffer.Length - start - 4));
        }
        return buffer.Written.ToArray();
    }


    void OpenLane(LaneArgument argument, IHubSerializer format, HubLanes connection, IBufferWriter<byte> output)
    {
        // null leaves the value empty
        if (argument.Open(connection, format) is { } opened)
        {
            this.lanes!.Add(opened.Lane);
            output.Write(opened.Handle.ToBytes());
        }
    }


    HubArgumentWriter Add(Argument value)
    {
        if (this.count == byte.MaxValue)
            throw new HubException($"A hub call can have at most {byte.MaxValue} arguments");

        if (this.last == null)
            this.first = value;
        else
            this.last.Next = value;
        this.last = value;
        this.count++;
        this.encodedWith = null;
        return this;
    }


    public static byte[] Empty { get; } = [0];


    abstract class Argument
    {
        public Argument? Next { get; set; }
        public abstract void Write(IHubSerializer serializer, IBufferWriter<byte> output);
    }

    sealed class Argument<T>(T value) : Argument
    {
        public override void Write(IHubSerializer serializer, IBufferWriter<byte> output) => serializer.Serialize(value, output);
    }

    sealed class LaneArgument(Func<HubLanes, IHubSerializer, (HubLaneHandle Handle, HubLane Lane)?> open) : Argument
    {
        public (HubLaneHandle Handle, HubLane Lane)? Open(HubLanes lanes, IHubSerializer format) => open(lanes, format);
        public override void Write(IHubSerializer serializer, IBufferWriter<byte> output) => throw new NotSupportedException();
    }

    sealed class SerializedArgument(byte[] value) : Argument
    {
        public override void Write(IHubSerializer serializer, IBufferWriter<byte> output) => output.Write(value);
    }
}


/// <summary>
/// Reads arguments written by <see cref="HubArgumentWriter"/>. Used by generated code.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class HubArgumentReader
{
    readonly IHubSerializer serializer;
    readonly ReadOnlyMemory<byte> data;
    readonly HubLanes? lanes;
    // what has to be let go of once the method is done
    List<HubFile>? files;
    List<HubLane>? streams;
    List<HubMedia>? media;
    int offset;
    int read;


    public HubArgumentReader(IHubSerializer serializer, ReadOnlyMemory<byte> data) : this(serializer, data, null)
    {
    }


    internal HubArgumentReader(IHubSerializer serializer, ReadOnlyMemory<byte> data, HubLanes? lanes)
    {
        this.lanes = lanes;
        this.serializer = serializer;
        this.data = data;
        if (data.Length == 0)
        {
            this.Count = 0;
        }
        else
        {
            this.Count = data.Span[0];
            this.offset = 1;
        }
    }


    public int Count { get; }


    /// <summary>
    /// Throws when the caller sent a different number of arguments than the method declares (mismatched contract versions)
    /// </summary>
    public HubArgumentReader Expect(int count, string member)
    {
        if (this.Count != count)
            throw new HubProtocolException($"'{member}' expects {count} argument(s) but {this.Count} were sent - are both sides using the same contract?");

        return this;
    }


    HubLanes Lanes => this.lanes ?? throw new HubException("This connection can't carry files, media or streams");


    /// <summary>
    /// A file the caller sends. It is let go of once the call is done.
    /// </summary>
    public HubFile? ReadFile()
    {
        if (HubLaneHandle.Read(this.ReadSerialized()) is not { } handle)
            return null;

        var file = HubFile.Receive(this.Lanes, handle);
        (this.files ??= new()).Add(file);
        return file;
    }


    /// <summary>
    /// The caller's media. It stays open after the call.
    /// </summary>
    public HubMedia? ReadMedia()
    {
        if (HubLaneHandle.Read(this.ReadSerialized()) is not { } handle)
            return null;

        var opened = HubMedia.Join(this.Lanes, handle);
        (this.media ??= new()).Add(opened);
        return opened;
    }


    /// <summary>
    /// A stream the caller sends. It is stopped once the call is done.
    /// </summary>
    public IAsyncEnumerable<T> ReadStream<T>()
    {
        var handle = HubLaneHandle.Read(this.ReadSerialized()) ?? throw new HubProtocolException("A stream argument can't be null");
        var lane = this.Lanes.Join(handle.Lane, HubLaneKind.Stream, false);
        (this.streams ??= new()).Add(lane);
        return HubStreamLane.Read<T>(lane, this.serializer);
    }


    // a result nobody claims in this time is let go: the caller may have stopped waiting
    static readonly TimeSpan ClaimTimeout = TimeSpan.FromSeconds(60);


    /// <summary>
    /// Sends a file as the call's result
    /// </summary>
    public byte[] SendFile(HubFile? file) => file == null ? [] : Offer(file.Send(this.Lanes));


    /// <summary>
    /// Opens media as the call's result
    /// </summary>
    public byte[] SendMedia(HubMedia? opened) => opened == null ? [] : Offer(opened.Offer(this.Lanes));


    static byte[] Offer((HubLaneHandle Handle, HubLane Lane) offered)
    {
        _ = offered.Lane.ExpireUnclaimed(ClaimTimeout);
        return offered.Handle.ToBytes();
    }


    /// <summary>
    /// The method is done: files and streams it didn't read to the end are stopped. Media stays open unless it failed.
    /// </summary>
    internal void Release(Exception? failure)
    {
        foreach (var file in this.files?.Where(x => !x.IsSent) ?? [])
            file.Release();
        foreach (var lane in this.streams ?? [])
            lane.Stop();
        if (failure != null)
        {
            foreach (var opened in this.media ?? [])
                _ = opened.DisposeAsync().AsTask();
        }
    }


    public T Read<T>() => this.serializer.Deserialize<T>(this.ReadSerialized().Span);


    /// <summary>
    /// The next value exactly as the caller's <see cref="IHubSerializer"/> wrote it - for hubs dispatched by name
    /// (IHubHandler), which never see the values' types
    /// </summary>
    public ReadOnlyMemory<byte> ReadSerialized()
    {
        if (this.read >= this.Count)
            throw new HubProtocolException("Read past the last argument");

        var span = this.data.Span;
        if (4 > span.Length - this.offset)
            throw new HubProtocolException("Argument header is truncated");

        // compared as unsigned against what is left, so a huge length can't overflow past the check
        var length = BinaryPrimitives.ReadUInt32LittleEndian(span[this.offset..]);
        this.offset += 4;
        if (length > (uint)(span.Length - this.offset))
            throw new HubProtocolException("Argument value is truncated");

        var value = this.data.Slice(this.offset, (int)length);
        this.offset += (int)length;
        this.read++;
        return value;
    }
}
