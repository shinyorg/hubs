using System.Buffers.Binary;
using System.Diagnostics;

namespace Shiny.UniversalHubs;

/// <summary>
/// This device's running clock - it never jumps, and its zero means nothing to anyone else
/// </summary>
internal static class DeviceClock
{
    public static TimeSpan Elapsed => TimeSpan.FromMicroseconds(Microseconds);
    public static long Microseconds => (long)(Stopwatch.GetTimestamp() * (1_000_000.0 / Stopwatch.Frequency));


    /// <summary>
    /// The clock as a ping's answer carries it
    /// </summary>
    public static byte[] Now()
    {
        var clock = new byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(clock, Microseconds);
        return clock;
    }


    /// <summary>
    /// Null when the answer has none
    /// </summary>
    public static TimeSpan? Read(ReadOnlySpan<byte> answer)
        => answer.Length < sizeof(long) ? null : TimeSpan.FromMicroseconds(BinaryPrimitives.ReadInt64LittleEndian(answer));
}
