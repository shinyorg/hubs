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

    public HubArgumentWriter Write<T>(T value) => this.Add(new Argument<T>(value));


    /// <summary>
    /// Adds a value that is already serialized - exactly as <see cref="IHubSerializer"/> wrote it. For hubs dispatched by
    /// name (IHubHandler), which never see the values' types.
    /// </summary>
    public HubArgumentWriter WriteSerialized(ReadOnlySpan<byte> value) => this.Add(new SerializedArgument(value.ToArray()));


    public byte[] ToArray() => this.ToArray(serializer);


    /// <summary>
    /// The arguments in one format. Asked again for the same one, it returns the same bytes.
    /// </summary>
    internal byte[] ToArray(IHubSerializer format)
    {
        if (ReferenceEquals(this.encodedWith, format))
            return this.encoded;

        using var buffer = new PooledBuffer();
        buffer.GetSpan(1)[0] = (byte)this.count;
        buffer.Advance(1);
        for (var value = this.first; value != null; value = value.Next)
        {
            var start = buffer.Length;
            buffer.GetSpan(4);
            buffer.Advance(4);
            value.Write(format, buffer);
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.Written[start..], (uint)(buffer.Length - start - 4));
        }
        this.encoded = buffer.Written.ToArray();
        this.encodedWith = format;
        return this.encoded;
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
    int offset;
    int read;


    public HubArgumentReader(IHubSerializer serializer, ReadOnlyMemory<byte> data)
    {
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
