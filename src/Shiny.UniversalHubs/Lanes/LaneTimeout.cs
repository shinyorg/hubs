namespace Shiny.UniversalHubs;

/// <summary>
/// A call's timeout, when what it sends takes longer than a call: it only runs while nothing moves. A stream may be quiet
/// for as long as its source is, so it counts from the stream's end.
/// </summary>
internal static class LaneTimeout
{
    public static void Start(CancellationTokenSource call, TimeSpan timeout, IReadOnlyList<HubLane> lanes)
    {
        var watched = lanes.Where(x => x.Kind != HubLaneKind.Media).ToList();
        if (watched.Count == 0)
            call.CancelAfter(timeout);
        else
            _ = Watch(call, timeout, watched);
    }


    static async Task Watch(CancellationTokenSource call, TimeSpan timeout, IReadOnlyList<HubLane> lanes)
    {
        try
        {
            var token = call.Token;
            foreach (var stream in lanes.Where(x => x.Kind == HubLaneKind.Stream))
                await stream.Ended.WaitAsync(token).ConfigureAwait(false);

            var left = timeout;
            while (left > TimeSpan.Zero)
            {
                await Task.Delay(left, token).ConfigureAwait(false);
                // while the link is down the connection decides what happens, not this
                left = lanes[0].Owner.IsAttached ? timeout - lanes.Min(x => x.Quiet) : timeout;
            }
            call.Cancel();
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // answered
        }
    }
}
