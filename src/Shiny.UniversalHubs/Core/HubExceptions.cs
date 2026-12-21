namespace Shiny.UniversalHubs;

/// <summary>
/// Base for all BLE hub failures
/// </summary>
public class HubException : Exception
{
    public HubException(string message) : base(message) { }
    public HubException(string message, Exception? inner) : base(message, inner) { }
}


/// <summary>
/// A malformed or unexpected frame was received
/// </summary>
public class HubProtocolException(string message, ushort? messageId = null) : HubException(message)
{
    public ushort? MessageId { get; } = messageId;
}


/// <summary>
/// The remote handler threw - the original exception type and message are carried across
/// </summary>
public class HubRemoteException(string remoteErrorType, string message) : HubException(message)
{
    /// <summary>
    /// The <see cref="RemoteErrorType"/> of a rename the host refused (ValidateClient or OnRenamedAsync) - the message says why
    /// </summary>
    public const string RenameRefused = "HubRenameRefused";

    /// <summary>
    /// The <see cref="RemoteErrorType"/> of a call that failed with something other than a <see cref="HubException"/>. What
    /// went wrong stays on the host: the message holds only an id that is also in the host's log.
    /// </summary>
    public const string CallFailed = "HubCallFailed";

    /// <summary>
    /// The <see cref="RemoteErrorType"/> of a call refused because this client already had too many running and waiting
    /// </summary>
    public const string TooManyCalls = "HubTooManyCalls";

    /// <summary>
    /// The <see cref="RemoteErrorType"/> of a call this client may not make (<c>[HubRequires]</c>), or that a filter refused
    /// without saying why
    /// </summary>
    public const string NotAllowed = "HubNotAllowed";

    public string RemoteErrorType { get; } = remoteErrorType;

    /// <summary>
    /// The error type a caller is told for a hub method's exception: its class name, or - for a HubRemoteException thrown
    /// by the hub, which is how a hub relaying someone else's error keeps that error's type - its <see cref="RemoteErrorType"/>
    /// </summary>
    public static string TypeOf(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception is HubRemoteException remote ? remote.RemoteErrorType : exception.GetType().Name;
    }
}


/// <summary>
/// The connection dropped (or was ended by the host) while a call was in flight
/// </summary>
public class HubDisconnectedException(string message, HubDisconnect? disconnect = null) : HubException(message)
{
    /// <summary>
    /// Why the connection ended, when it had been connected
    /// </summary>
    public HubDisconnect? Disconnect { get; } = disconnect;

    /// <summary>
    /// <see cref="HubDisconnect.Description"/>
    /// </summary>
    public string? Reason => this.Disconnect?.Description;
}


/// <summary>
/// The connected host does not serve file transfers (disabled, or L2CAP is unavailable on its platform)
/// </summary>
public class HubFileTransferNotSupportedException(string message) : HubException(message);
