namespace Shiny.UniversalHubs.Protocol;

/// <summary>
/// Rebuilds logical messages from frames for a single peer. Not thread safe - feed it from one place per peer.
/// </summary>
public sealed class MessageReassembler(
    int maxPayloadSize,
    TimeSpan timeout,
    int maxPartialMessages = 16,
    TimeProvider? timeProvider = null
)
{
    readonly TimeProvider time = timeProvider ?? TimeProvider.System;
    readonly Dictionary<ushort, Partial> partials = new();


    public int PendingCount => this.partials.Count;


    /// <summary>
    /// The two sides agreed on compression - a compressed message is refused otherwise
    /// </summary>
    internal bool TakesCompressed { get; set; }


    /// <summary>
    /// Adds a frame. Returns the message once its last frame arrives, otherwise null.
    /// Throws <see cref="HubProtocolException"/> (with the offending message id when known) for bad frames - the partial message is dropped.
    /// </summary>
    public HubMessage? Add(ReadOnlySpan<byte> frame)
    {
        this.PurgeExpired();
        var header = FrameCodec.ReadHeader(frame);
        var chunk = frame[header.HeaderSize..];

        if (header.IsFirst)
        {
            // a new first frame for an id in flight replaces it - the sender gave up on the old one
            this.partials.Remove(header.MessageId);

            if (header.TotalLength > maxPayloadSize + 256)
                throw new HubProtocolException($"Message {header.MessageId} is {header.TotalLength} bytes which exceeds the {maxPayloadSize} byte limit", header.MessageId);

            if (header.TotalLength < chunk.Length)
                throw new HubProtocolException($"Message {header.MessageId} first frame is larger than its declared length", header.MessageId);

            if (header.IsLast)
            {
                if (chunk.Length != header.TotalLength)
                    throw new HubProtocolException($"Message {header.MessageId} ended before its declared length", header.MessageId);

                return FrameCodec.ParseBody(header.Kind, header.MessageId, chunk.ToArray(), this.TakesCompressed ? maxPayloadSize : 0);
            }

            if (this.partials.Count >= maxPartialMessages)
                throw new HubProtocolException("Too many partial messages in flight", header.MessageId);

            var started = new Partial(header.Kind, (int)header.TotalLength, this.time.GetUtcNow());
            started.Append(chunk);
            this.partials[header.MessageId] = started;
            return null;
        }

        if (!this.partials.TryGetValue(header.MessageId, out var partial))
            throw new HubProtocolException($"Continuation frame for unknown message {header.MessageId}", header.MessageId);

        if (partial.Kind != header.Kind || partial.NextSequence != header.Sequence)
        {
            this.partials.Remove(header.MessageId);
            throw new HubProtocolException($"Out of order frame for message {header.MessageId} (expected {partial.NextSequence}, got {header.Sequence})", header.MessageId);
        }

        if (partial.Received + chunk.Length > partial.Total)
        {
            this.partials.Remove(header.MessageId);
            throw new HubProtocolException($"Message {header.MessageId} overflowed its declared length", header.MessageId);
        }

        partial.Append(chunk);
        partial.LastActivity = this.time.GetUtcNow();

        if (!header.IsLast)
            return null;

        this.partials.Remove(header.MessageId);
        if (partial.Received != partial.Total)
            throw new HubProtocolException($"Message {header.MessageId} ended before its declared length", header.MessageId);

        return FrameCodec.ParseBody(header.Kind, header.MessageId, partial.Body, this.TakesCompressed ? maxPayloadSize : 0);
    }


    public void Clear() => this.partials.Clear();


    void PurgeExpired()
    {
        if (this.partials.Count == 0)
            return;

        var now = this.time.GetUtcNow();
        foreach (var pair in this.partials.ToList())
        {
            if (now - pair.Value.LastActivity > timeout)
                this.partials.Remove(pair.Key);
        }
    }


    sealed class Partial(FrameKind kind, int total, DateTimeOffset lastActivity)
    {
        // it grows with what arrives: a length is only what the other side says, and costs it nothing to say
        const int FirstSize = 4096;

        public FrameKind Kind { get; } = kind;
        public int Total { get; } = total;

        /// <summary>
        /// Exactly the message once everything has been received
        /// </summary>
        public byte[] Body { get; private set; } = [];
        public int Received { get; private set; }
        public ushort NextSequence { get; private set; }
        public DateTimeOffset LastActivity { get; set; } = lastActivity;


        public void Append(ReadOnlySpan<byte> chunk)
        {
            var needed = this.Received + chunk.Length;
            if (needed > this.Body.Length)
            {
                var larger = new byte[Math.Min(this.Total, Math.Max(needed, Math.Max(FirstSize, this.Body.Length * 2)))];
                this.Body.AsSpan(0, this.Received).CopyTo(larger);
                this.Body = larger;
            }
            chunk.CopyTo(this.Body.AsSpan(this.Received));
            this.Received = needed;
            this.NextSequence++;
        }
    }
}
