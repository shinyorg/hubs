namespace Shiny.UniversalHubs;

/// <summary>
/// Unsigned integers in 1 to 5 bytes: 7 bits each, the lowest first, the top bit set while more follow
/// </summary>
internal static class VarInt
{
    public const int MaxSize = 5;


    public static int Size(uint value)
    {
        var size = 1;
        while (value >= 0x80)
        {
            value >>= 7;
            size++;
        }
        return size;
    }


    public static int Write(Span<byte> output, uint value)
    {
        var at = 0;
        while (value >= 0x80)
        {
            output[at++] = (byte)(value | 0x80);
            value >>= 7;
        }
        output[at++] = (byte)value;
        return at;
    }


    /// <summary>
    /// Reads at <paramref name="at"/> and moves it past the value - false when it is cut off or doesn't fit
    /// </summary>
    public static bool TryRead(ReadOnlySpan<byte> input, ref int at, out uint value)
    {
        value = 0;
        for (var shift = 0; shift < 35 && at < input.Length; shift += 7)
        {
            var next = input[at++];
            // the fifth byte only has room for four bits
            if (shift == 28 && next > 0x0F)
                return false;

            value |= (uint)(next & 0x7F) << shift;
            if (next < 0x80)
                return true;
        }
        return false;
    }
}
