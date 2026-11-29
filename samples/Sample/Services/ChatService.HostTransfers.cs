using Shiny.UniversalHubs;

namespace Sample.Services;

/// <summary>
/// The owner's side of a photo or file moving: a visitor uploading one to the owner, or downloading one the owner sent.
/// The host reports progress (FileTransferProgress, over Bluetooth's L2CAP) and completion (FileTransferred), so the
/// owner gets the same snackbar a visitor does. There is no failure event - a transfer that stops reporting closes its
/// snackbar after a while instead.
/// </summary>
public partial class ChatService
{
    static readonly TimeSpan GiveUpAfter = TimeSpan.FromSeconds(35);
    readonly Dictionary<string, HostTransfer> hostTransfers = new();

    sealed record HostTransfer(TransferSnackbar Snackbar, Timer GiveUp);


    void WatchHostTransfers()
    {
        this.host.FileTransferProgress += (_, e) => this.OnHostProgress(e);
        this.host.FileTransferred += (_, e) => this.EndHostTransfer(TransferKey(e.PeerIdentifier, e.FileName));
    }


    void OnHostProgress(HubFileProgressEventArgs e)
    {
        if (!IsChatFile(e.FileName))
            return;

        var key = TransferKey(e.PeerIdentifier, e.FileName);
        HostTransfer transfer;
        lock (this.hostTransfers)
        {
            if (!this.hostTransfers.TryGetValue(key, out var existing))
            {
                var snackbar = new TransferSnackbar(this.toaster, this.platform, HostLabel(e));
                existing = new HostTransfer(snackbar, new Timer(_ => this.EndHostTransfer(key)));
                this.hostTransfers[key] = existing;
            }
            transfer = existing;
        }

        // still moving: push back the give-up
        transfer.GiveUp.Change(GiveUpAfter, Timeout.InfiniteTimeSpan);
        transfer.Snackbar.Report(e.Progress);
    }


    void EndHostTransfer(string key)
    {
        HostTransfer? transfer;
        lock (this.hostTransfers)
        {
            if (this.hostTransfers.Remove(key, out transfer))
                transfer.GiveUp.Dispose();
        }
        if (transfer != null)
            _ = transfer.Snackbar.DisposeAsync().AsTask();
    }


    // an upload is a visitor sending to the owner; a download is the visitor fetching what the owner sent
    static string HostLabel(HubFileProgressEventArgs e)
    {
        var who = e.Client?.Name ?? "a visitor";
        var what = IsImageFile(e.FileName) ? "a photo" : DisplayName(e.FileName);
        return e.Direction == HubTransferDirection.Upload
            ? $"Receiving {what} from {who}"
            : $"Sending {what} to {who}";
    }


    static bool IsImageFile(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".heic" or ".gif" or ".webp";

    static string TransferKey(string peer, string fileName) => peer + "/" + fileName;
}
