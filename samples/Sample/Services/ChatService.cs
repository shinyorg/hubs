using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Shiny.Actors;
using Shiny.UniversalHubs;
using Shiny.Infrastructure;
using Shiny.Maui.Controls.Toast;
using Shiny.Net.HttpServer.Ssh;
using Shiny.Notifications;
using Sample.Hub;

namespace Sample.Services;

/// <summary>
/// Both sides of the always-on chat. Each conversation's history is a ConversationActor (on disk), and the list of
/// conversations is the ChatDirectory actor - this service only keeps who is online right now.
/// Owner: every running app hosts a ChatHub; each visitor gets a conversation, answered through IHubContext&lt;ChatHub&gt;.
/// Visitor: messages someone else's chat through the generated IChatHub proxy - found nearby, on the network, or by the
/// tunnel address its owner shared.
/// </summary>
[Singleton]
public partial class ChatService
{
    const string InstallIdProperty = "installId";

    readonly IActorSystem actors;
    readonly IHubContext<ChatHub> hub;
    readonly IUniversalHubHost host;
    readonly IUniversalHubClient<IChatHub> client;
    readonly UniversalServerOptions hostOptions;
    readonly TransportDriver transports;
    readonly INotificationManager notifications;
    readonly PlayerSettings settings;
    readonly QuickTunnel tunnel;
    readonly IPlatform platform;
    readonly ILogger<ChatService> logger;
    readonly IToaster toaster;
    Conversation? remote;
    int nextNotificationId = 1000;


    public ChatService(
        IActorSystem actors,
        IHubContext<ChatHub> hub,
        IUniversalHubHost host,
        IUniversalHubClient<IChatHub> client,
        UniversalServerOptions hostOptions,
        TransportDriver transports,
        INotificationManager notifications,
        PlayerSettings settings,
        QuickTunnel tunnel,
        IPlatform platform,
        IToaster toaster,
        ILogger<ChatService> logger
    )
    {
        this.actors = actors;
        this.hub = hub;
        this.host = host;
        this.client = client;
        this.hostOptions = hostOptions;
        this.transports = transports;
        this.notifications = notifications;
        this.settings = settings;
        this.tunnel = tunnel;
        this.platform = platform;
        this.toaster = toaster;
        this.logger = logger;


        // the owner's answers arrive as pushes on the proxy - a photo or file is fetched before the line is shown
        client.Hub.MessageReceived += line =>
        {
            if (this.remote is { } conversation)
                _ = this.Receive(conversation, line);
        };
        client.Disconnected += (_, disconnect) =>
        {
            if (this.remote is { } conversation)
                this.platform.InvokeOnMainThread(() => conversation.SetOffline(disconnect));
        };

        // link quality while visiting: each ping, plus the Bluetooth signal when that's the link (null on the others)
        client.LatencyChanged += async (_, latency) =>
        {
            if (this.remote is not { } conversation)
                return;

            int? rssi = null;
            try
            {
                rssi = await client.ReadSignalStrength();
            }
            catch (Exception ex)
            {
                this.logger.LogDebug(ex, "Couldn't read the signal strength");
            }
            this.platform.InvokeOnMainThread(() => conversation.SetLink(latency, rssi));
        };
    }


    /// <summary>
    /// Everyone this device is talking to - visitors to its chat, and the chats it is visiting
    /// </summary>
    public ObservableCollection<Conversation> Conversations { get; } = new();

    /// <summary>
    /// The transports this device's chat is open on
    /// </summary>
    public IReadOnlyList<IHubTransport> HostedOver => this.host.GetRunningTransports<ChatHub>();

    public QuickTunnel Tunnel => this.tunnel;


    /// <summary>
    /// The conversation on screen - it doesn't raise notifications
    /// </summary>
    public string? Viewing { get; set; }

    /// <summary>
    /// The conversation the chat page opens
    /// </summary>
    public Conversation? Selected { get; set; }

    public IConversationActor History(Conversation conversation) => this.actors.Get<IConversationActor>(conversation.Id);

    /// <summary>
    /// Every message added to a conversation, as it happens
    /// </summary>
    public IActorStream<ChatLine> Live(Conversation conversation) => this.actors.GetStream<ChatLine>(conversation.Id);

    public Conversation? Find(string id) => this.Conversations.FirstOrDefault(x => x.Id == id);


    /// <summary>
    /// Opens this device's chat for as long as the app runs - unlike the game, which only runs while hosting
    /// </summary>
    public async Task Start()
    {
        // the Transports page's client choices, remembered from the last run
        await this.transports.ApplyClients();

        // conversations from earlier runs - offline until their people come back
        var earlier = (await this.actors.Get<IChatDirectory>(ChatDirectory.Me).All()).Where(x => this.Find(x.Id) == null);
        foreach (var info in earlier)
        {
            var conversation = new Conversation(info.Id, info.Name, info.IsVisiting) { Status = "offline" };
            var lines = await this.History(conversation).Lines();
            conversation.LastText = lines.LastOrDefault()?.Text ?? "";
            this.Conversations.Add(conversation);
        }

        try
        {
            this.hostOptions.LocalName ??= ShortName(this.settings.Name);
            // over the transports the Transports page has on for hosting
            var over = await this.host.StartHub<ChatHub>(this.transports.HostTypes);
            this.logger.LogInformation("Chat open over {Transports}", TransportDriver.Describe(over));
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "Chat could not start");
        }

        // asked after the chat is open - the prompt can sit unanswered without keeping visitors out
        try
        {
            await this.notifications.RequestAccess(AccessRequestFlags.Notification);
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "Notifications are unavailable");
        }
    }


    /// <summary>
    /// Shares this device's chat on the internet. The game is never reachable this way - only ChatHub allows tunnels.
    /// Returns the public address, or null when the tunnel came up without learning one.
    /// </summary>
    public Task<string?> StartSharing(CancellationToken cancellationToken) => this.tunnel.StartAsync(cancellationToken);

    public Task StopSharing() => this.tunnel.StopAsync();


    // ---------- owner ----------

    public async Task OnVisitorConnected(HubConnection connection)
    {
        // the same visitor keeps one conversation across reconnects and transports
        var key = connection.Client.Properties.TryGetValue(InstallIdProperty, out var installId) ? installId : connection.Id;
        var id = "in:" + key;
        connection.Properties["conversation"] = id;

        var name = connection.Client.Name ?? "Visitor";
        await this.actors.Get<IConversationActor>(id).Open(name, isVisiting: false);
        await this.platform.InvokeOnMainThreadAsync(() =>
        {
            var conversation = this.Find(id);
            if (conversation == null)
            {
                conversation = new Conversation(id, name, isVisiting: false);
                this.Conversations.Insert(0, conversation);
            }
            conversation.Name = name;
            conversation.SetOnline(connection.Id, connection.Transport);
        });
    }


    public async Task<ChatLine> OnVisitorMessage(HubConnection connection, string text, string clientMessageId)
    {
        var id = (string)connection.Properties["conversation"];
        var line = new ChatLine(Guid.NewGuid().ToString("N"), clientMessageId, false, connection.Client.Name ?? "Visitor", text, DateTimeOffset.Now);
        var conversation = this.Find(id) ?? throw new InvalidOperationException("Not in a conversation");
        await this.Add(conversation, line, fromPeer: true);
        return line;
    }


    public void OnVisitorDisconnected(HubConnection connection, HubDisconnect disconnect)
    {
        if (connection.Properties.TryGetValue("conversation", out var id))
            this.platform.InvokeOnMainThread(() => this.Find((string)id)?.SetOffline(disconnect));
    }


    // ---------- visitor ----------

    /// <summary>
    /// Opens a conversation with someone else's chat. One at a time: visiting another one leaves the current one.
    /// </summary>
    public async Task<Conversation> Visit(HubHostInfo info, CancellationToken cancellationToken = default)
    {
        if (this.client.Status != HubClientStatus.Disconnected)
            await this.client.Disconnect();

        this.logger.LogInformation("Visiting {Host} - reachable over {Transports}", info.Name, TransportDriver.Describe(info.Transports));

        // over the first transport the host is seen on that the Transports page has on for connecting
        await this.client.Connect(info, new HubConnectOptions(
            this.settings.Name,
            AppInfo.Current.VersionString,
            new Dictionary<string, string> { [InstallIdProperty] = PlayerSettings.InstallId }
        ), cancellationToken);

        var id = "out:" + info.Key;
        var name = this.client.HostName ?? info.Name;
        await this.actors.Get<IConversationActor>(id).Open(name, isVisiting: true);

        var conversation = this.Find(id);
        if (conversation == null)
        {
            conversation = new Conversation(id, name, isVisiting: true);
            this.Conversations.Insert(0, conversation);
        }
        conversation.SetOnline(null, this.client.Transport);
        this.remote = conversation;
        return conversation;
    }


    /// <summary>
    /// The chat being visited is on a transport the Transports page has since turned off for connecting, and the host is
    /// reachable over one still on - visiting again switches
    /// </summary>
    public bool ShouldSwitchTransport(HubHostInfo host)
        => this.client.Status == HubClientStatus.Connected
           && this.client.Transport is { } current
           && !this.client.IsEnabled(current.GetType())
           && host.Transports.Any(this.client.IsEnabled);


    // ---------- both ----------

    /// <summary>
    /// Sends from this device: to the owner when visiting, to the visitor when owning
    /// </summary>
    public async Task<ChatLine> Send(Conversation conversation, string text, string clientMessageId)
    {
        ChatLine line;
        if (conversation.IsVisiting)
        {
            if (!ReferenceEquals(this.remote, conversation) || this.client.Status != HubClientStatus.Connected)
                throw new InvalidOperationException($"Not connected to {conversation.Name}");

            line = await this.client.Hub.Send(text, clientMessageId);
        }
        else
        {
            var connectionId = conversation.ConnectionId ?? throw new InvalidOperationException($"{conversation.Name} has left");
            line = new ChatLine(Guid.NewGuid().ToString("N"), clientMessageId, true, this.settings.Name, text, DateTimeOffset.Now);
            await this.hub.Clients.Client(connectionId).MessageReceived(line);
        }

        await this.Add(conversation, line, fromPeer: false);
        return line;
    }


    // ---------- photos and files ----------

    const string ChatFilePrefix = "chat-";

    /// <summary>
    /// A photo or file sent in a chat: <c>chat-{id}-{original name}</c>, in the chat owner's files
    /// </summary>
    public static bool IsChatFile(string fileName)
        => fileName.StartsWith(ChatFilePrefix, StringComparison.Ordinal) && Path.GetFileName(fileName) == fileName;

    const string NameProperty = "name";   // the picker's copy on this device may be called something else

    static string SafeName(string name) => String.Concat(Path.GetFileName(name).Select(c => Path.GetInvalidFileNameChars().Contains(c) || c == '-' ? '_' : c));
    static string NewFileName(string safeName) => $"{ChatFilePrefix}{Guid.NewGuid():N}-{safeName}";

    /// <summary>
    /// The name a file was sent with, without its transfer prefix
    /// </summary>
    public static string DisplayName(string fileName)
    {
        var parts = fileName.Split('-', 3);
        return parts.Length == 3 && parts[0] + "-" == ChatFilePrefix ? parts[2] : fileName;
    }

    static string DownloadsDirectory => Path.Combine(FileSystem.CacheDirectory, "chat-files");

    /// <summary>
    /// Where this device keeps a line's photo or file: the owner holds it with its hub files, a visitor downloads a copy
    /// </summary>
    public string? LocalFile(Conversation conversation, ChatLine line)
        => line.File == null ? null : Path.Combine(conversation.IsVisiting ? DownloadsDirectory : GameSession.HostFilesDirectory, line.File);


    /// <summary>
    /// Sends a photo or file from this device: a visitor sends it to the owner with the message; the owner keeps it with its
    /// files and tells the visitor, who asks for it
    /// </summary>
    public async Task<ChatLine> SendFile(Conversation conversation, string localPath, string originalName, bool isImage, string text, string clientMessageId)
    {
        var safe = SafeName(originalName);
        var fileName = NewFileName(safe);
        var size = new FileInfo(localPath).Length;
        ChatLine line;

        if (conversation.IsVisiting)
        {
            if (!ReferenceEquals(this.remote, conversation) || this.client.Status != HubClientStatus.Connected)
                throw new InvalidOperationException($"Not connected to {conversation.Name}");

            await using (var file = HubFile.FromPath(localPath, properties: new Dictionary<string, string> { [NameProperty] = safe }))
            await using (var snackbar = new TransferSnackbar(this.toaster, this.platform, isImage ? "Sending photo" : "Sending " + safe))
            {
                file.Progress += (_, progress) => snackbar.Report(progress);
                line = await this.client.Hub.SendFile(file, isImage, clientMessageId);
            }

            Directory.CreateDirectory(DownloadsDirectory);
            File.Copy(localPath, Path.Combine(DownloadsDirectory, line.File!), true);
        }
        else
        {
            var connectionId = conversation.ConnectionId ?? throw new InvalidOperationException($"{conversation.Name} has left");
            Directory.CreateDirectory(GameSession.HostFilesDirectory);
            File.Copy(localPath, Path.Combine(GameSession.HostFilesDirectory, fileName), true);

            line = new ChatLine(Guid.NewGuid().ToString("N"), clientMessageId, true, this.settings.Name, text, DateTimeOffset.Now, fileName, isImage, size);
            await this.hub.Clients.Client(connectionId).MessageReceived(line);
        }

        await this.Add(conversation, line, fromPeer: false);
        return line;
    }


    public async Task<ChatLine> OnVisitorFile(HubConnection connection, HubFile file, bool isImage, string clientMessageId)
    {
        var id = (string)connection.Properties["conversation"];
        var conversation = this.Find(id) ?? throw new InvalidOperationException("Not in a conversation");
        var sender = connection.Client.Name ?? "Visitor";
        var name = SafeName(file.Properties?.GetValueOrDefault(NameProperty) ?? file.Name);
        var fileName = NewFileName(name);
        var path = Path.Combine(GameSession.HostFilesDirectory, fileName);

        await using (var snackbar = new TransferSnackbar(this.toaster, this.platform, $"Receiving {(isImage ? "a photo" : name)} from {sender}"))
        {
            file.Progress += (_, progress) => snackbar.Report(progress);
            await file.SaveTo(path);
        }

        var line = new ChatLine(Guid.NewGuid().ToString("N"), clientMessageId, false, sender, "", DateTimeOffset.Now, fileName, isImage, new FileInfo(path).Length);
        await this.Add(conversation, line, fromPeer: true);
        return line;
    }


    /// <summary>
    /// A photo or file for the visitor it was sent to - of their own conversation, and no other
    /// </summary>
    public async Task<HubFile> GetVisitorFile(HubConnection connection, string file)
    {
        var id = (string)connection.Properties["conversation"];
        var line = (await this.actors.Get<IConversationActor>(id).Lines()).FirstOrDefault(x => x.File == file);
        if (line == null || !IsChatFile(file))
            throw new HubException("There is no such file");

        var sending = HubFile.FromPath(Path.Combine(GameSession.HostFilesDirectory, file));
        _ = this.ShowSending(sending, $"Sending {(line.IsImage ? "a photo" : DisplayName(file))} to {connection.Client.Name ?? "a visitor"}");
        return sending;
    }


    async Task ShowSending(HubFile file, string label)
    {
        await using var snackbar = new TransferSnackbar(this.toaster, this.platform, label);
        file.Progress += (_, progress) => snackbar.Report(progress);
        try
        {
            await file.Completion;
        }
        catch (Exception ex)
        {
            this.logger.LogInformation(ex, "{File} didn't get there", file.Name);
        }
    }


    // a visitor fetches the owner's photo or file before showing the line, so the bubble has something to show
    async Task Receive(Conversation conversation, ChatLine line)
    {
        if (line.File is { } file && this.LocalFile(conversation, line) is { } local && !File.Exists(local))
        {
            try
            {
                Directory.CreateDirectory(DownloadsDirectory);
                var label = line.IsImage ? $"Receiving a photo from {line.SenderName}" : $"Receiving {DisplayName(file)}";
                await using var snackbar = new TransferSnackbar(this.toaster, this.platform, label);
                await using var arriving = await this.client.Hub.GetFile(file);
                arriving.Progress += (_, progress) => snackbar.Report(progress);
                await arriving.SaveTo(local);
            }
            catch (Exception ex)
            {
                this.logger.LogWarning(ex, "Could not download {File}", file);
            }
        }
        await this.Add(conversation, line, fromPeer: true);
    }


    async Task Add(Conversation conversation, ChatLine line, bool fromPeer)
    {
        // the actor stores it and publishes it to anyone watching the conversation
        if (await this.History(conversation).Add(line) == null)
            return;

        this.platform.InvokeOnMainThread(() =>
        {
            conversation.LastText = line.File == null ? line.Text : (line.IsImage ? "📷 Photo" : "📎 " + DisplayName(line.File));
            if (fromPeer && this.Viewing != conversation.Id)
            {
                conversation.Unread++;
                _ = this.Notify(conversation, line);
            }
        });
    }


    async Task Notify(Conversation conversation, ChatLine line)
    {
        try
        {
            await this.notifications.Send(new Notification
            {
                Id = Interlocked.Increment(ref this.nextNotificationId),
                Title = conversation.Name,
                Message = line.Text,
                Thread = conversation.Id
            });
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "Could not show a notification");
        }
    }


    static string ShortName(string name) => name.Length > 8 ? name[..8] : name;
}


/// <summary>
/// One person this device is talking to
/// </summary>
public partial class Conversation(string id, string name, bool isVisiting) : ObservableObject
{
    public string Id { get; } = id;

    /// <summary>
    /// True when this device is the visitor - the other side owns the chat
    /// </summary>
    public bool IsVisiting { get; } = isVisiting;

    [ObservableProperty] public partial string Name { get; set; } = name;
    [ObservableProperty] public partial bool IsOnline { get; set; }
    [ObservableProperty] public partial string Status { get; set; } = "";
    [ObservableProperty] public partial string Link { get; set; } = "";
    [ObservableProperty] public partial string LastText { get; set; } = "";
    [ObservableProperty] public partial int Unread { get; set; }

    /// <summary>
    /// The visitor's hub connection, while connected (owner side)
    /// </summary>
    public string? ConnectionId { get; private set; }

    public event EventHandler? OnlineChanged;

    /// <summary>
    /// Whether this device wrote the line
    /// </summary>
    public bool IsMine(ChatLine line) => this.IsVisiting ? !line.FromHost : line.FromHost;


    /// <param name="transport">The host or client transport the person is connected over</param>
    public void SetOnline(string? connectionId, object? transport)
    {
        this.ConnectionId = connectionId;
        this.IsOnline = true;
        var over = TransportDriver.Describe(transport);
        this.Status = over == "" ? "here" : $"here over {over}";
        this.OnlineChanged?.Invoke(this, EventArgs.Empty);
    }


    /// <summary>
    /// The visitor's view of the link: "🔵 −62 dBm · 48 ms" over Bluetooth, "📶 12 ms" otherwise
    /// </summary>
    public void SetLink(TimeSpan latency, int? rssi)
    {
        var ms = $"{latency.TotalMilliseconds:0} ms";
        this.Link = rssi is { } dbm ? $"🔵 {dbm} dBm · {ms}" : $"📶 {ms}";
    }


    public void SetOffline(HubDisconnect disconnect)
    {
        this.ConnectionId = null;
        this.Link = "";
        this.IsOnline = false;
        this.Status = disconnect.Reason switch
        {
            HubDisconnectReason.ClientTimeout => "📡 lost connection",
            HubDisconnectReason.ServerShutdown => "💤 chat closed",
            HubDisconnectReason.ServerDisconnect => "🚫 removed",
            _ => "👋 left"
        };
        this.OnlineChanged?.Invoke(this, EventArgs.Empty);
    }
}
