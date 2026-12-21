namespace Shiny.UniversalHubs;

/// <summary>
/// The host's running clock, as this client sees it: what the host's clock says right now, give or take half the
/// difference between the ways there and back. It never jumps back once synced, and starts anywhere: it isn't the time of day.
/// A game's ticks are on the same clock (<c>GameTick.Time</c>).
/// </summary>
/// <remarks>
/// From <see cref="IUniversalHubClient{TContract}.Clock"/>, which measures it while the client is connected, from the first
/// time it is asked for. A host that doesn't answer pings leaves it on this device's own clock.
/// </remarks>
public sealed class HubClock
{
    const int Kept = 10;
    // how fast the clock may be put right without anybody noticing
    const double Slew = 0.05;
    static readonly TimeSpan Jump = TimeSpan.FromMilliseconds(250);

    readonly Func<TimeSpan> local;
    readonly object gate = new();
    readonly Queue<(TimeSpan RoundTrip, TimeSpan Offset)> samples = new();
    TimeSpan offset;
    TimeSpan target;
    TimeSpan slewedAt;
    TimeSpan? previous;
    TimeSpan last;


    internal HubClock(Func<TimeSpan>? local = null) => this.local = local ?? (() => DeviceClock.Elapsed);


    /// <summary>
    /// The host's clock now
    /// </summary>
    public TimeSpan Now
    {
        get
        {
            lock (this.gate)
            {
                var now = this.local();
                var most = (now - this.slewedAt) * Slew;
                this.slewedAt = now;
                var wrong = this.target - this.offset;
                this.offset += wrong > most ? most : wrong < -most ? -most : wrong;
                return this.last = Later(this.last, now + this.offset);
            }
        }
    }

    /// <summary>
    /// Whether the host's clock was measured on this connection
    /// </summary>
    public bool IsSynced
    {
        get
        {
            lock (this.gate)
                return this.samples.Count > 0;
        }
    }

    /// <summary>
    /// The latest round trip to the host, zero until one was measured
    /// </summary>
    public TimeSpan RoundTrip { get; private set; }

    /// <summary>
    /// How much round trips differ from one to the next, on average
    /// </summary>
    public TimeSpan Jitter { get; private set; }


    static TimeSpan Later(TimeSpan a, TimeSpan b) => a > b ? a : b;


    /// <summary>
    /// Another connection, maybe to another host
    /// </summary>
    internal void Reset()
    {
        lock (this.gate)
        {
            this.samples.Clear();
            this.previous = null;
            this.RoundTrip = this.Jitter = TimeSpan.Zero;
        }
    }


    /// <summary>
    /// The host's clock said <paramref name="host"/> somewhere between <paramref name="sent"/> and now
    /// </summary>
    internal void Measured(TimeSpan sent, TimeSpan host)
    {
        lock (this.gate)
        {
            var now = this.local();
            var roundTrip = now - sent;
            var isFirst = this.samples.Count == 0;
            this.samples.Enqueue((roundTrip, host + roundTrip / 2 - now));
            if (this.samples.Count > Kept)
                this.samples.Dequeue();

            // the shortest trip says it best: a longer one waited somewhere, on one of the ways
            this.target = this.samples.MinBy(x => x.RoundTrip).Offset;
            if (isFirst || (this.target - this.offset).Duration() > Jump)
            {
                this.offset = this.target;
                this.slewedAt = now;
                // once synced it never goes back: a jump back waits for the time to catch up
                if (isFirst)
                    this.last = TimeSpan.MinValue;
            }

            if (this.previous is { } before)
                this.Jitter += ((roundTrip - before).Duration() - this.Jitter) / 8;
            this.previous = roundTrip;
            this.RoundTrip = roundTrip;
        }
    }
}
