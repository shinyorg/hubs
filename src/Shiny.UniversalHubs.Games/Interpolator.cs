namespace Shiny.UniversalHubs;

/// <summary>
/// Turns state that arrives a few times a second into one for every display frame. It shows the host's game a moment late, so
/// there is nearly always a newer state to move towards, and it moves at the same speed however unevenly states arrive.
/// <code>
/// var view = new Interpolator&lt;Snapshot&gt;(client.Clock, Snapshot.Lerp, x =&gt; x.Time);
/// arena.World += view.Add;
///
/// // every display frame
/// renderer.Draw(view.Now);
/// </code>
/// Add states and read <see cref="Now"/> from any thread.
/// </summary>
/// <param name="clock">The client's <see cref="IUniversalHubClient{TContract}.Clock"/></param>
/// <param name="lerp">
/// The state between two: <c>lerp(from, to, amount)</c>, with an amount from 0 (from) to 1 (to). Whatever can't be half way, such as
/// a player who isn't in both, comes from one of them.
/// </param>
/// <param name="time">
/// When the host made a state - its <see cref="GameTick.Time"/>, sent along with it. Without this it is when the state arrived, which
/// is less smooth on a bad network.
/// </param>
public sealed class Interpolator<T>(HubClock clock, Func<T, T, double, T> lerp, Func<T, TimeSpan>? time = null)
{
    const int Kept = 64;

    readonly object gate = new();
    readonly List<(TimeSpan Time, T State)> states = new();
    // how far behind states arrive, and how far apart they are
    double late;
    double apart;
    TimeSpan? delay;
    // the delay it draws with, on its way to the one it should have: a jump would show
    double? drawn;
    TimeSpan drawnAt;


    /// <summary>
    /// How far behind the host's game <see cref="Now"/> is. Unless you set it, it follows how unevenly states arrive.
    /// </summary>
    public TimeSpan Delay
    {
        get
        {
            lock (this.gate)
                return this.delay ?? TimeSpan.FromMilliseconds(this.late + this.apart);
        }
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.Zero);
            lock (this.gate)
                this.delay = value;
        }
    }


    /// <summary>
    /// A state arrived - for the contract's event: <c>arena.World += view.Add</c>. One older than the newest is ignored.
    /// </summary>
    public void Add(T state)
    {
        var now = clock.Now;
        var at = time?.Invoke(state) ?? now;
        lock (this.gate)
        {
            if (this.states.Count > 0 && at <= this.states[^1].Time)
            {
                // the clock was set to another host's, or the game started anew
                if (this.states[^1].Time - at < TimeSpan.FromSeconds(2))
                    return;
                this.Forget();
            }

            var behind = Math.Max(0, (now - at).TotalMilliseconds);
            // up at once, so the next late one is no surprise, and down slowly
            this.late = behind > this.late ? behind : this.late + (behind - this.late) * 0.02;
            if (this.states.Count > 0)
            {
                // a pause isn't a rhythm
                var gap = Math.Min((at - this.states[^1].Time).TotalMilliseconds, 500);
                this.apart = this.apart == 0 ? gap : gap > this.apart ? this.apart + (gap - this.apart) * 0.25 : this.apart + (gap - this.apart) * 0.05;
            }

            this.states.Add((at, state));
            if (this.states.Count > Kept)
                this.states.RemoveAt(0);
        }
    }


    /// <summary>
    /// The state to draw now - null (or default) before the first one. When no newer one came in time, the newest there is.
    /// </summary>
    public T? Now
    {
        get
        {
            var now = clock.Now;
            lock (this.gate)
            {
                if (this.states.Count == 0)
                    return default;

                var at = now - TimeSpan.FromMilliseconds(this.Ease(now));
                var next = this.states.FindIndex(x => x.Time > at);
                if (next == -1)
                    return this.states[^1].State;
                if (next == 0)
                    return this.states[0].State;

                var from = this.states[next - 1];
                var to = this.states[next];
                // nobody looks further back again
                if (next > 1)
                    this.states.RemoveRange(0, next - 1);
                return lerp(from.State, to.State, (at - from.Time) / (to.Time - from.Time));
            }
        }
    }


    // a tenth faster or slower than real time, until it is right - nobody sees that
    double Ease(TimeSpan now)
    {
        var wanted = this.delay?.TotalMilliseconds ?? this.late + this.apart;
        var most = Math.Max(0, (now - this.drawnAt).TotalMilliseconds) * 0.1;
        this.drawn = this.drawn is { } current ? current + Math.Clamp(wanted - current, -most, most) : wanted;
        this.drawnAt = now;
        return this.drawn.Value;
    }


    /// <summary>
    /// Forgets every state - for another match
    /// </summary>
    public void Clear()
    {
        lock (this.gate)
            this.Forget();
    }

    void Forget()
    {
        this.states.Clear();
        this.late = this.apart = 0;
        this.drawn = null;
    }
}
