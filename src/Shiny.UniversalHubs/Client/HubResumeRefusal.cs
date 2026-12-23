namespace Shiny.UniversalHubs;

/// <summary>
/// Why a resume the host refused ends the connection - the drop it followed, unless the host says it let the client go
/// on purpose, or turned its sign-in down, while it was away
/// </summary>
internal static class HubResumeRefusal
{
    public static HubDisconnectReason ReasonFor(HubDisconnectReason drop, string? refusal) => refusal switch
    {
        HubRuntime.EndedByHost => HubDisconnectReason.ServerDisconnect,
        HubRuntime.NotSignedIn or HubRuntime.SignInFirst => HubDisconnectReason.SignInExpired,
        _ => drop
    };
}
