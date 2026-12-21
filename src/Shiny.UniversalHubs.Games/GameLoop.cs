using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs;

/// <summary>
/// Runs a match's work one piece at a time, on thread pool threads. It is the synchronization context of that work, so code
/// after an await comes back here too.
/// </summary>
internal sealed class GameLoop(ILogger? logger) : SynchronizationContext, IThreadPoolWorkItem
{
    readonly ConcurrentQueue<(SendOrPostCallback Work, object? State)> queue = new();
    int scheduled;


    public override void Post(SendOrPostCallback d, object? state)
    {
        this.queue.Enqueue((d, state));
        this.Schedule();
    }


    public override void Send(SendOrPostCallback d, object? state)
    {
        if (ReferenceEquals(Current, this))
        {
            d(state);
            return;
        }

        using var done = new ManualResetEventSlim();
        this.Post(
            x =>
            {
                try
                {
                    d(x);
                }
                finally
                {
                    done.Set();
                }
            },
            state
        );
        done.Wait();
    }


    public override SynchronizationContext CreateCopy() => this;


    void Schedule()
    {
        if (Interlocked.CompareExchange(ref this.scheduled, 1, 0) == 0)
            ThreadPool.UnsafeQueueUserWorkItem(this, false);
    }


    void IThreadPoolWorkItem.Execute()
    {
        var previous = Current;
        SetSynchronizationContext(this);
        try
        {
            while (this.queue.TryDequeue(out var item))
            {
                try
                {
                    item.Work(item.State);
                }
                catch (Exception ex)
                {
                    // an async void of the game's, or a player event: it must not end the match
                    logger?.LogError(ex, "A game's code failed");
                }
            }
        }
        finally
        {
            SetSynchronizationContext(previous);
            Volatile.Write(ref this.scheduled, 0);
            if (!this.queue.IsEmpty)
                this.Schedule();
        }
    }


    /// <summary>
    /// Runs <paramref name="work"/> here, and is done when it is
    /// </summary>
    public Task<T> Run<T>(Func<Task<T>> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        // what flows with the caller (a trace, a filter's own) flows in here too
        if (ExecutionContext.Capture() is { } caller)
            this.Post(_ => ExecutionContext.Run(caller, static x => ((Action)x!)(), (Action)Start), null);
        else
            this.Post(static x => ((Action)x!)(), (Action)Start);
        return done.Task;

        async void Start()
        {
            try
            {
                done.TrySetResult(await work().ConfigureAwait(false));
            }
            catch (OperationCanceledException ex)
            {
                done.TrySetCanceled(ex.CancellationToken);
            }
            catch (Exception ex)
            {
                done.TrySetException(ex);
            }
        }
    }


    public Task Run(Func<Task> work) => this.Run(async () =>
    {
        await work().ConfigureAwait(false);
        return true;
    });
}
