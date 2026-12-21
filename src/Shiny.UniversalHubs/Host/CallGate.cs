using System.Diagnostics;

namespace Shiny.UniversalHubs;

/// <summary>
/// How many calls one client may have running at once. The next ones wait their turn, in the order they arrived, and past
/// that they are refused - so one client can't pile up unlimited work.
/// </summary>
internal sealed class CallGate(int? limit, int maxWaiting)
{
    readonly object gate = new();
    readonly LinkedList<CallSlot> waiting = new();
    int running;


    /// <summary>
    /// Takes the next place in line. Call it as the call arrives - before anything asynchronous - so places are in
    /// arrival order. Dispose the slot when the call is over, whether or not it ever ran.
    /// </summary>
    public CallSlot Queue()
    {
        var slot = new CallSlot(this);
        lock (this.gate)
        {
            if (limit == null || this.running < limit)
            {
                this.running++;
                slot.Run();
            }
            else if (this.waiting.Count < maxWaiting)
            {
                slot.Node = this.waiting.AddLast(slot);
            }
            else
            {
                slot.Refuse(new HubRemoteException(
                    HubRemoteException.TooManyCalls,
                    $"Too many calls at once - {limit} may run and {maxWaiting} wait for each client"
                ));
            }
        }
        return slot;
    }


    /// <summary>
    /// A slot for a call that isn't let in at all
    /// </summary>
    public CallSlot Refuse(string reason)
    {
        var slot = new CallSlot(this);
        slot.Refuse(new HubRemoteException(HubRemoteException.TooManyCalls, reason));
        return slot;
    }


    internal void Release(CallSlot slot)
    {
        lock (this.gate)
        {
            if (slot.Node is { } node)
            {
                // gave up while it waited
                this.waiting.Remove(node);
                slot.Node = null;
            }
            else if (slot.IsRunning)
            {
                slot.IsRunning = false;
                if (this.waiting.First is { } next)
                {
                    this.waiting.RemoveFirst();
                    next.Value.Node = null;
                    next.Value.Run();
                }
                else
                {
                    this.running--;
                }
            }
        }
    }
}


internal sealed class CallSlot(CallGate gate) : IDisposable
{
    readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal LinkedListNode<CallSlot>? Node { get; set; }
    internal bool IsRunning { get; set; }

    /// <summary>
    /// Completes when it is this call's turn - fails when there were too many already
    /// </summary>
    public Task Ready => this.ready.Task;

    internal void Run()
    {
        this.IsRunning = true;
        this.ready.TrySetResult();
    }

    internal void Refuse(Exception ex)
    {
        this.ready.TrySetException(ex);
        // seen here, so a call cancelled before it looks leaves no unobserved exception behind
        _ = this.ready.Task.Exception;
    }

    public void Dispose() => gate.Release(this);
}


/// <summary>
/// How many messages one client may send each second. It may use a second's worth at once, and then gets it back evenly.
/// </summary>
internal sealed class RateLimit(int? perSecond)
{
    readonly object gate = new();
    double left = perSecond ?? 0;
    long refilled = Stopwatch.GetTimestamp();


    public bool TryTake()
    {
        if (perSecond is not { } limit)
            return true;

        lock (this.gate)
        {
            var now = Stopwatch.GetTimestamp();
            this.left = Math.Min(limit, this.left + Stopwatch.GetElapsedTime(this.refilled, now).TotalSeconds * limit);
            this.refilled = now;
            if (this.left < 1)
                return false;

            this.left--;
            return true;
        }
    }
}
