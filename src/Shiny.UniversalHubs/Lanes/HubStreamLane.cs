using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;

namespace Shiny.UniversalHubs;

/// <summary>
/// A stream argument: the caller's items on a lane of their own, read by the method as they arrive. Each message holds one
/// or more items (<c>[varint length][value]</c>): those that are ready together travel together.
/// </summary>
internal static class HubStreamLane
{
    const int MaxBatch = 8 * 1024;


    /// <summary>
    /// Puts <paramref name="items"/> on a lane - nothing is asked of them until the other side reads
    /// </summary>
    public static (HubLaneHandle Handle, HubLane Lane) Send<T>(HubLanes lanes, IAsyncEnumerable<T> items, IHubSerializer serializer)
    {
        var lane = lanes.Open(HubLaneKind.Stream, false);
        _ = Task.Run(() => Pump(lane, items, serializer));
        return (new HubLaneHandle(lane.Id), lane);
    }


    static async Task Pump<T>(HubLane lane, IAsyncEnumerable<T> items, IHubSerializer serializer)
    {
        // the reader stopping, or the connection ending, ends the caller's enumerable too
        using var stopped = new CancellationTokenSource();
        var watching = Watch(lane, stopped);
        var turn = 0;
        Exception? failure = null;
        try
        {
            (_, turn) = await lane.Turn(stopped.Token).ConfigureAwait(false);
            var source = items.GetAsyncEnumerator(stopped.Token);
            await using (source.ConfigureAwait(false))
            {
                using var batch = new PooledBuffer();
                using var item = new PooledBuffer();
                var more = await source.MoveNextAsync().ConfigureAwait(false);
                while (more)
                {
                    batch.Clear();
                    Append(batch, item, source.Current, serializer);
                    var next = source.MoveNextAsync();
                    while (next.IsCompletedSuccessfully && batch.Length < MaxBatch && next.Result)
                    {
                        Append(batch, item, source.Current, serializer);
                        next = source.MoveNextAsync();
                    }

                    // asked for already, so it has to finish whatever happens to this batch
                    var following = next.AsTask();
                    try
                    {
                        (_, turn) = await lane.Turn(stopped.Token).ConfigureAwait(false);
                        await lane.Send(batch.Written.ToArray(), turn, HubLaneClass.Ordered).ConfigureAwait(false);
                    }
                    catch
                    {
                        stopped.Cancel();
                        await ((Task)following).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                        throw;
                    }
                    more = await following.ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        if (!lane.IsOver)
        {
            try
            {
                await lane.End(failure is OperationCanceledException ? new HubException("The caller cancelled the stream") : failure, turn, HubLaneClass.Ordered).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                lane.Owner.Logger?.LogDebug(ex, "Stream lane {Lane} did not end cleanly", lane.Id);
            }
        }
        if (failure != null)
            lane.Owner.Logger?.LogDebug(failure, "Stream lane {Lane} stopped", lane.Id);
        await watching.ConfigureAwait(false);
    }


    static async Task Watch(HubLane lane, CancellationTokenSource stopped)
    {
        await lane.Ended.ConfigureAwait(false);
        try
        {
            stopped.Cancel();
        }
        catch (Exception ex)
        {
            // the app's own registrations on the token
            lane.Owner.Logger?.LogDebug(ex, "Stopping stream lane {Lane} failed", lane.Id);
        }
    }


    static void Append<T>(PooledBuffer batch, PooledBuffer item, T value, IHubSerializer serializer)
    {
        item.Clear();
        serializer.Serialize(value, item);
        batch.Advance(VarInt.Write(batch.GetSpan(VarInt.MaxSize), (uint)item.Length));
        item.Written.CopyTo(batch.GetSpan(item.Length));
        batch.Advance(item.Length);
    }


    /// <summary>
    /// The items as they arrive, once. Leaving early stops the caller's enumerable.
    /// </summary>
    public static async IAsyncEnumerable<T> Read<T>(HubLane lane, IHubSerializer serializer, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (!lane.TryAccept())
            throw new InvalidOperationException("A stream argument is read once");

        try
        {
            var open = true;
            while (open)
            {
                var message = await lane.Read(cancellationToken).ConfigureAwait(false);
                if (message is { } data)
                {
                    var at = 0;
                    while (at < data.Length)
                        yield return Next<T>(data, ref at, serializer);
                    lane.Consumed(data.Length);
                }
                else
                {
                    open = false;
                }
            }
        }
        finally
        {
            lane.Stop();
        }
    }


    static T Next<T>(ReadOnlyMemory<byte> data, ref int at, IHubSerializer serializer)
    {
        if (!VarInt.TryRead(data.Span, ref at, out var length) || length > (uint)(data.Length - at))
            throw new HubProtocolException("Unreadable stream item");

        var value = serializer.Deserialize<T>(data.Span.Slice(at, (int)length));
        at += (int)length;
        return value;
    }
}
