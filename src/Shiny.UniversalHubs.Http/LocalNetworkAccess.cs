#if ANDROID
using Android.Content.PM;
using Microsoft.Extensions.DependencyInjection;
using Shiny.Hosting;

[assembly: Android.App.UsesPermission(Shiny.UniversalHubs.LocalNetworkAccess.AndroidPermission)]
#endif

namespace Shiny.UniversalHubs;

/// <summary>
/// Android 17 made the local network a runtime permission (ACCESS_LOCAL_NETWORK): without it mDNS neither publishes nor
/// browses and LAN sockets are refused - hosting and joining over HTTP just found nothing. The HTTP transports ask for it
/// before they touch the network, through Shiny.Core's AndroidPlatform (UseShiny), and fail with the reason when it is
/// refused or can't be asked. Nothing to ask elsewhere: iOS and macOS prompt on first use, and have no API to request it.
/// </summary>
internal static class LocalNetworkAccess
{
    public const string AndroidPermission = "android.permission.ACCESS_LOCAL_NETWORK";


    public static async Task Ensure(IServiceProvider? services)
    {
#if ANDROID
        if (!OperatingSystem.IsAndroidVersionAtLeast(37))
            return;

        var context = Android.App.Application.Context;
        if (context.CheckSelfPermission(AndroidPermission) == Permission.Granted)
            return;

        // the transport's own container first (it may be the HTTP server's), then the app's through Shiny's host
        var platform = services?.GetService<AndroidPlatform>()
            ?? (Host.IsInitialized ? Host.GetService<AndroidPlatform>() : null);

        if (platform == null)
            throw new HubException("Android 17 needs the local network permission (ACCESS_LOCAL_NETWORK) for hubs over HTTP, and it hasn't been granted - call UseShiny() so the hub can ask for it, or request it yourself before starting");

        var access = await platform.RequestAccess(AndroidPermission).ConfigureAwait(false);
        if (access != AccessState.Available)
            throw new HubException($"The local network permission (ACCESS_LOCAL_NETWORK) was refused ({access}) - hubs over HTTP can't publish, browse or connect without it");
#else
        await Task.CompletedTask.ConfigureAwait(false);
#endif
    }
}
