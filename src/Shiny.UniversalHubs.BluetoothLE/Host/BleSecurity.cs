namespace Shiny.UniversalHubs;

/// <summary>
/// What the platform says about a central's security - only what it really knows
/// </summary>
internal static class BleSecurity
{
    /// <summary>
    /// Whether <paramref name="central"/> (or the central with <paramref name="centralId"/>) is bonded with this device -
    /// null where the platform can't say (iOS, macOS, plain .NET) or the central can't be found
    /// </summary>
    public static bool? IsBonded(object? central, string centralId)
    {
#if ANDROID
        try
        {
            var device = (central as Shiny.BluetoothLE.Hosting.Peripheral)?.Native ?? FindDevice(centralId);
            return device == null ? null : device.BondState == Android.Bluetooth.Bond.Bonded;
        }
        catch (Exception)
        {
            // no BLUETOOTH_CONNECT, or the adapter went - then it can't be told
            return null;
        }
#else
        return null;
#endif
    }


#if ANDROID
    /// <summary>
    /// An L2CAP channel names its central only by id: Shiny's Android id is the Bluetooth address in the last 6 bytes of a
    /// GUID
    /// </summary>
    static Android.Bluetooth.BluetoothDevice? FindDevice(string centralId)
    {
        if (!Guid.TryParse(centralId, out var guid))
            return null;

        var bytes = guid.ToByteArray();
        var address = String.Join(":", bytes.Skip(10).Take(6).Select(x => x.ToString("X2")));
#pragma warning disable CA1422 // the adapter is still how a device is looked up by address
        var adapter = Android.Bluetooth.BluetoothAdapter.DefaultAdapter;
#pragma warning restore CA1422
        return adapter != null && Android.Bluetooth.BluetoothAdapter.CheckBluetoothAddress(address) ? adapter.GetRemoteDevice(address) : null;
    }
#endif
}
