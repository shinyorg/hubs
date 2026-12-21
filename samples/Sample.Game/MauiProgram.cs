using GameSample.Services;
using Microsoft.Extensions.Logging;
using Shiny;
using Shiny.UniversalHubs;

namespace GameSample;

public static class MauiProgram
{
    // iOS wants it in NSBonjourServices
    const string ServiceType = "_hubarena._tcp";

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
        builder.Logging.SetMinimumLevel(LogLevel.Information);
        builder.Logging.AddDebug();
        builder.Logging.AddConsole();
#endif

        Json.AddContext(ArenaJson.Default);
        builder.Services.AddSingleton<ArenaApp>();

        // every phone can host, and every phone plays as a client - the host's own too
        builder.Services.AddUniversalServer(server => server
            .Configure(o => o.LocalName = DeviceInfo.Current.Name)
            .AddGame<ArenaGame>("arena", game => game
                .TickRate(30)
                .MaxClients(8)
                .HoldDroppedPlayers(TimeSpan.FromSeconds(15))
                .AllowAnyone()
                .Serializer(new MessagePackHubSerializer())
                .UseHttp(ServiceType)));
        builder.Services.AddUniversalHubClient<IArena>("arena", o => o
            .Serializer(new MessagePackHubSerializer())
            .UseHttp(ServiceType));

        return builder.Build();
    }
}
