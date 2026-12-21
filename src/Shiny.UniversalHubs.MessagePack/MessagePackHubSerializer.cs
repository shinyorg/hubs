using System.Buffers;
using MessagePack;

namespace Shiny.UniversalHubs;

/// <summary>
/// Hub arguments, results and pushes as MessagePack. Use it for one transport
/// (<c>hub.Serializer&lt;BleHostTransport&gt;(new MessagePackHubSerializer())</c> and the client's
/// <c>o.Serializer&lt;BleClientTransport&gt;(...)</c>), one hub, or the whole app. A side without it falls back to JSON.
/// </summary>
/// <remarks>
/// Formatters come from MessagePack's source generator only, so it works under Native AOT. Mark contract types
/// <c>[MessagePackObject]</c>, and declare a type that is only ever a whole argument or result - a <c>List&lt;Player&gt;</c>, a
/// <c>Player[]</c> - with <c>[MessagePackSerializable&lt;List&lt;Player&gt;&gt;]</c> on any partial class.
/// </remarks>
public sealed class MessagePackHubSerializer : IHubSerializer
{
    public const string FormatName = "msgpack";

    readonly MessagePackSerializerOptions options;


    /// <param name="options">
    /// Null for <see cref="MessagePackSerializerOptions.DefaultAot"/>, refusing anything after the value. Options built on
    /// MessagePack's JIT resolver won't work in an app published with Native AOT.
    /// </param>
    public MessagePackHubSerializer(MessagePackSerializerOptions? options = null)
        => this.options = options ?? MessagePackSerializerOptions.DefaultAot with { RejectTrailingData = true };


    public string Name => FormatName;

    public byte[] Serialize<T>(T value) => MessagePackSerializer.Serialize(value, this.options);
    public void Serialize<T>(T value, IBufferWriter<byte> output) => MessagePackSerializer.Serialize(output, value, this.options);
    public T Deserialize<T>(ReadOnlySpan<byte> data) => MessagePackSerializer.Deserialize<T>(data, this.options)!;
}
