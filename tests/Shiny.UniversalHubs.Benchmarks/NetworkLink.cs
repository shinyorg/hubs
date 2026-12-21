using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace Shiny.UniversalHubs.Benchmarks;

/// <summary>
/// How a <see cref="NetworkLink"/> behaves
/// </summary>
/// <param name="Delay">Added to everything, one way</param>
/// <param name="Jitter">Up to this much more, at random - order is kept, as TCP keeps it</param>
/// <param name="BytesPerSecond">The most that gets through each way, null for no limit</param>
public sealed record NetworkConditions(TimeSpan Delay = default, TimeSpan Jitter = default, int? BytesPerSecond = null);


/// <summary>
/// A TCP relay in front of a host: counts what crosses it, and can be slow, uneven, narrow or stopped for a while. A
/// stalled link stops reading, so its sender's socket buffers fill up as they do on a real one.
/// </summary>
public sealed class NetworkLink : IAsyncDisposable
{
    const int BufferSize = 16 * 1024;

    readonly TcpListener listener = new(IPAddress.Loopback, 0);
    readonly CancellationTokenSource lifetime = new();
    readonly IPEndPoint target;
    readonly NetworkConditions conditions;
    readonly Task accepting;
    TaskCompletionSource open = Opened();
    long toHost;
    long toClients;


    public NetworkLink(IPEndPoint target, NetworkConditions? conditions = null)
    {
        this.target = target;
        this.conditions = conditions ?? new();
        this.listener.Start();
        this.accepting = this.Accept();
    }


    public Uri Url => new($"http://127.0.0.1:{((IPEndPoint)this.listener.LocalEndpoint).Port}");
    public long BytesToHost => Interlocked.Read(ref this.toHost);
    public long BytesToClients => Interlocked.Read(ref this.toClients);


    /// <summary>
    /// Nothing gets through either way until <see cref="Release"/>
    /// </summary>
    public void Stall()
    {
        if (Volatile.Read(ref this.open).Task.IsCompleted)
            Volatile.Write(ref this.open, new(TaskCreationOptions.RunContinuationsAsynchronously));
    }


    public void Release() => Volatile.Read(ref this.open).TrySetResult();


    static TaskCompletionSource Opened()
    {
        var source = new TaskCompletionSource();
        source.SetResult();
        return source;
    }


    async Task Accept()
    {
        try
        {
            while (!this.lifetime.IsCancellationRequested)
                _ = this.Serve(await this.listener.AcceptTcpClientAsync(this.lifetime.Token));
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
    }


    async Task Serve(TcpClient client)
    {
        using var near = client;
        using var far = new TcpClient();
        try
        {
            await far.ConnectAsync(this.target, this.lifetime.Token);
            near.NoDelay = far.NoDelay = true;
            using var done = CancellationTokenSource.CreateLinkedTokenSource(this.lifetime.Token);
            await Task.WhenAny(
                this.Relay(near.GetStream(), far.GetStream(), n => Interlocked.Add(ref this.toHost, n), done.Token),
                this.Relay(far.GetStream(), near.GetStream(), n => Interlocked.Add(ref this.toClients, n), done.Token)
            );
            await done.CancelAsync();
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException)
        {
        }
    }


    async Task Relay(NetworkStream from, NetworkStream to, Action<int> count, CancellationToken cancellationToken)
    {
        // a small queue: what is in flight on the wire, not an endless buffer
        var wire = Channel.CreateBounded<(byte[] Data, long Due)>(64);
        var sending = this.Deliver(wire.Reader, to, count, cancellationToken);
        try
        {
            var buffer = new byte[BufferSize];
            long last = 0;
            int read;
            while ((read = await from.ReadAsync(buffer, cancellationToken)) > 0)
            {
                await Volatile.Read(ref this.open).Task.WaitAsync(cancellationToken);
                var wait = this.conditions.Delay + (this.conditions.Jitter * Random.Shared.NextDouble());
                last = Math.Max(last, Stopwatch.GetTimestamp() + (long)(wait.TotalSeconds * Stopwatch.Frequency));
                await wire.Writer.WriteAsync((buffer.AsSpan(0, read).ToArray(), last), cancellationToken);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
        }
        wire.Writer.TryComplete();
        await sending;
    }


    async Task Deliver(ChannelReader<(byte[] Data, long Due)> wire, NetworkStream to, Action<int> count, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var (data, due) in wire.ReadAllAsync(cancellationToken))
            {
                var wait = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), due);
                if (wait > TimeSpan.Zero)
                    await Task.Delay(wait, cancellationToken);

                await Volatile.Read(ref this.open).Task.WaitAsync(cancellationToken);
                if (this.conditions.BytesPerSecond is { } rate)
                    await Task.Delay(TimeSpan.FromSeconds((double)data.Length / rate), cancellationToken);

                await to.WriteAsync(data, cancellationToken);
                count(data.Length);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
        }
    }


    public async ValueTask DisposeAsync()
    {
        await this.lifetime.CancelAsync();
        this.Release();
        this.listener.Stop();
        await this.accepting;
    }
}
