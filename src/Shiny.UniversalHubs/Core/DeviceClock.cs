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
    /// Null when the answer has none, or one no clock shows
    /// </summary>
    public static TimeSpan? Read(ReadOnlySpan<byte> answer)
    {
        if (answer.Length < sizeof(long))
            return null;

        var microseconds = BinaryPrimitives.ReadInt64LittleEndian(answer);
        return microseconds is >= 0 and < Longest ? TimeSpan.FromMicroseconds(microseconds) : null;
    }

    // a thousand years: far from where adding to it could go wrong
    const long Longest = 1000L * 365 * 24 * 3600 * 1_000_000;
}
