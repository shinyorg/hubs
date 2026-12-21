using System.Net;
using System.Net.Sockets;

namespace Shiny.UniversalHubs.Tests;

/// <summary>
/// A TCP relay between a client and a host, whose connections a test can cut
/// </summary>
sealed class DroppingRelay : IDisposable
{
    readonly TcpListener listener = new(IPAddress.Loopback, 0);
    readonly List<TcpClient> open = new();
    readonly CancellationTokenSource lifetime = new();
    readonly int target;
    int accepted;


    public DroppingRelay(Uri host)
    {
        this.target = host.Port;
        this.listener.Start();
        _ = this.Accept();
    }


    public Uri Url => new($"http://127.0.0.1:{((IPEndPoint)this.listener.LocalEndpoint).Port}/");
    public int Accepted => Volatile.Read(ref this.accepted);


    /// <summary>
    /// Cuts every connection there is - later ones go through
    /// </summary>
    public void Drop()
    {
        List<TcpClient> cut;
        lock (this.open)
        {
            cut = this.open.ToList();
            this.open.Clear();
        }
        foreach (var client in cut)
            client.Dispose();
    }


    async Task Accept()
    {
        try
        {
            while (!this.lifetime.IsCancellationRequested)
            {
                var near = await this.listener.AcceptTcpClientAsync(this.lifetime.Token);
                var far = new TcpClient { NoDelay = true };
                near.NoDelay = true;
                await far.ConnectAsync(IPAddress.Loopback, this.target, this.lifetime.Token);
                lock (this.open)
                    this.open.AddRange([near, far]);
                Interlocked.Increment(ref this.accepted);
                _ = Copy(near, far);
                _ = Copy(far, near);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
    }


    static async Task Copy(TcpClient from, TcpClient to)
    {
        try
        {
            await from.GetStream().CopyToAsync(to.GetStream());
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
        finally
        {
            from.Dispose();
            to.Dispose();
        }
    }


    public void Dispose()
    {
        this.lifetime.Cancel();
        this.listener.Dispose();
        this.Drop();
    }
}
