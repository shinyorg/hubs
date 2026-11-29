using AppKit;
using CoreGraphics;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.Platforms.MacOS.Essentials;
using Microsoft.Maui.Platforms.MacOS.Handlers;
using Microsoft.Maui.Platforms.MacOS.Hosting;
using Shiny;
using Shiny.UniversalHubs;
using Shiny.Net.HttpServer.Ssh;
using Sample.Calls;
using Sample.Hub;
using Sample.Services;

namespace Sample.MacOS;

public static class MauiProgram
{
    // the same hubs as the phone app - see samples/Sample/MauiProgram.cs
    const string GameHubName = "game";
    const string ChatHubName = "chat";
    const string ServiceUuid = "37625845-7287-4de0-92f8-0b8a25e755ec";
    const string GameHubCharacteristicUuid = "37625846-7287-4de0-92f8-0b8a25e755ec";
    const string GameMdnsServiceType = "_unigame._tcp";
    const string ChatHubCharacteristicUuid = "37625851-7287-4de0-92f8-0b8a25e755ec";
    const string ChatMdnsServiceType = "_unichat._tcp";
    const string MultipeerServiceType = "unihub-mc";


    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder
            .UseMauiAppMacOS<App>()
            .AddMacOSEssentials()
            .UseStaticEssentials()   // the linked phone code uses MAUI's static Essentials - see StaticEssentials
            .UseShiny()
            .UseShinyShell(x => x.AddGeneratedMaps())
            .UseShinyControls()
            .UseShinyCamera()   // CameraView and RemoteVideoView, for calls
            .ConfigureFonts(fonts =>
            {
                fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
                fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
            });

#if DEBUG
        builder.Logging.SetMinimumLevel(LogLevel.Debug);
        builder.Logging.AddDebug();
        builder.Logging.AddSimpleConsole(o => o.TimestampFormat = "HH:mm:ss.fff ");   // timestamps, to line the Mac's log up with the phone's
#endif

        Json.AddContext(GameJsonContext.Default);
        Json.AddContext(ChatJsonContext.Default);

        builder.Services.AddShinyActors(actors => actors.UseFileStorage(Path.Combine(FileSystem.AppDataDirectory, "actors")));

        // Shiny.UniversalHubs.BluetoothLE only registers the BLE stacks on Android, iOS and Mac Catalyst: register Shiny's macOS builds here
        builder.Services.AddBluetoothLE();
        builder.Services.AddBluetoothLeHosting();

        // ---- host: the same universal server as the phone app ----
        builder.Services.AddUniversalServer(server => server
            .Configure(o =>
            {
                o.HostId = PlayerSettings.InstallId;
                o.EnableFileTransfers(GameSession.HostFilesDirectory, ft => ft.MaxUploadSize = 25 * 1024 * 1024);
                o.AuthorizeFile = req => IsSharedFile(req.FileName);
                o.EnableMediaChannels();   // calls ride a media channel beside each hub connection
            })
            .Multipeer(MultipeerServiceType)   // iPhones reach the Mac with no shared network
            .HttpServer(http => http.AddQuickTunnel())
            .AddHub<GameHub>(GameHubName, hub => hub
                .MaxClients(6)
                .ValidateClient(info => String.IsNullOrWhiteSpace(info.Name) ? "A player name is required" : null)
                .UseHttp(GameMdnsServiceType)
                .UseMultipeer()
                .UseBluetoothLE(ServiceUuid, GameHubCharacteristicUuid))
            .AddHub<ChatHub>(ChatHubName, hub => hub
                .MaxClients(20)
                .ValidateClient(info => String.IsNullOrWhiteSpace(info.Name) ? "A name is required" : null)
                .UseHttp(ChatMdnsServiceType, allowTunnel: true)
                .UseMultipeer()
                .UseBluetoothLE(ServiceUuid, ChatHubCharacteristicUuid))
        );

        // ---- clients: find hosts over every transport, and connect over the first that works, in this order ----
        builder.Services.AddUniversalHubClient<IGameHub>(GameHubName, o => o
            .UseHttp(GameMdnsServiceType)
            .UseMultipeer(MultipeerServiceType)
            .UseBluetoothLE(ServiceUuid, GameHubCharacteristicUuid));
        builder.Services.AddUniversalHubClient<IChatHub>(ChatHubName, o => o
            .UseHttp(ChatMdnsServiceType)
            .UseMultipeer(MultipeerServiceType)
            .UseBluetoothLE(ServiceUuid, ChatHubCharacteristicUuid));

        // calls, as on the phones
        builder.Services.AddHubCalls(calls => calls.Host<ChatHub>().Client<IChatHub>());
        builder.Services.AddHubCallsMaui();
        builder.Services.AddSingleton<CallService>();

        builder.Services.AddNotifications();
        builder.Services.AddGeneratedServices();

        // maui-labs' Editor leaves its NSTextView at a zero frame with no minimum height, so an empty one (ChatView's
        // message box) has nothing to click into. Keep the text view at least as big as the scroll view showing it.
        EditorHandler.Mapper.AppendToMapping("FillScrollView", (handler, _) =>
        {
            var clip = handler.PlatformView.ContentView;
            var textView = handler.PlatformView.TextView;
            clip.PostsFrameChangedNotifications = true;
            NSView.Notifications.ObserveFrameChanged(clip, (_, _) =>
            {
                var size = clip.Bounds.Size;
                textView.MinSize = new CGSize(0, size.Height);
                textView.MaxSize = new CGSize(nfloat.MaxValue, nfloat.MaxValue);
                textView.SetFrameSize(new CGSize(size.Width, Math.Max(textView.Frame.Height, size.Height)));
            });
        });

        // ...and the Editor itself measures 0 high: maui-labs sizes an AppKit view from its intrinsic or fitting size, and
        // an NSScrollView has neither, so without a HeightRequest (ChatView sets none) the box is laid out 0 points tall
        // and there is nothing to click. Keep it at least a line high, growing with the text when AutoSize asks for it
        // (MaximumHeightRequest still caps it). Text runs on every keystroke, so this follows the typing.
        EditorHandler.Mapper.AppendToMapping(nameof(IEditor.Text), (handler, view) => FitEditorToText(handler, view));
        EditorHandler.Mapper.AppendToMapping(nameof(IEditor.Font), (handler, view) => FitEditorToText(handler, view));

        return builder.Build();
    }


    static void FitEditorToText(EditorHandler handler, IEditor view)
    {
        var textView = handler.PlatformView.TextView;
        var layout = textView.LayoutManager;
        var container = textView.TextContainer;
        if (view is not Editor editor || layout == null || container == null)
            return;

        var font = textView.Font ?? NSFont.SystemFontOfSize(NSFont.SystemFontSize);
        var lineHeight = (double)(font.Ascender - font.Descender + font.Leading);
        var textHeight = lineHeight;
        if (editor.AutoSize == EditorAutoSizeOption.TextChanges)
        {
            layout.EnsureLayoutForTextContainer(container);
            textHeight = Math.Max(lineHeight, (double)layout.GetUsedRect(container).Height);
        }

        var height = Math.Ceiling(textHeight + textView.TextContainerInset.Height * 2);
        if (editor.MinimumHeightRequest != height)
            editor.MinimumHeightRequest = height;
    }


    // avatars (the game) and chat photos and files - nothing else moves, on either transport
    static bool IsSharedFile(string fileName) => IsAvatar(fileName) || ChatService.IsChatFile(fileName);

    static bool IsAvatar(string fileName)
        => fileName.StartsWith("avatar-", StringComparison.Ordinal) && fileName.EndsWith(".jpg", StringComparison.Ordinal);
}
