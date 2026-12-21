using Shiny.UniversalHubs;
using Sample.Calls;
using Sample.Services;

namespace Sample.Hub;

/// <summary>
/// Runs on the chat's owner. A new instance handles every call, so conversations live in the ChatService singleton.
/// </summary>
public class ChatHub(ChatService chat, IHubCallRouter<ChatHub> calls) : UniversalHub<IChatHub>
{
    public override Task OnConnectedAsync(HubConnection connection) => chat.OnVisitorConnected(connection);


    public Task<ChatLine> Send(string text, string clientMessageId)
    {
        if (String.IsNullOrWhiteSpace(text))
            throw new HubException("Say something");

        return chat.OnVisitorMessage(this.Connection, text.Trim(), clientMessageId);
    }


    public Task<ChatLine> SendFile(HubFile file, bool isImage, string clientMessageId)
        => chat.OnVisitorFile(this.Connection, file, isImage, clientMessageId);


    public Task<HubFile> GetFile(string file) => chat.GetVisitorFile(this.Connection, file);


    public Task<HubMedia> OpenCalls() => Task.FromResult(calls.Open(this.Connection));


    public override Task OnDisconnectedAsync(HubConnection connection, HubDisconnect disconnect)
    {
        chat.OnVisitorDisconnected(connection, disconnect);
        return Task.CompletedTask;
    }
}
