using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Shiny.UniversalHubs.Protocol;

/// <summary>
/// Protocol models are always JSON via an internal source generated context - independent of the app's serializer
/// </summary>
internal static class ProtocolSerializer
{
    public static byte[] Serialize(HandshakeInfo value) => JsonSerializer.SerializeToUtf8Bytes(value, HubProtocolJsonContext.Default.HandshakeInfo);
    public static byte[] Serialize(HandshakeAck value) => JsonSerializer.SerializeToUtf8Bytes(value, HubProtocolJsonContext.Default.HandshakeAck);
    public static byte[] Serialize(RemoteError value) => JsonSerializer.SerializeToUtf8Bytes(value, HubProtocolJsonContext.Default.RemoteError);
    public static byte[] Serialize(DisconnectInfo value) => JsonSerializer.SerializeToUtf8Bytes(value, HubProtocolJsonContext.Default.DisconnectInfo);
    public static byte[] Serialize(RenameInfo value) => JsonSerializer.SerializeToUtf8Bytes(value, HubProtocolJsonContext.Default.RenameInfo);
    public static byte[] Serialize(ResumeInfo value) => JsonSerializer.SerializeToUtf8Bytes(value, HubProtocolJsonContext.Default.ResumeInfo);

    public static HandshakeInfo ReadHandshake(ReadOnlyMemory<byte> data) => Read(data, HubProtocolJsonContext.Default.HandshakeInfo);
    public static HandshakeAck ReadHandshakeAck(ReadOnlyMemory<byte> data) => Read(data, HubProtocolJsonContext.Default.HandshakeAck);
    public static ResumeInfo ReadResume(ReadOnlyMemory<byte> data) => Read(data, HubProtocolJsonContext.Default.ResumeInfo);
    public static RenameInfo ReadRename(ReadOnlyMemory<byte> data) => Read(data, HubProtocolJsonContext.Default.RenameInfo);
    public static RemoteError ReadError(ReadOnlyMemory<byte> data) => Read(data, HubProtocolJsonContext.Default.RemoteError);

    /// <summary>
    /// Goodbye is goodbye: one whose reason can't be read has none
    /// </summary>
    public static DisconnectInfo ReadDisconnect(ReadOnlyMemory<byte> data)
    {
        try
        {
            return data.Length == 0 ? new DisconnectInfo(null) : Read(data, HubProtocolJsonContext.Default.DisconnectInfo);
        }
        catch (Exception ex) when (ex is JsonException or HubProtocolException)
        {
            return new DisconnectInfo(null);
        }
    }


    // "null" is JSON too
    static T Read<T>(ReadOnlyMemory<byte> data, JsonTypeInfo<T> type) where T : class
        => JsonSerializer.Deserialize(data.Span, type) ?? throw new HubProtocolException($"An empty {typeof(T).Name}");
}
