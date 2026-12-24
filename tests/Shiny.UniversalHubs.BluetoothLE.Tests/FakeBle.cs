using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Shiny.BluetoothLE;

namespace Shiny.UniversalHubs.Tests;

/// <summary>
/// A central whose scan results are pushed by the test - enough to drive HubProxy.Discover
/// </summary>
public class FakeBleManager : IBleManager
{
    readonly Subject<ScanResult> scan = new();

    public ScanConfig? LastScan { get; private set; }

    /// <summary>
    /// Reports an advertisement to whoever is scanning
    /// </summary>
    public void Advertise(string peripheralId, string? localName, int rssi = -50)
        => this.scan.OnNext(new ScanResult(new FakeScanPeripheral(peripheralId, localName), rssi, new FakeAdvertisementData(localName)));

    public AccessState CurrentAccess => AccessState.Available;
    public IObservable<AccessState> RequestAccess() => Observable.Return(AccessState.Available);
    /// <summary>
    /// The manager's current instance of each device - what Shiny hands back after a new scan has replaced the one
    /// that was discovered
    /// </summary>
    public Dictionary<string, IPeripheral> Known { get; } = new();

    public IPeripheral? GetKnownPeripheral(string peripheralUuid) => this.Known.GetValueOrDefault(peripheralUuid);
    public bool IsScanning { get; private set; }
    public void StopScan() => this.IsScanning = false;
    public IEnumerable<IPeripheral> GetConnectedPeripherals() => [];

    /// <summary>How many scans have started - one shared scan serves every discovery running at once</summary>
    public int ScansStarted { get; private set; }

    // like Shiny: one scan at a time - a second, while one runs, throws
    public IObservable<ScanResult> Scan(ScanConfig? scanConfig = null) => Observable.Create<ScanResult>(ob =>
    {
        if (this.IsScanning)
            throw new InvalidOperationException("There is already an existing scan");

        this.LastScan = scanConfig;
        this.IsScanning = true;
        this.ScansStarted++;
        this.current = ob;
        var sub = this.scan.Subscribe(ob);
        return () =>
        {
            sub.Dispose();
            this.current = null;
            this.IsScanning = false;
        };
    });

    IObserver<ScanResult>? current;

    /// <summary>Ends the running scan with an error, the way a radio that drops out does - the manager can scan again</summary>
    public void FailScan(Exception error)
    {
        var failing = this.current;
        this.current = null;
        this.IsScanning = false;
        failing?.OnError(error);
    }
}


public record FakeAdvertisementData(string? LocalName) : IAdvertisementData
{
    public bool? IsConnectable => true;
    public AdvertisementServiceData[]? ServiceData => null;
    public ManufacturerData? ManufacturerData => null;
    public string[]? ServiceUuids => null;
    public int? TxPower => null;
}


/// <summary>
/// A peripheral that is only ever seen in a scan - never connected to
/// </summary>
public class FakeScanPeripheral(string uuid, string? name, int mtu = BleConstants.DefaultPayloadSize) : IPeripheral
{
    public string Uuid => uuid;
    public string? Name => name;

    /// <summary>
    /// The payload size, as Shiny reports it (ATT MTU minus 3)
    /// </summary>
    public int Mtu { get; protected set; } = mtu;
    public ConnectionState Status => ConnectionState.Disconnected;

    public void Connect(ConnectionConfig? config) => throw new NotSupportedException();
    public void CancelConnection() { }
    public IObservable<ConnectionState> WhenStatusChanged() => Observable.Never<ConnectionState>();
    public IObservable<BleException> WhenConnectionFailed() => Observable.Never<BleException>();
    public IObservable<Unit> WhenServicesChanged() => Observable.Never<Unit>();
    public IObservable<int> ReadRssi() => throw new NotSupportedException();
    public IObservable<BleServiceInfo> GetService(string serviceUuid) => throw new NotSupportedException();
    public IObservable<IReadOnlyList<BleServiceInfo>> GetServices() => throw new NotSupportedException();
    public IObservable<BleCharacteristicInfo> GetCharacteristic(string serviceUuid, string characteristicUuid) => throw new NotSupportedException();
    public IObservable<IReadOnlyList<BleCharacteristicInfo>> GetCharacteristics(string serviceUuid) => throw new NotSupportedException();
    public IObservable<BleCharacteristicResult> NotifyCharacteristic(string serviceUuid, string characteristicUuid, bool useIndicationsIfAvailable = true) => throw new NotSupportedException();
    public IObservable<BleCharacteristicInfo> WhenCharacteristicSubscriptionChanged(string serviceUuid, string characteristicUuid) => throw new NotSupportedException();
    public IObservable<BleCharacteristicResult> ReadCharacteristic(string serviceUuid, string characteristicUuid) => throw new NotSupportedException();
    public IObservable<BleCharacteristicResult> WriteCharacteristic(string serviceUuid, string characteristicUuid, byte[] data, bool withResponse = true) => throw new NotSupportedException();
    public IObservable<BleDescriptorInfo> GetDescriptor(string serviceUuid, string characteristicUuid, string descriptorUuid) => throw new NotSupportedException();
    public IObservable<IReadOnlyList<BleDescriptorInfo>> GetDescriptors(string serviceUuid, string characteristicUuid) => throw new NotSupportedException();
    public IObservable<BleDescriptorResult> ReadDescriptor(string serviceUuid, string characteristicUuid, string descriptorUuid) => throw new NotSupportedException();
    public IObservable<BleDescriptorResult> WriteDescriptor(string serviceUuid, string characteristicUuid, string descriptorUuid, byte[] data) => throw new NotSupportedException();
}


/// <summary>
/// A peripheral that negotiates the ATT MTU like Android: grants up to <paramref name="maxAttMtu"/>, reports the payload size
/// </summary>
public class FakeMtuPeripheral(string uuid, int maxAttMtu = 517, Exception? fail = null) : FakeScanPeripheral(uuid, null), ICanRequestMtu
{
    public int? Requested { get; private set; }

    public IObservable<int> RequestMtu(int requestValue)
    {
        this.Requested = requestValue;
        if (fail != null)
            return Observable.Throw<int>(fail);

        this.Mtu = Math.Min(requestValue, maxAttMtu) - BleConstants.AttHeaderSize;
        return Observable.Return(this.Mtu);
    }
}


/// <summary>
/// A peripheral that records a connect attempt and fails it straight away
/// </summary>
public class FailingConnectPeripheral(string uuid) : IPeripheral
{
    readonly Subject<BleException> failed = new();
    readonly FakeScanPeripheral inner = new(uuid, null);

    public bool ConnectCalled { get; private set; }

    public string Uuid => uuid;
    public string? Name => null;
    public int Mtu => this.inner.Mtu;
    public ConnectionState Status => ConnectionState.Disconnected;

    public void Connect(ConnectionConfig? config)
    {
        this.ConnectCalled = true;
        this.failed.OnNext(new BleException("unreachable"));
    }

    public void CancelConnection() { }
    public IObservable<ConnectionState> WhenStatusChanged() => Observable.Never<ConnectionState>();
    public IObservable<BleException> WhenConnectionFailed() => this.failed;
    public IObservable<Unit> WhenServicesChanged() => this.inner.WhenServicesChanged();
    public IObservable<int> ReadRssi() => this.inner.ReadRssi();
    public IObservable<BleServiceInfo> GetService(string serviceUuid) => this.inner.GetService(serviceUuid);
    public IObservable<IReadOnlyList<BleServiceInfo>> GetServices() => this.inner.GetServices();
    public IObservable<BleCharacteristicInfo> GetCharacteristic(string serviceUuid, string characteristicUuid) => this.inner.GetCharacteristic(serviceUuid, characteristicUuid);
    public IObservable<IReadOnlyList<BleCharacteristicInfo>> GetCharacteristics(string serviceUuid) => this.inner.GetCharacteristics(serviceUuid);
    public IObservable<BleCharacteristicResult> NotifyCharacteristic(string serviceUuid, string characteristicUuid, bool useIndicationsIfAvailable = true) => this.inner.NotifyCharacteristic(serviceUuid, characteristicUuid, useIndicationsIfAvailable);
    public IObservable<BleCharacteristicInfo> WhenCharacteristicSubscriptionChanged(string serviceUuid, string characteristicUuid) => this.inner.WhenCharacteristicSubscriptionChanged(serviceUuid, characteristicUuid);
    public IObservable<BleCharacteristicResult> ReadCharacteristic(string serviceUuid, string characteristicUuid) => this.inner.ReadCharacteristic(serviceUuid, characteristicUuid);
    public IObservable<BleCharacteristicResult> WriteCharacteristic(string serviceUuid, string characteristicUuid, byte[] data, bool withResponse = true) => this.inner.WriteCharacteristic(serviceUuid, characteristicUuid, data, withResponse);
    public IObservable<BleDescriptorInfo> GetDescriptor(string serviceUuid, string characteristicUuid, string descriptorUuid) => this.inner.GetDescriptor(serviceUuid, characteristicUuid, descriptorUuid);
    public IObservable<IReadOnlyList<BleDescriptorInfo>> GetDescriptors(string serviceUuid, string characteristicUuid) => this.inner.GetDescriptors(serviceUuid, characteristicUuid);
    public IObservable<BleDescriptorResult> ReadDescriptor(string serviceUuid, string characteristicUuid, string descriptorUuid) => this.inner.ReadDescriptor(serviceUuid, characteristicUuid, descriptorUuid);
    public IObservable<BleDescriptorResult> WriteDescriptor(string serviceUuid, string characteristicUuid, string descriptorUuid, byte[] data) => this.inner.WriteDescriptor(serviceUuid, characteristicUuid, descriptorUuid, data);
}


/// <summary>
/// A connectable peripheral wired to a <see cref="FakeHostingManager"/> - the client's view of that host. GATT reads,
/// writes and notifications reach the host's characteristics as this central, and L2CAP channels its listeners, so the
/// real BleClientTransport runs end to end against the real BleHostTransport: over the L2CAP link or GATT frames.
/// </summary>
public class FakeBlePeripheral : IPeripheral, ICanL2Cap
{
    readonly FakeHostingManager hosting;
    readonly BehaviorSubject<ConnectionState> status = new(ConnectionState.Disconnected);
    readonly List<FakeL2CapLink> links = new();
    readonly FakeCentral central;

    public FakeBlePeripheral(FakeHostingManager hosting, string uuid, string? name = null, int mtu = 182)
    {
        this.hosting = hosting;
        this.Uuid = uuid;
        this.Name = name;
        this.Mtu = mtu;
        this.central = new FakeCentral(uuid, mtu);
    }

    public string Uuid { get; }
    public string? Name { get; }
    public int Mtu { get; }
    public ConnectionState Status => this.status.Value;

    public int Connects { get; private set; }
    public int Disconnects { get; private set; }
    public int Rssi { get; set; } = -61;

    /// <summary>When set, opening an L2CAP channel fails like a device without L2CAP</summary>
    public bool FailL2Cap { get; set; }

    /// <summary>How long each GATT write takes - a slow radio, or a busy one</summary>
    public TimeSpan WriteDelay { get; set; }

    public IReadOnlyList<FakeL2CapLink> Links
    {
        get
        {
            lock (this.links)
                return this.links.ToList();
        }
    }


    public void Connect(ConnectionConfig? config)
    {
        this.Connects++;
        this.status.OnNext(ConnectionState.Connected);
    }

    public void CancelConnection()
    {
        if (this.Status == ConnectionState.Disconnected)
            return;

        this.Disconnects++;
        this.Unsubscribe();
        this.status.OnNext(ConnectionState.Disconnected);
    }

    /// <summary>
    /// The radio link goes: L2CAP channels close and the host sees the central unsubscribe
    /// </summary>
    public void Drop()
    {
        foreach (var link in this.Links)
            link.Close();

        this.Unsubscribe();
        this.status.OnNext(ConnectionState.Disconnected);
    }

    void Unsubscribe()
    {
        foreach (var ch in this.subscriptions.Keys.ToList())
            _ = ch.Unsubscribe(this.central);
        this.subscriptions.Clear();
    }


    public IObservable<ConnectionState> WhenStatusChanged() => this.status;
    public IObservable<BleException> WhenConnectionFailed() => Observable.Never<BleException>();
    public IObservable<Unit> WhenServicesChanged() => Observable.Never<Unit>();
    public IObservable<int> ReadRssi() => Observable.Return(this.Rssi);

    BleCharacteristicInfo Info(string serviceUuid, string characteristicUuid, bool notifying = false)
        => new(new BleServiceInfo(serviceUuid), characteristicUuid, notifying, CharacteristicProperties.Read | CharacteristicProperties.Write | CharacteristicProperties.Notify);

    FakeCharacteristic Require(string serviceUuid, string characteristicUuid)
        => this.hosting.Find(serviceUuid, characteristicUuid) ?? throw new BleException($"No characteristic {characteristicUuid} in service {serviceUuid}");

    public IObservable<BleCharacteristicInfo> GetCharacteristic(string serviceUuid, string characteristicUuid) => Observable.Defer(() =>
    {
        this.Require(serviceUuid, characteristicUuid);
        return Observable.Return(this.Info(serviceUuid, characteristicUuid));
    });

    public IObservable<BleCharacteristicResult> ReadCharacteristic(string serviceUuid, string characteristicUuid) => Observable.FromAsync(async () =>
    {
        var data = await this.Require(serviceUuid, characteristicUuid).Read(this.central);
        return new BleCharacteristicResult(this.Info(serviceUuid, characteristicUuid), BleCharacteristicEvent.Read, data);
    });

    public IObservable<BleCharacteristicResult> WriteCharacteristic(string serviceUuid, string characteristicUuid, byte[] data, bool withResponse = true) => Observable.FromAsync(async () =>
    {
        if (this.WriteDelay > TimeSpan.Zero)
            await Task.Delay(this.WriteDelay);
        await this.Require(serviceUuid, characteristicUuid).Write(this.central, data);
        return new BleCharacteristicResult(this.Info(serviceUuid, characteristicUuid), BleCharacteristicEvent.Write, data);
    });


    readonly System.Collections.Concurrent.ConcurrentDictionary<FakeCharacteristic, byte> subscriptions = new();
    readonly Subject<BleCharacteristicInfo> subscriptionChanged = new();

    public IObservable<BleCharacteristicResult> NotifyCharacteristic(string serviceUuid, string characteristicUuid, bool useIndicationsIfAvailable = true)
        => Observable.Create<BleCharacteristicResult>(async ob =>
        {
            var ch = this.Require(serviceUuid, characteristicUuid);
            var previous = ch.Notified;
            ch.Notified = (id, frame) =>
            {
                if (id == this.Uuid)
                    ob.OnNext(new BleCharacteristicResult(this.Info(serviceUuid, characteristicUuid, true), BleCharacteristicEvent.Notification, frame));
                else
                    previous?.Invoke(id, frame);
            };
            this.subscriptions[ch] = 0;
            await ch.Subscribe(this.central);
            this.subscriptionChanged.OnNext(this.Info(serviceUuid, characteristicUuid, true));
            return () =>
            {
                if (this.subscriptions.TryRemove(ch, out _))
                    _ = ch.Unsubscribe(this.central);
            };
        });

    public IObservable<BleCharacteristicInfo> WhenCharacteristicSubscriptionChanged(string serviceUuid, string characteristicUuid) => this.subscriptionChanged;

    public IObservable<L2CapChannel> OpenL2CapChannel(ushort psm, bool secure) => Observable.Defer(() =>
    {
        if (this.FailL2Cap)
            return Observable.Throw<L2CapChannel>(new NotSupportedException("No L2CAP here"));

        var link = this.hosting.ConnectL2Cap(psm, this.Uuid, secure);
        lock (this.links)
            this.links.Add(link);
        return Observable.Return(link.Central);
    });

    public IObservable<BleServiceInfo> GetService(string serviceUuid) => throw new NotSupportedException();
    public IObservable<IReadOnlyList<BleServiceInfo>> GetServices() => throw new NotSupportedException();
    public IObservable<IReadOnlyList<BleCharacteristicInfo>> GetCharacteristics(string serviceUuid) => throw new NotSupportedException();
    public IObservable<BleDescriptorInfo> GetDescriptor(string serviceUuid, string characteristicUuid, string descriptorUuid) => throw new NotSupportedException();
    public IObservable<IReadOnlyList<BleDescriptorInfo>> GetDescriptors(string serviceUuid, string characteristicUuid) => throw new NotSupportedException();
    public IObservable<BleDescriptorResult> ReadDescriptor(string serviceUuid, string characteristicUuid, string descriptorUuid) => throw new NotSupportedException();
    public IObservable<BleDescriptorResult> WriteDescriptor(string serviceUuid, string characteristicUuid, string descriptorUuid, byte[] data) => throw new NotSupportedException();
}
