using Shiny.UniversalHubs.Protocol;
using Shiny.BluetoothLE;

namespace Shiny.UniversalHubs.Tests;

/// <summary>
/// A new BLE connection asks for the largest ATT MTU, and Shiny's payload sizes become ATT MTUs inside blehubs
/// </summary>
public class MtuTests
{
    [Fact]
    public async Task EveryConnectionAsksForTheLargestAttMtu()
    {
        var p = new FakeMtuPeripheral("p");
        var attMtu = await BleFrameLink.NegotiateMtu(p, null, CancellationToken.None);

        Assert.Equal(517, p.Requested);
        Assert.Equal(517, attMtu);
        Assert.Equal(FrameCodec.MaxFrameSize, FrameCodec.GetFrameSize(attMtu));
    }


    [Fact]
    public async Task TheGrantedMtuIsUsedWhenItIsSmaller()
    {
        var p = new FakeMtuPeripheral("p", maxAttMtu: 247);
        Assert.Equal(247, await BleFrameLink.NegotiateMtu(p, null, CancellationToken.None));
        Assert.Equal(244, FrameCodec.GetFrameSize(247));
    }


    [Fact]
    public async Task APlatformThatCantBeAskedKeepsItsOwnMtu()
    {
        // Apple negotiates on its own - Shiny reports the payload size it settled on
        var p = new FakeScanPeripheral("p", null, mtu: 182);
        Assert.Equal(185, await BleFrameLink.NegotiateMtu(p, null, CancellationToken.None));
    }


    // found by the device tests: a Mac connecting to an iPhone read the 23 byte minimum and used 20 byte frames all along
    [Fact]
    public void AnMtuApplePlatformsSettleOnAfterConnectingIsUsed()
    {
        var p = new SettlingPeripheral();
        var atConnect = BleConstants.DefaultAttMtu;

        Assert.Equal(atConnect, BleFrameLink.Settled(atConnect, p, null));   // not settled yet
        p.Settle(182);
        Assert.Equal(185, BleFrameLink.Settled(atConnect, p, null));
        Assert.Equal(517, BleFrameLink.Settled(517, p, null));   // never smaller than what was negotiated
    }


    sealed class SettlingPeripheral() : FakeScanPeripheral("p", null)
    {
        public void Settle(int payload) => this.Mtu = payload;
    }


    [Fact]
    public async Task AFailedRequestKeepsTheCurrentMtu()
    {
        var p = new FakeMtuPeripheral("p", fail: new InvalidOperationException("busy"));
        Assert.Equal(BleConstants.DefaultAttMtu, await BleFrameLink.NegotiateMtu(p, null, CancellationToken.None));
        Assert.Equal(517, p.Requested);
    }
}


/// <summary>
/// The per-device file channels BleConnectionTracker hands every hub client on a device
/// </summary>
public class BleConnectionTrackerTests
{
    [Fact]
    public async Task OneFileChannelPerDeviceAndPsmClosedByTheLastHubClientOut()
    {
        var tracker = new BleConnectionTracker();
        var chat = tracker.Files("aa-bb", 192);
        Assert.Same(chat, tracker.Files("AA-BB", 192));     // the same device, however its id is cased
        Assert.NotSame(chat, tracker.Files("aa-bb", 193));  // another PSM
        Assert.NotSame(chat, tracker.Files("cc-dd", 192));  // another device

        var link = new FakeL2CapLink(192, "aa-bb", "host");
        await chat.Use(_ => Task.FromResult(link.Central), (_, _) => Task.FromResult(0), CancellationToken.None);
        Assert.True(chat.IsOpen);

        tracker.Acquire("aa-bb");
        tracker.Acquire("aa-bb");
        Assert.False(tracker.Release("aa-bb"));   // another hub client is still on the device
        Assert.True(chat.IsOpen);

        Assert.True(tracker.Release("aa-bb"));    // the last one out
        Assert.False(chat.IsOpen);
        Assert.True(link.IsClosed);
        Assert.NotSame(chat, tracker.Files("aa-bb", 192));   // a later connection starts afresh
    }
}


public class SignalStrengthTests
{
    sealed record RadioEndpoint(int Dbm) : HubEndpoint
    {
        public override int? SignalStrength => this.Dbm;
    }

    sealed record WiredEndpoint : HubEndpoint;


    // a host seen over several transports reports the strongest signal of those that have one, null when none do
    [Fact]
    public void HostInfoTakesTheStrongestSignal()
    {
        var host = new HubHostInfo("k", "Host", null);
        Assert.Null(host.SignalStrength);

        host = host.With(typeof(string), new WiredEndpoint(), []);
        Assert.Null(host.SignalStrength);

        host = host.With(typeof(int), new RadioEndpoint(-80), []).With(typeof(long), new RadioEndpoint(-55), []);
        Assert.Equal(-55, host.SignalStrength);
    }
}
