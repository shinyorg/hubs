namespace Shiny.UniversalHubs.Protocol;

/// <summary>
/// A lane message in a <see cref="FrameKind.Lane"/> frame: <c>[HubLaneMessageKind:1][lane:varint][payload]</c>
/// </summary>
internal static class LaneFrame
{
    /// <summary>
    /// Small pieces: a GATT link carries a few kilobytes a second at worst, and calls wait behind each one
    /// </summary>
    public static HubLaneSettings Settings { get; } = new(4 * 1024, 16 * 1024);


    public static byte[] Encode(in HubLaneMessage message)
    {
        var data = new byte[1 + VarInt.Size(message.Lane) + message.Payload.Length];
        data[0] = (byte)message.Kind;
        var at = 1 + VarInt.Write(data.AsSpan(1), message.Lane);
        message.Payload.CopyTo(data.AsMemory(at));
        return data;
    }


    public static bool TryDecode(ReadOnlyMemory<byte> data, out HubLaneMessage message)
    {
        message = default;
        var at = 1;
        if (data.Length < 2 || !VarInt.TryRead(data.Span, ref at, out var lane))
            return false;

        message = new HubLaneMessage((HubLaneMessageKind)data.Span[0], lane, data[at..]);
        return true;
    }
}
