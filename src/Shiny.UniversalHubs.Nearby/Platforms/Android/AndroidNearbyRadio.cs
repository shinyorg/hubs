using Android.App;
using Android.Gms.Common;
using Android.Gms.Extensions;
using Android.Gms.Nearby;
using Android.Gms.Nearby.Connection;
using Android.OS;
using Microsoft.Extensions.Logging;

// what Nearby Connections needs - merged into the app's manifest. The runtime ones are asked for when Nearby first starts.
[assembly: UsesPermission("android.permission.BLUETOOTH", MaxSdkVersion = 30)]
[assembly: UsesPermission("android.permission.BLUETOOTH_ADMIN", MaxSdkVersion = 30)]
[assembly: UsesPermission("android.permission.ACCESS_WIFI_STATE")]
[assembly: UsesPermission("android.permission.CHANGE_WIFI_STATE")]
[assembly: UsesPermission("android.permission.ACCESS_COARSE_LOCATION", MaxSdkVersion = 31)]
[assembly: UsesPermission("android.permission.ACCESS_FINE_LOCATION", MaxSdkVersion = 31)]
[assembly: UsesPermission("android.permission.BLUETOOTH_ADVERTISE")]
[assembly: UsesPermission("android.permission.BLUETOOTH_CONNECT")]
[assembly: UsesPermission("android.permission.BLUETOOTH_SCAN")]
[assembly: UsesPermission("android.permission.NEARBY_WIFI_DEVICES")]

namespace Shiny.UniversalHubs;

/// <summary>
/// Nearby Connections from Google Play services. Callbacks come on the main thread; the link moves them off it.
/// </summary>
internal sealed class AndroidNearbyRadio(AndroidPlatform platform, ILogger<AndroidNearbyRadio>? logger = null) : INearbyRadio
{
    // Payload.Type
    const int PayloadBytes = 1;

    readonly IConnectionsClient client = NearbyClass.GetConnectionsClient(Application.Context);
    INearbyRadioListener listener = null!;
    Lifecycle lifecycle = null!;
    Discovery discovery = null!;
    Payloads payloads = null!;


    public bool IsSupported { get; } = GoogleApiAvailability.Instance.IsGooglePlayServicesAvailable(Application.Context) == ConnectionResult.Success;


    public void Start(INearbyRadioListener listener)
    {
        this.listener = listener;
        this.lifecycle = new Lifecycle(listener);
        this.discovery = new Discovery(listener);
        this.payloads = new Payloads(this);
    }


    public async Task StartAdvertising(string serviceId, byte[] endpointInfo, NearbyStrategy strategy)
    {
        await this.RequestAccess().ConfigureAwait(false);
        await this.client.StartAdvertising(endpointInfo, serviceId, this.lifecycle, new AdvertisingOptions.Builder().SetStrategy(ToNative(strategy))!.Build()).AsAsync();
    }

    public void StopAdvertising() => this.client.StopAdvertising();

    public async Task StartDiscovery(string serviceId, NearbyStrategy strategy)
    {
        await this.RequestAccess().ConfigureAwait(false);
        await this.client.StartDiscovery(serviceId, this.discovery, new DiscoveryOptions.Builder().SetStrategy(ToNative(strategy))!.Build()).AsAsync();
    }

    public void StopDiscovery() => this.client.StopDiscovery();

    public async Task RequestConnection(string endpointId, byte[] info)
        => await this.client.RequestConnection(info, endpointId, this.lifecycle).AsAsync();

    public async Task AcceptConnection(string endpointId)
        => await this.client.AcceptConnection(endpointId, this.payloads).AsAsync();

    public void RejectConnection(string endpointId) => _ = this.Quietly(this.client.RejectConnection(endpointId), "reject");

    public void Disconnect(string endpointId) => this.client.DisconnectFromEndpoint(endpointId);


    public void SendBytes(string endpointId, byte[] data)
    {
        // Nearby sends an endpoint's payloads in the order they are handed over - a failure means the connection is going
        _ = this.Quietly(this.client.SendPayload(endpointId, Payload.FromBytes(data)), "send");
    }


    /// <summary>
    /// The runtime permissions Nearby needs on this version of Android - asked for once, then checked
    /// </summary>
    async Task RequestAccess()
    {
        string[] needed = OperatingSystem.IsAndroidVersionAtLeast(33)
            ? ["android.permission.BLUETOOTH_ADVERTISE", "android.permission.BLUETOOTH_CONNECT", "android.permission.BLUETOOTH_SCAN", "android.permission.NEARBY_WIFI_DEVICES"]
            : OperatingSystem.IsAndroidVersionAtLeast(31)
                ? ["android.permission.BLUETOOTH_ADVERTISE", "android.permission.BLUETOOTH_CONNECT", "android.permission.BLUETOOTH_SCAN", "android.permission.ACCESS_FINE_LOCATION"]
                : ["android.permission.ACCESS_FINE_LOCATION"];

        var missing = needed.Where(x => platform.GetCurrentPermissionStatus(x) != AccessState.Available).ToArray();
        if (missing.Length == 0)
            return;

        await platform.RequestPermissions(missing).ConfigureAwait(false);
        var denied = missing.Where(x => platform.GetCurrentPermissionStatus(x) != AccessState.Available).ToList();
        if (denied.Count > 0)
            throw new InvalidOperationException($"Nearby needs {String.Join(", ", denied.Select(x => x["android.permission.".Length..]))}");
    }


    void Received(string endpointId, Payload payload)
    {
        if (payload.PayloadType == PayloadBytes)
        {
            if (payload.AsBytes() is { } bytes)
                this.listener.BytesReceived(endpointId, bytes);
        }
        else
        {
            // a file or stream - hubs send neither
            _ = this.Quietly(this.client.CancelPayload(payload.Id), "cancel a payload");
        }
    }


    async Task Quietly(Android.Gms.Tasks.Task task, string what)
    {
        try
        {
            await task.AsAsync();
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "Nearby could not {What}", what);
        }
    }


    static Strategy ToNative(NearbyStrategy strategy) => strategy == NearbyStrategy.Star ? Strategy.P2pStar! : Strategy.P2pCluster!;


    sealed class Lifecycle(INearbyRadioListener listener) : ConnectionLifecycleCallback
    {
        // the authentication digits and raw token come before either end accepts - the host's acceptor can show them
        public override void OnConnectionInitiated(string endpointId, ConnectionInfo info)
            => listener.ConnectionInitiated(
                endpointId,
                info.GetEndpointInfo() ?? [],
                info.IsIncomingConnection,
                info.AuthenticationDigits,
                info.GetRawAuthenticationToken()
            );

        public override void OnConnectionResult(string endpointId, ConnectionResolution resolution)
            => listener.ConnectionResult(
                endpointId,
                resolution.Status.IsSuccess,
                resolution.Status.IsSuccess ? null : ConnectionsStatusCodes.GetStatusCodeString(resolution.Status.StatusCode)
            );

        public override void OnDisconnected(string endpointId) => listener.Disconnected(endpointId);
    }


    sealed class Discovery(INearbyRadioListener listener) : EndpointDiscoveryCallback
    {
        public override void OnEndpointFound(string endpointId, DiscoveredEndpointInfo info)
            => listener.EndpointFound(endpointId, info.GetEndpointInfo() ?? []);

        public override void OnEndpointLost(string endpointId) => listener.EndpointLost(endpointId);
    }


    sealed class Payloads(AndroidNearbyRadio radio) : PayloadCallback
    {
        public override void OnPayloadReceived(string endpointId, Payload payload) => radio.Received(endpointId, payload);
        public override void OnPayloadTransferUpdate(string endpointId, PayloadTransferUpdate update)
        {
            // only BYTES payloads are taken, and they arrive whole
        }
    }
}
