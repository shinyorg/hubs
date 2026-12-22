using System.Reactive.Disposables;
using System.Reactive.Linq;
using Shiny.UniversalHubs;

namespace Shiny.UniversalHubs.Tests;

/// <summary>
/// MultipeerConnectivity for many devices in one process, with a say in who is in range of whom: devices only see and
/// connect to the ones <see cref="InRange"/> put them next to, and <see cref="OutOfRange"/> ends their sessions - lines,
/// rings and splits for mesh tests. Each device is an <see cref="IMultipeerLink"/> of its own (<see cref="Device"/>).
/// </summary>
internal sealed class FakeMeshAir
{
    sealed record Ad(string Device, string ServiceType, string DisplayName, IReadOnlyDictionary<string, string> Info, MultipeerAdvertising Advertising);
    sealed record Browser(string Device, string ServiceType, IObserver<MultipeerSighting> Observer);
    sealed record Session(string ClientDevice, string HostDevice, FakeMultipeerConnection Client, FakeMultipeerConnection Host);

    /// <summary>
    /// Sees every message on the air: who sent it, to whom, and its bytes
    /// </summary>
    public Action<string, string, byte[]>? Overheard { get; set; }

    /// <summary>
    /// What arrives instead of a message
    /// </summary>
    public Func<string, string, byte[], byte[]>? Garbled { get; set; }

    /// <summary>
    /// Messages that never arrive (the session doesn't notice)
    /// </summary>
    public Func<string, string, byte[], bool>? Lost { get; set; }

    readonly object gate = new();
    readonly List<Ad> ads = new();
    readonly List<Browser> browsers = new();
    readonly List<Session> sessions = new();
    readonly HashSet<(string, string)> reach = new();


    public IMultipeerLink Device(string name) => new AirDevice(this, name);


    bool Reachable(string a, string b) => a != b && this.reach.Contains((a, b));


    /// <summary>
    /// <paramref name="a"/> and <paramref name="b"/> can see and connect to each other
    /// </summary>
    public void InRange(string a, string b)
    {
        List<(IObserver<MultipeerSighting>, Ad)> appear;
        lock (this.gate)
        {
            this.reach.Add((a, b));
            this.reach.Add((b, a));
            appear = this.Pairs(a, b).ToList();
        }
        foreach (var (observer, ad) in appear)
            observer.OnNext(new MultipeerSighting(new FakePeer(ad.DisplayName), ad.DisplayName, ad.Info));
    }


    /// <summary>
    /// <paramref name="a"/> and <paramref name="b"/> lose sight of each other, and their sessions end
    /// </summary>
    public void OutOfRange(string a, string b)
    {
        List<(IObserver<MultipeerSighting>, Ad)> gone;
        List<Session> dropped;
        lock (this.gate)
        {
            gone = this.Pairs(a, b).ToList();
            this.reach.Remove((a, b));
            this.reach.Remove((b, a));
            dropped = this.sessions
                .Where(x => (x.ClientDevice == a && x.HostDevice == b) || (x.ClientDevice == b && x.HostDevice == a))
                .ToList();
            foreach (var s in dropped)
                this.sessions.Remove(s);
        }
        foreach (var (observer, ad) in gone)
            observer.OnNext(new MultipeerSighting(new FakePeer(ad.DisplayName), ad.DisplayName, null));
        foreach (var s in dropped)
            s.Client.Drop();
    }


    // every browser on one device and advertisement on the other, both ways round
    IEnumerable<(IObserver<MultipeerSighting>, Ad)> Pairs(string a, string b)
        => this.browsers
            .SelectMany(br => this.ads.Where(ad => ad.ServiceType == br.ServiceType && ((br.Device == a && ad.Device == b) || (br.Device == b && ad.Device == a))).Select(ad => (br.Observer, ad)))
            .ToList();


    IDisposable Advertise(string device, string serviceType, string displayName, IReadOnlyDictionary<string, string> info, MultipeerAdvertising advertising)
    {
        var ad = new Ad(device, serviceType, displayName, info, advertising);
        List<IObserver<MultipeerSighting>> watching;
        lock (this.gate)
        {
            this.ads.Add(ad);
            watching = this.browsers.Where(x => x.ServiceType == serviceType && this.Reachable(x.Device, device)).Select(x => x.Observer).ToList();
        }
        foreach (var observer in watching)
            observer.OnNext(new MultipeerSighting(new FakePeer(displayName), displayName, info));

        return Disposable.Create(() =>
        {
            List<IObserver<MultipeerSighting>> still;
            lock (this.gate)
            {
                this.ads.Remove(ad);
                still = this.browsers.Where(x => x.ServiceType == serviceType && this.Reachable(x.Device, device)).Select(x => x.Observer).ToList();
            }
            foreach (var observer in still)
                observer.OnNext(new MultipeerSighting(new FakePeer(displayName), displayName, null));
        });
    }


    IObservable<MultipeerSighting> Browse(string device, string serviceType) => Observable.Create<MultipeerSighting>(observer =>
    {
        var browser = new Browser(device, serviceType, observer);
        List<Ad> existing;
        lock (this.gate)
        {
            this.browsers.Add(browser);
            existing = this.ads.Where(x => x.ServiceType == serviceType && this.Reachable(device, x.Device)).ToList();
        }
        foreach (var ad in existing)
            observer.OnNext(new MultipeerSighting(new FakePeer(ad.DisplayName), ad.DisplayName, ad.Info));

        return () =>
        {
            lock (this.gate)
                this.browsers.Remove(browser);
        };
    });


    async Task<IPeerConnection> Connect(string device, object peer, MultipeerInvite invite, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var name = ((FakePeer)peer).DisplayName;
        Ad? ad;
        lock (this.gate)
            ad = this.ads.LastOrDefault(x => x.DisplayName == name && this.Reachable(device, x.Device));
        if (ad is null)
            throw new HubException($"{name} did not answer the invitation");

        HubAcceptResult result;
        try
        {
            result = await ad.Advertising.Accept(new MultipeerInvitation(device, invite.Context, null)).WaitAsync(timeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            throw new HubException($"{name} did not answer the invitation");
        }
        if (!result.IsAccepted)
            throw new HubException($"{name} declined the invitation");

        var client = new FakeMultipeerConnection(ad.DisplayName);
        var host = new FakeMultipeerConnection(device);
        client.InBetween = m => this.Hear(device, ad.Device, m);
        host.InBetween = m => this.Hear(ad.Device, device, m);
        client.Other = host;
        host.Other = client;
        lock (this.gate)
        {
            if (!this.Reachable(device, ad.Device))
                throw new HubException($"{name} went out of range");
            this.sessions.Add(new Session(device, ad.Device, client, host));
        }

        ad.Advertising.Accepted(host, result);
        return client;
    }


    byte[]? Hear(string from, string to, byte[] message)
    {
        this.Overheard?.Invoke(from, to, message);
        if (this.Lost?.Invoke(from, to, message) == true)
            return null;
        return this.Garbled?.Invoke(from, to, message) ?? message;
    }


    sealed class AirDevice(FakeMeshAir air, string name) : IMultipeerLink
    {
        public bool IsSupported => true;

        public IDisposable Advertise(string serviceType, string displayName, IReadOnlyDictionary<string, string> info, MultipeerAdvertising advertising)
            => air.Advertise(name, serviceType, displayName, info, advertising);

        public IObservable<MultipeerSighting> Browse(string serviceType, string displayName)
            => air.Browse(name, serviceType);

        public Task<IPeerConnection> Connect(object peer, MultipeerInvite invite, TimeSpan timeout, CancellationToken cancellationToken)
            => air.Connect(name, peer, invite, timeout, cancellationToken);
    }
}
