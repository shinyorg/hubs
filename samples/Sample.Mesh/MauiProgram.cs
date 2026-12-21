using Microsoft.Extensions.Logging;
using Shiny;
using Shiny.UniversalHubs;
using MeshSample.Services;

namespace MeshSample;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder
            .UseMauiApp<App>()
            .UseShiny()
            .UseShinyShell(x => x.AddGeneratedMaps())
            .ConfigureFonts(fonts =>
            {
                fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
                fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
            });

#if DEBUG
        builder.Logging.SetMinimumLevel(LogLevel.Debug);
        builder.Logging.AddDebug();
        builder.Logging.AddConsole();
#endif

        Json.AddContext(MeshJson.Default);
        builder.Services.AddSingleton<MeshApp>();
        builder.Services.AddUniversalServer(server => server
            // The transports name themselves after the mesh. Over Wi-Fi and Multipeer that is _meshdemo._tcp and meshdemo-mc,
            // which iOS wants listed in NSBonjourServices. Best first: a phone links over the first one that finds the other.
            .Mesh<IChat, ChatNode>("meshdemo", mesh => mesh
                .UseHttp()
                .UseMultipeer()
#if ANDROID
                .UseNearby()
#endif
                .UseBluetoothLE()
            )
        );

        return builder.Build();
    }
}
