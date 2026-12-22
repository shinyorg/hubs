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
    readonly List<(TcpClient Near, TcpClient Far)> pairs = new();
    readonly HashSet<TcpClient> keptOpen = new();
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


    /// <summary>
    /// Cuts the client's side only: the host's stays open and hears nothing, so the client notices first
    /// </summary>
    public void DropClientSide()
    {
        List<(TcpClient Near, TcpClient Far)> cut;
        lock (this.open)
        {
            cut = this.pairs.ToList();
            this.pairs.Clear();
            foreach (var (near, far) in cut)
            {
                this.open.Remove(near);
                this.keptOpen.Add(far);
            }
        }
        foreach (var (near, _) in cut)
            near.Dispose();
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
                {
                    this.open.AddRange([near, far]);
                    this.pairs.Add((near, far));
                }
                Interlocked.Increment(ref this.accepted);
                _ = this.Copy(near, far);
                _ = this.Copy(far, near);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
    }


    async Task Copy(TcpClient from, TcpClient to)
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
            bool kept;
            lock (this.open)
                kept = this.keptOpen.Contains(from) || this.keptOpen.Contains(to);
            if (kept)
            {
                // only the client's side goes; the host's waits for the relay to be disposed
                (this.keptOpen.Contains(from) ? to : from).Dispose();
            }
            else
            {
                from.Dispose();
                to.Dispose();
            }
        }
    }


    public void Dispose()
    {
        this.lifetime.Cancel();
        this.listener.Dispose();
        this.Drop();
        List<TcpClient> kept;
        lock (this.open)
        {
            kept = this.keptOpen.ToList();
            this.keptOpen.Clear();
        }
        foreach (var client in kept)
            client.Dispose();
    }
}
