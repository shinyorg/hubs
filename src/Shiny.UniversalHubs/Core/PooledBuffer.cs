using System.Buffers;

namespace Shiny.UniversalHubs;

/// <summary>
/// A growing buffer over pooled arrays whose earlier bytes can be filled in later (a length written once it is known)
/// </summary>
internal sealed class PooledBuffer(int capacity = 256) : IBufferWriter<byte>, IDisposable
{
    byte[] buffer = ArrayPool<byte>.Shared.Rent(capacity);

    public int Length { get; private set; }

    /// <summary>
    /// What has been written, to patch or copy - valid until the next write
    /// </summary>
    public Span<byte> Written => this.buffer.AsSpan(0, this.Length);

    /// <summary>
    /// What has been written, to send - valid until the next write
    /// </summary>
    public ReadOnlyMemory<byte> WrittenMemory => this.buffer.AsMemory(0, this.Length);

    /// <summary>
    /// Starts over, keeping the memory
    /// </summary>
    public void Clear() => this.Length = 0;

    public void Advance(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, this.buffer.Length - this.Length);
        this.Length += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        this.Reserve(sizeHint);
        return this.buffer.AsMemory(this.Length);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        this.Reserve(sizeHint);
        return this.buffer.AsSpan(this.Length);
    }

    public void Dispose()
    {
        var returned = this.buffer;
        this.buffer = [];
        this.Length = 0;
        if (returned.Length > 0)
            ArrayPool<byte>.Shared.Return(returned);
    }

    void Reserve(int sizeHint)
    {
        var needed = checked(this.Length + Math.Max(sizeHint, 1));
        if (needed <= this.buffer.Length)
            return;

        var larger = ArrayPool<byte>.Shared.Rent((int)Math.Min(Array.MaxLength, Math.Max(needed, this.buffer.Length * 2L)));
        this.Written.CopyTo(larger);
        ArrayPool<byte>.Shared.Return(this.buffer);
        this.buffer = larger;
    }
}
