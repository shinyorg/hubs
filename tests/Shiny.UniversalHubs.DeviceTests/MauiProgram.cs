namespace Shiny.UniversalHubs.DeviceTests;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder
            .UseMauiApp<App>()
            .UseShiny()   // Shiny's BLE stacks - Shiny.UniversalHubs.BluetoothLE registers them on Android and iOS
            .AddDeviceTests(AgentPort);

        return builder.Build();
    }

#if ANDROID
    const int AgentPort = DeviceTestConstants.AndroidAgentPort;
#else
    const int AgentPort = DeviceTestConstants.IosAgentPort;
#endif
}
