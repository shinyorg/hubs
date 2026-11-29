using Shiny.Maui.Controls.Toast;
using Shiny.UniversalHubs;

namespace Sample.Services;

/// <summary>
/// A loading snackbar over the chat while a photo or file moves: what is moving, how far along it is and how fast -
/// over Bluetooth a photo can take a while, and without this nothing shows until it lands. Hand it to UploadFile or
/// DownloadFile as their progress, and dispose it when the transfer ends, whichever way.
/// </summary>
sealed class TransferSnackbar : IProgress<HubTransferProgress>, IAsyncDisposable
{
    static readonly TimeSpan UpdateEvery = TimeSpan.FromMilliseconds(250);

    readonly IPlatform platform;
    readonly string label;
    readonly Task<ILoadingSnackbar?> snackbar;
    DateTimeOffset lastUpdate = DateTimeOffset.MinValue;


    public TransferSnackbar(IToaster toaster, IPlatform platform, string label)
    {
        this.platform = platform;
        this.label = label;

        // not awaited: it completes once the snackbar is on screen, which can wait behind another toast - the transfer
        // shouldn't
        var shown = new TaskCompletionSource<ILoadingSnackbar?>();
        platform.InvokeOnMainThread(async () =>
        {
            try
            {
                shown.TrySetResult(await toaster.LoadingSnackbarAsync(label + "…"));
            }
            catch
            {
                shown.TrySetResult(null);   // no page to show it on - the transfer goes ahead without it
            }
        });
        this.snackbar = shown.Task;
    }


    public void Report(HubTransferProgress value)
    {
        var now = DateTimeOffset.UtcNow;
        var done = value.BytesToTransfer is { } total && value.BytesTransferred >= total;
        if (!this.snackbar.IsCompletedSuccessfully || this.snackbar.Result is not { } shown || (!done && now - this.lastUpdate < UpdateEvery))
            return;

        this.lastUpdate = now;
        var text = Describe(this.label, value);
        this.platform.InvokeOnMainThread(() =>
        {
            shown.Progress = value.Fraction;
            shown.Text = text;
        });
    }


    public async ValueTask DisposeAsync()
    {
        var shown = await this.snackbar.ConfigureAwait(false);
        if (shown != null)
            this.platform.InvokeOnMainThread(shown.Dispose);
    }


    // "Sending photo · 42% · 3.1 KB/s", or just the amount when the size isn't known
    static string Describe(string label, HubTransferProgress progress)
    {
        var amount = progress.Fraction is { } fraction ? $"{fraction:P0}" : Size(progress.BytesTransferred);
        return progress.BytesPerSecond > 0
            ? $"{label} · {amount} · {Size(progress.BytesPerSecond)}/s"
            : $"{label} · {amount}";
    }


    static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes / (1024.0 * 1024):0.#} MB"
    };
}
