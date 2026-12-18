using Microsoft.Extensions.Logging;
using Shiny;
using Shiny.UniversalHubs;
using MeshSample.Services;

namespace MeshSample;

public static class MauiProgram
{
    /// <summary>
    /// The mesh's name: its link hub's name on every transport. Every phone running the app hosts it and dials it.
    /// </summary>
    public const string MeshName = "meshdemo";

    /// <summary>
    /// The link hub over Wi-Fi - also in iOS's NSBonjourServices
    /// </summary>
    public const string MdnsServiceType = "_unimeshdemo._tcp";

    /// <summary>
    /// The link hub over Bluetooth: the service a phone advertises and scans for, and the characteristic carrying the hub
    /// </summary>
    public const string ServiceUuid = "4d455348-7287-4de0-92f8-0b8a25e755ec";
    public const string CharacteristicUuid = "4d455349-7287-4de0-92f8-0b8a25e755ec";

    /// <summary>
    /// iPhone to iPhone with no shared network. NSBonjourServices lists _unimesh-mc._tcp and _unimesh-mc._udp.
    /// </summary>
    public const string MultipeerServiceType = "unimesh-mc";

    /// <summary>
    /// Android to Android with no shared network (Google's Nearby Connections)
    /// </summary>
    public const string NearbyServiceId = "org.shiny.universalhubs.mesh";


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

        // the node's key pair is its identity in the mesh - kept, so it stays the same node across launches
        var identity = MeshIdentity.LoadOrCreate(Path.Combine(FileSystem.AppDataDirectory, "mesh.key"));

        builder.Services.AddUniversalServer(server => server
            .Multipeer(MultipeerServiceType)
#if ANDROID
            .Nearby(NearbyServiceId)
#endif
            .Mesh(MeshName, identity, mesh => mesh
                // how neighbours reach this phone's link hub...
                .Hub(hub => hub
                    .UseHttp(MdnsServiceType)
                    .UseMultipeer()
#if ANDROID
                    .UseNearby()
#endif
                    .UseBluetoothLE(ServiceUuid, CharacteristicUuid))
                // ...and how this phone reaches theirs, best first
                .Links(o => o
                    .UseHttp(MdnsServiceType)
                    .UseMultipeer(MultipeerServiceType)
#if ANDROID
                    .UseNearby(NearbyServiceId)
#endif
                    .UseBluetoothLE(ServiceUuid, CharacteristicUuid))

                // broadcasts: everyone gets them, in order per author, and a phone that rejoins catches up
                .Topic<Profile, MeshApp>("profile", MeshJson.Default.Profile)
                .Topic<Post, MeshApp>("post", MeshJson.Default.Post)
                // direct: acked and retried until it gets there
                .Topic<Note, MeshApp>("note", MeshJson.Default.Note)
                // request / reply across hops
                .Request<Ping, Pong, MeshApp>("ping", MeshJson.Default.Ping, MeshJson.Default.Pong)
                // files, in acked chunks, checked on arrival
                .Files<MeshApp>(Path.Combine(FileSystem.AppDataDirectory, "received"))
                // best-effort packet pipes, routed hop by hop
                .MediaChannels()
            )
        );

        // MeshApp handles the topics above, so the mesh registers it (one singleton) - inject it anywhere
        return builder.Build();
    }
}
