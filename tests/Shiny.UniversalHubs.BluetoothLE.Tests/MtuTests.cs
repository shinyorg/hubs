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
