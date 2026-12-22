namespace Shiny.UniversalHubs;

/// <summary>
/// The device a connection comes from, as far as this host can tell. A device can have connections to several hubs at once - a
/// phone with a chat and a game on one Bluetooth link - and they all have the same device:
/// <see cref="IUniversalHubHost.ConnectionsOf"/> finds them.
/// </summary>
/// <param name="Id">
/// A paired device's id (<see cref="IHubPairings"/>): proven by its key, the same on every transport and every time it
/// connects. Otherwise its <see cref="RadioId"/>.
/// </param>
/// <param name="IsPaired">The device proved who it is. Without that, the radio says so: nothing stops another device saying the same.</param>
/// <param name="RadioId">
/// The radio's id for the device, while its link lasts: <c>ble:{central}</c> over Bluetooth, <c>nearby:{endpoint}</c> over
/// Nearby. Null where the transport has no such thing: HTTP (an address isn't a device) and Multipeer (each hub is a session
/// of its own, known only by a name the device chose).
/// </param>
public sealed record HubDevice(string Id, bool IsPaired, string? RadioId)
{
    /// <summary>
    /// A device as a transport's radio knows it - what a transport of your own answers <c>GetFeature(typeof(HubDevice))</c> with,
    /// the same for every hub's connection that comes over one link
    /// </summary>
    /// <param name="transport">A short name for the transport, which keeps one radio's ids apart from another's</param>
    /// <param name="id">The radio's id for the device</param>
    public static HubDevice FromRadio(string transport, string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(transport);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var radio = $"{transport}:{id}";
        return new HubDevice(radio, false, radio);
    }


    /// <summary>
    /// The same device: the same proven id, or the same radio
    /// </summary>
    public bool IsSameAs(HubDevice? other) => other != null
        && (this.Id == other.Id || (this.RadioId != null && this.RadioId == other.RadioId));
}


/// <summary>
/// One of a device's connections, in one of this host's hubs
/// </summary>
/// <param name="Hub">The hub's name - what clients ask for it by</param>
/// <param name="HubType">The hub's class, null for a dynamic hub</param>
public sealed record HubDeviceConnection(string Hub, Type? HubType, HubConnectedClient Client);
