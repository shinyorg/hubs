namespace Shiny.UniversalHubs;

/// <summary>
/// The host's calls to one client that are waiting for its answer - a transport's channel keeps one, completes calls as
/// answers arrive, and fails the rest when the link goes
/// </summary>
internal sealed class PendingClientCalls
{
    readonly Dictionary<uint, TaskCompletionSource<ReadOnlyMemory<byte>>> pending = new();
    uint nextId;
    Exception? closed;


    /// <summary>
    /// Takes a new call id and the task its answer completes. <paramref name="cancel"/> runs (with the id) when
    /// <paramref name="cancellationToken"/> fires before the answer - the transport tells the client to stop.
    /// </summary>
    public (uint Id, Task<ReadOnlyMemory<byte>> Answer) Start(Action<uint> cancel, CancellationToken cancellationToken, uint mask = UInt32.MaxValue)
    {
        var tcs = new TaskCompletionSource<ReadOnlyMemory<byte>>(TaskCreationOptions.RunContinuationsAsynchronously);
        uint id;
        lock (this.pending)
        {
            if (this.closed != null)
                throw this.closed;

            do
            {
                id = ++this.nextId & mask;
            }
            while (id == 0 || this.pending.ContainsKey(id));
            this.pending[id] = tcs;
        }

        if (cancellationToken.CanBeCanceled)
        {
            var registration = cancellationToken.Register(() =>
            {
                if (this.Remove(id) is { } waiting)
                {
                    waiting.TrySetCanceled(cancellationToken);
                    cancel(id);
                }
            });
            _ = tcs.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);
        }
        return (id, tcs.Task);
    }


    /// <summary>
    /// The call never went out - forget it
    /// </summary>
    public void Abandon(uint id) => this.Remove(id);


    public void Complete(uint id, ReadOnlyMemory<byte> answer) => this.Remove(id)?.TrySetResult(answer.ToArray());

    public void Fail(uint id, Exception exception) => this.Remove(id)?.TrySetException(exception);


    /// <summary>
    /// The link is gone - every waiting call fails, and new ones are refused
    /// </summary>
    public void Close(Exception exception)
    {
        List<TaskCompletionSource<ReadOnlyMemory<byte>>> waiting;
        lock (this.pending)
        {
            this.closed ??= exception;
            waiting = this.pending.Values.ToList();
            this.pending.Clear();
        }
        foreach (var tcs in waiting)
            tcs.TrySetException(exception);
    }


    /// <summary>
    /// The link went but the connection may come back on another - waiting calls fail, new ones are still allowed
    /// </summary>
    public void FailAll(Exception exception)
    {
        List<TaskCompletionSource<ReadOnlyMemory<byte>>> waiting;
        lock (this.pending)
        {
            waiting = this.pending.Values.ToList();
            this.pending.Clear();
        }
        foreach (var tcs in waiting)
            tcs.TrySetException(exception);
    }


    TaskCompletionSource<ReadOnlyMemory<byte>>? Remove(uint id)
    {
        lock (this.pending)
            return this.pending.Remove(id, out var tcs) ? tcs : null;
    }
}
