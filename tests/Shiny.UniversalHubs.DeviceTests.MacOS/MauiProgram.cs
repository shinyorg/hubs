using Microsoft.Maui.Platforms.MacOS.Essentials;
using Microsoft.Maui.Platforms.MacOS.Hosting;

namespace Shiny.UniversalHubs.DeviceTests;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder
            .UseMauiAppMacOS<App>()
            .AddMacOSEssentials()
            .UseShiny()
            .AddDeviceTests(DeviceTestConstants.MacOSAgentPort);

        // Shiny.UniversalHubs.BluetoothLE registers the BLE stacks on Android, iOS and Mac Catalyst only
        builder.Services.AddBluetoothLE();
        builder.Services.AddBluetoothLeHosting();

        // no App Nap and no idle sleep while the device tests run - a napping app answers the runner late or not at all
        awake = Foundation.NSProcessInfo.ProcessInfo.BeginActivity(
            Foundation.NSActivityOptions.UserInitiated | Foundation.NSActivityOptions.IdleSystemSleepDisabled,
            "Universal Hubs device tests"
        );

        return builder.Build();
    }


    static Foundation.NSObject? awake;
}
