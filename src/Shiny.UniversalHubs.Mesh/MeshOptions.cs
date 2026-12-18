namespace Shiny.UniversalHubs;

/// <summary>
/// How a node behaves in the mesh - <c>mesh.Configure(o => ...)</c>
/// </summary>
public sealed class MeshOptions
{
    /// <summary>
    /// The most links a node keeps, both ways. A full node still takes one from a node with no links at all, dropping a
    /// neighbour that has others.
    /// </summary>
    public int MaxNeighbors { get; set; } = 4;

    /// <summary>
    /// How many links a message may cross, unless its topic says otherwise (1-255)
    /// </summary>
    public int DefaultTtl { get; set; } = 8;

    /// <summary>
    /// How long a message that came early (an earlier one of its author's is missing) waits for the gap to fill before it
    /// is handed over anyway. The first message heard from an author waits too, unless it is the author's first.
    /// </summary>
    public TimeSpan OrderingWindow { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long SendTo, Ask, a file piece or a media channel opening keeps trying
    /// </summary>
    public TimeSpan DeliveryTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The wait before the first retry; each one after waits twice as long, up to 8 times this
    /// </summary>
    public TimeSpan RetryInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How many broadcasts are kept for neighbours that link up later
    /// </summary>
    public int StoreCapacity { get; set; } = 1000;

    /// <summary>
    /// How long a broadcast is kept for neighbours that link up later
    /// </summary>
    public TimeSpan StoreLifetime { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// How long a learned route is trusted without traffic confirming it
    /// </summary>
    public TimeSpan RouteLifetime { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How long a trust decision (<see cref="IMeshTrust"/>) is kept
    /// </summary>
    public TimeSpan TrustLifetime { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The size of a file piece - each is one message, acked
    /// </summary>
    public int FileChunkSize { get; set; } = 16 * 1024;

    /// <summary>
    /// How many file pieces may wait for their acks at once
    /// </summary>
    public int FileWindow { get; set; } = 8;

    /// <summary>
    /// How long a file being received may go without a piece before it is dropped
    /// </summary>
    public TimeSpan FileIdleTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// The clock - tests swap it
    /// </summary>
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    /// <summary>
    /// How often retries, waits and dialing are looked at
    /// </summary>
    internal TimeSpan TickInterval { get; set; } = TimeSpan.FromMilliseconds(100);


    internal void Validate()
    {
        if (this.MaxNeighbors < 1)
            throw new InvalidOperationException("MaxNeighbors must be at least 1");
        if (this.DefaultTtl is < 1 or > 255)
            throw new InvalidOperationException("DefaultTtl must be 1-255");
        if (this.FileChunkSize is < 1024 or > 128 * 1024)
            throw new InvalidOperationException("FileChunkSize must be 1 KB - 128 KB");
        if (this.FileWindow < 1)
            throw new InvalidOperationException("FileWindow must be at least 1");
        if (this.StoreCapacity < 0)
            throw new InvalidOperationException("StoreCapacity can't be negative");
        if (this.DeliveryTimeout <= TimeSpan.Zero || this.RetryInterval <= TimeSpan.Zero)
            throw new InvalidOperationException("DeliveryTimeout and RetryInterval must be positive");
    }
}
