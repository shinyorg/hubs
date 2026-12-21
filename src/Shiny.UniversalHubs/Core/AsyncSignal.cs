using System.Threading.Tasks.Sources;

namespace Shiny.UniversalHubs;

/// <summary>
/// Wakes one waiter, without allocating anything for each wait. Set before anyone waits, the next wait completes at once.
/// </summary>
internal sealed class AsyncSignal : IValueTaskSource
{
    readonly object gate = new();
    ManualResetValueTaskSourceCore<bool> source = new() { RunContinuationsAsynchronously = true };
    bool set;
    bool waiting;


    public void Set()
    {
        lock (this.gate)
        {
            if (!this.waiting)
            {
                this.set = true;
                return;
            }
            this.waiting = false;
        }
        // outside the gate; nobody can wait again before this wait has completed
        this.source.SetResult(true);
    }


    /// <summary>
    /// Completes with the next <see cref="Set"/>. One waiter at a time, and each wait is awaited once.
    /// </summary>
    public ValueTask Wait()
    {
        lock (this.gate)
        {
            if (this.waiting)
                throw new InvalidOperationException("Only one can wait at a time");

            if (this.set)
            {
                this.set = false;
                return ValueTask.CompletedTask;
            }
            this.source.Reset();
            this.waiting = true;
            return new ValueTask(this, this.source.Version);
        }
    }


    void IValueTaskSource.GetResult(short token) => this.source.GetResult(token);
    ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => this.source.GetStatus(token);
    void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        => this.source.OnCompleted(continuation, state, token, flags);
}
